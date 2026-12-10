#if YAOPT_NEED_PROBE
// Diagnostic probe: "where does a pawn's need tick go, and is the 150-tick gate behaving?"
// Compiled only when the YAOPT_NEED_PROBE symbol is set:
//
//   dotnet build Source/YaOpt.sln -c Release -p:YaOptNeedProbe=true
//
// A normal build leaves this file empty; keep the probe out of shipped assemblies. It is the
// measurement counterpart of .analysis/1.7-NEEDS-TICK-CHAIN-ANALYSIS-2026-12-10.md.
//
// What is measured, and why it is split this way:
//
//   Pawn.TickInterval calls needs.NeedsTrackerTickInterval(delta) on every interval tick, and that
//   method is the only producer of NeedInterval in the game: it evaluates one hash gate and then
//   loops the need list. The probe therefore has exactly three anchors, matching those three
//   levels of the chain:
//
//     1. NeedsTrackerTickInterval  prefix/postfix -> the interval span, the delta, the need count.
//        This is the right denominator for "what does one 150-tick need pass cost".
//     2. every declared NeedNeedInterval override  -> the body, attributed to its NeedDef.
//        Patching declarations instead of the abstract slot covers Need_Seeker subclasses
//        (RoomSize, Comfort, Outdoors, Indoors) and modded needs without a per-type table.
//     3. TickManager.DoSingleTick  -> the 600-tick window and the frame denominator, the same
//        window the AI, precept and tick-list probes use.
//
//   The two spans are reported together so the closure is visible: interval span vs the sum of the
//   need bodies inside it. Whatever is left is the gate, the loop, the IsFrozen pre-read (see
//   below) and the probe's own bookkeeping. A closure that does not add up is a broken
//   measurement, not a hidden cost, and is printed rather than folded into a need.
//
// The gate identity this probe exists to confirm:
//
//   gated intervals / interval calls == mean delta / 150
//
//   Over one window every pawn contributes exactly 600 ticks of delta, and (if the gate works)
//   exactly four gated intervals. Those two facts make the ratio above an identity for any mix of
//   camera rates, so the dump prints the observed ratio next to the predicted one. A mismatch
//   means someone changed UpdateRateTicks, replaced the tracker, or a mod calls it off-cadence.
//   Reading the delta histogram next to it tells which of the three it is: the vanilla cadence
//   only ever produces delta <= 15 and a 1/150 gated fraction.
//
// Why IsFrozen is evaluated by the probe itself:
//
//   "How much of the need cost is paid while frozen" is the question behind every proposal to
//   skip needs for sleeping, downed or off-map pawns, and it cannot be answered from the tick
//   counters: a frozen need still enters its NeedInterval, it just exits early. The prefix reads
//   need.IsFrozen before it takes the start stamp, so the read itself is outside the measured
//   span (it lands in UNACCOUNTED) and every body is attributed to frozen or live.
//   IsFrozen is a pure query in vanilla and in every override audited on 1.7, so reading it does
//   not change behaviour; it does roughly double the frozen-path checks while the probe is on.
//
// Accounting rules:
//
//   - Elapsed time is Stopwatch ticks, converted to ms only in the dump. The hot path is two
//     timestamp reads, one bool read and one array index; no dictionary, closure or allocation.
//   - Rows are indexed by NeedDef.index, the same stable database index the precept and tick-list
//     probes use for their def tables. The array is grown on demand and never shrinks; Def and
//     Name survive Reset so a new window does not re-resolve them.
//   - A nested NeedInterval frame (Need_Mood calls base Need_Seeker.NeedInterval) is counted but
//     not attributed: only the outermost frame owns its row, otherwise the inner seeker body would
//     be charged to the same def twice. The nested count is printed so the closure stays readable.
//   - A NeedInterval that runs outside any interval span is charged to STRAY instead of being
//     silently mixed in. Vanilla has no such caller, so the expected value is zero; a non-zero
//     row names a mod that drives needs on its own schedule.
//
// Known limits, so the output is not over-read:
//
//   - Body time is inclusive. Need_Mood's row contains its seeker body, its thought rebuild, its
//     memory decay and one in five observer walks. Divide by calls for a per-pass shape, not for
//     a per-subsystem cost; the subsystems are separated by their own probes and options.
//   - The frame percentage uses the whole DoSingleTick call as denominator, so it is a share of
//     the simulation, not of the need path.
//   - Need.IsFrozen is read once per need call, before the stamp. A need whose IsFrozen has side
//     effects (none in vanilla) would be measured wrong and would also be broken in vanilla.
//   - The gate ratio is exact only for a window in which every pawn was alive and ticking for all
//     600 ticks. Pawns that spawn or die mid-window perturb it by up to one pawn's worth of
//     calls, which is why the dump allows a 20% band before printing MISMATCH.
//   - The probes' intervals are 150 ticks and the window is 600, so a single window holds about
//     four passes per pawn. That is enough to rank defs, not enough to trust a single max.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using RimWorld;
using Verse;
using YaOpt.Settings;

namespace YaOpt.Helpers
{
	internal static class NeedTickProbe
	{
		/// <summary>Ticks per dump window, matching the AI, precept and tick-list probes.</summary>
		public const int WindowTicks = 600;

		private const int MaxRows = 20;

		/// <summary>humanlike, animal, mechanoid, other — the split that changes the cadence.</summary>
		private const int CategoryCount = 4;

		/// <summary>Bucket 0..15 are the possible deltas; 16 collects anything larger.</summary>
		private const int DeltaBuckets = 17;

		private static readonly double PerMs = Stopwatch.Frequency / 1000.0;
		private static readonly double PerUs = Stopwatch.Frequency / 1000000.0;

		/// <summary>One NeedsTrackerTickInterval frame. Owned by the outermost call only.</summary>
		internal struct IntervalState
		{
			internal long StartedAt;
			internal bool Owned;
		}

		/// <summary>One NeedInterval call. Owned by the outermost call only.</summary>
		internal struct NeedCallState
		{
			internal long StartedAt;
			internal bool Owned;
			internal bool Frozen;
		}

		private struct DefRow
		{
			internal NeedDef Def;
			internal string Name;
			internal long Ticks;
			internal long Calls;
			internal long Max;
			internal long FrozenTicks;
			internal long FrozenCalls;
		}

		private struct CategoryRow
		{
			internal string Name;
			internal long Intervals;
			internal long Gated;
			internal long NeedCalls;
			internal long IntervalTicks;
			internal long NeedTicks;
			internal long MaxInterval;
		}

		private static DefRow[] _rows;
		private static CategoryRow[] _categories;
		private static int[] _deltaHistogram;

		// Window.
		private static int _windowTicks;
		private static long _frameTicks;

		// Interval totals, the denominators every row is read against.
		private static long _intervalTicks;
		private static long _intervalCalls;
		private static long _gatedIntervals;
		private static long _needCalls;
		private static long _needTicksInside;
		private static long _deltaSum;
		private static int _negativeDeltas;
		private static long _nestedIntervals;
		private static long _nestedNeedCalls;
		private static long _strayCalls;
		private static long _strayTicks;
		private static long _unkeyedCalls;
		private static long _unkeyedTicks;

		// Current interval frame.
		private static int _intervalDepth;
		private static bool _intervalOpen;
		private static int _intervalNeedCalls;
		private static int _activeCategory;
		private static ThingDef _activePawnDef;

		// Current need frame.
		private static int _needDepth;

		// Per-tick and per-window worst cases.
		private static long _tickIntervalTicks;
		private static long _worstTick;
		private static int _worstTickAt;
		private static long _worstInterval;
		private static int _worstIntervalAt;
		private static ThingDef _worstIntervalPawnDef;
		private static int _worstIntervalCategory;
		private static int _worstIntervalNeedCalls;
		private static long _worstCall;
		private static NeedDef _worstCallDef;
		private static long _worstFrozenCall;
		private static NeedDef _worstFrozenCallDef;

		private static DefRow[] Rows()
		{
			var rows = _rows;
			if (rows != null)
				return rows;
			rows = new DefRow[64];
			_rows = rows;
			return rows;
		}

		private static DefRow[] GrowRows(int index)
		{
			var rows = _rows;
			var size = rows == null ? 64 : rows.Length;
			size = Math.Max(Math.Max(index + 1, size * 2), 64);
			Array.Resize(ref rows, size);
			_rows = rows;
			return rows;
		}

		private static CategoryRow[] Categories()
		{
			var rows = _categories;
			if (rows != null)
				return rows;
			rows = new CategoryRow[CategoryCount];
			rows[0].Name = "humanlike";
			rows[1].Name = "animal";
			rows[2].Name = "mechanoid";
			rows[3].Name = "other";
			_categories = rows;
			return rows;
		}

		private static int[] DeltaHistogram()
		{
			var histogram = _deltaHistogram;
			if (histogram != null)
				return histogram;
			histogram = new int[DeltaBuckets];
			_deltaHistogram = histogram;
			return histogram;
		}

		/// <summary>Humanlike first: a mechanoid or animal never reports as humanlike.</summary>
		private static int CategoryOf(Pawn pawn)
		{
			if (pawn == null)
				return 3;
			var race = pawn.RaceProps;
			if (race == null)
				return 3;
			if (race.Humanlike)
				return 0;
			if (race.Animal)
				return 1;
			if (race.IsMechanoid)
				return 2;
			return 3;
		}

		/// <summary>Opens one NeedsTrackerTickInterval frame and records its delta.</summary>
		internal static void EnterInterval(Pawn_NeedsTracker tracker, int delta, out IntervalState state)
		{
			state.Owned = false;
			state.StartedAt = 0;

			if (_intervalDepth != 0)
			{
				_intervalDepth++;
				_nestedIntervals++;
				return;
			}
			_intervalDepth = 1;

			state.Owned = true;
			state.StartedAt = Stopwatch.GetTimestamp();

			// A previous frame can be lost to an exception thrown inside a need body: Harmony does
			// not run the postfix then, and Thing.DoTick swallows the throw. Reset the child ledger
			// here so a lost frame cannot leave the depth latched and mute every later row.
			_needDepth = 0;
			_intervalOpen = true;
			_intervalNeedCalls = 0;

			var pawn = tracker != null ? tracker.pawn : null;
			_activePawnDef = pawn != null ? pawn.def : null;
			_activeCategory = CategoryOf(pawn);

			_intervalCalls++;
			if (delta < 0)
			{
				_negativeDeltas++;
			}
			else
			{
				_deltaSum += delta;
				var histogram = DeltaHistogram();
				histogram[delta < DeltaBuckets ? delta : DeltaBuckets - 1]++;
			}
		}

		/// <summary>Closes the interval frame and folds it into the window and its pawn class.</summary>
		internal static void LeaveInterval(IntervalState state)
		{
			if (_intervalDepth > 0)
				_intervalDepth--;
			if (!state.Owned)
				return;

			_intervalOpen = false;

			var elapsed = Stopwatch.GetTimestamp() - state.StartedAt;
			if (elapsed < 0)
				elapsed = 0;

			_intervalTicks += elapsed;
			_tickIntervalTicks += elapsed;

			var needCalls = _intervalNeedCalls;
			_needCalls += needCalls;
			if (needCalls != 0)
				_gatedIntervals++;

			var categories = Categories();
			ref var category = ref categories[_activeCategory];
			category.Intervals++;
			category.IntervalTicks += elapsed;
			category.NeedCalls += needCalls;
			if (needCalls != 0)
				category.Gated++;
			if (elapsed > category.MaxInterval)
				category.MaxInterval = elapsed;

			if (elapsed > _worstInterval)
			{
				_worstInterval = elapsed;
				_worstIntervalAt = _windowTicks + 1;
				_worstIntervalPawnDef = _activePawnDef;
				_worstIntervalCategory = _activeCategory;
				_worstIntervalNeedCalls = needCalls;
			}

			_intervalNeedCalls = 0;
		}

		/// <summary>Opens one NeedInterval frame; reads IsFrozen before the stamp.</summary>
		internal static void BeginNeed(Need need, out NeedCallState state)
		{
			state.Owned = false;
			state.StartedAt = 0;
			state.Frozen = need != null && need.IsFrozen;

			_needDepth++;
			state.Owned = _needDepth == 1;
			state.StartedAt = Stopwatch.GetTimestamp();
		}

		/// <summary>Charges one finished NeedInterval to its NeedDef and to frozen or live.</summary>
		internal static void EndNeed(NeedCallState state, Need need)
		{
			if (_needDepth > 0)
				_needDepth--;
			if (!state.Owned)
			{
				// Need_Mood -> base Need_Seeker.NeedInterval. The outer frame already covers it.
				_nestedNeedCalls++;
				return;
			}

			var elapsed = Stopwatch.GetTimestamp() - state.StartedAt;
			if (elapsed < 0)
				elapsed = 0;

			if (_intervalOpen)
			{
				_intervalNeedCalls++;
				_needTicksInside += elapsed;
			}
			else
			{
				_strayCalls++;
				_strayTicks += elapsed;
			}

			var def = need != null ? need.def : null;
			if (def == null || def.index < 0)
			{
				_unkeyedCalls++;
				_unkeyedTicks += elapsed;
				return;
			}

			var index = def.index;
			var rows = Rows();
			if (index >= rows.Length)
				rows = GrowRows(index);

			ref var row = ref rows[index];
			row.Ticks += elapsed;
			row.Calls++;
			if (elapsed > row.Max)
				row.Max = elapsed;
			if (state.Frozen)
			{
				row.FrozenTicks += elapsed;
				row.FrozenCalls++;
				if (elapsed > _worstFrozenCall)
				{
					_worstFrozenCall = elapsed;
					_worstFrozenCallDef = def;
				}
			}
			if (row.Def == null)
			{
				row.Def = def;
				row.Name = def.defName;
			}

			if (elapsed > _worstCall)
			{
				_worstCall = elapsed;
				_worstCallDef = def;
			}

			if (_activeCategory >= 0 && _activeCategory < CategoryCount)
			{
				// Lazily created here as well: a stray call can arrive before the first interval, and
				// the array must exist before it is indexed.
				Categories()[_activeCategory].NeedTicks += elapsed;
			}
		}

		/// <summary>Clears the per-tick scratch at the start of a simulation tick.</summary>
		internal static void EnterTick()
		{
			_tickIntervalTicks = 0;
		}

		/// <summary>Folds the finished tick's scratch into the window's worst-case row.</summary>
		internal static void ExitTick()
		{
			if (_tickIntervalTicks > _worstTick)
			{
				_worstTick = _tickIntervalTicks;
				_worstTickAt = _windowTicks + 1;
			}
		}

		/// <summary>Advances the window with the whole simulation tick as its denominator.</summary>
		internal static void Tick(long frameTicks)
		{
			_frameTicks += frameTicks > 0 ? frameTicks : 0;
			if (++_windowTicks < WindowTicks)
				return;
			_windowTicks = 0;
			Dump();
			Reset();
		}

		private static void Dump()
		{
			try
			{
				if (_intervalCalls == 0)
					return;

				var sb = new StringBuilder();
				sb.AppendLine("[YaOpt-NeedProbe] ===== window " + WindowTicks + " ticks =====");
				AppendConfig(sb);

				var frameMs = _frameTicks / PerMs;
				var intervalMs = _intervalTicks / PerMs;
				sb.AppendLine("[YaOpt-NeedProbe] NEEDS: " + intervalMs.ToString("F2") + " ms, " +
					(intervalMs / WindowTicks).ToString("F4") + " ms/tick, " +
					(frameMs > 0 ? (intervalMs * 100.0 / frameMs).ToString("F2") : "0.00") +
					"% of DoSingleTick (" + frameMs.ToString("F2") + " ms)");

				var gatedPercent = _intervalCalls > 0
					? _gatedIntervals * 100.0 / _intervalCalls : 0.0;
				sb.AppendLine("[YaOpt-NeedProbe] CHAIN: " + _intervalCalls + " interval calls, " +
					_gatedIntervals + " gated (" + gatedPercent.ToString("F1") + "%), " +
					(_intervalCalls > 0 ? (_deltaSum * 1.0 / _intervalCalls).ToString("F2") : "0.00") +
					" mean delta; " + _needCalls + " need calls, " +
					(_gatedIntervals > 0 ? (_needCalls * 1.0 / _gatedIntervals).ToString("F2") : "0.00") +
					" per gated interval");

				AppendGateCheck(sb, gatedPercent);
				AppendClosure(sb, intervalMs);

				var categories = Categories();
				for (var i = 0; i < CategoryCount; i++)
				{
					if (categories[i].Intervals != 0)
						AppendCategory(sb, categories[i]);
				}

				AppendDefs(sb);
				AppendDelta(sb);

				if (_worstInterval > 0)
				{
					sb.AppendLine("[YaOpt-NeedProbe] WORST INTERVAL: tick " + _worstIntervalAt + ", " +
						Ms(_worstInterval) + " ms, " +
						(_worstIntervalPawnDef != null ? _worstIntervalPawnDef.defName : "?") + " (" +
						categories[_worstIntervalCategory].Name + "), " +
						_worstIntervalNeedCalls + " need calls");
				}
				if (_worstCall > 0)
				{
					sb.AppendLine("[YaOpt-NeedProbe] WORST NEED CALL: " +
						(_worstCallDef != null ? _worstCallDef.defName : "?") + ", " +
						(_worstCall / PerUs).ToString("F1") + " us");
				}
				if (_worstFrozenCall > 0)
				{
					sb.AppendLine("[YaOpt-NeedProbe] WORST FROZEN CALL: " +
						(_worstFrozenCallDef != null ? _worstFrozenCallDef.defName : "?") + ", " +
						(_worstFrozenCall / PerUs).ToString("F1") + " us");
				}
				if (_worstTick > 0)
				{
					sb.AppendLine("[YaOpt-NeedProbe] WORST TICK: tick " + _worstTickAt + ", " +
						Ms(_worstTick) + " ms of need intervals");
				}

				YaOptMod.Log(sb.ToString());
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("[YaOpt-NeedProbe] dump failed: " + ex);
			}
		}

		private static void AppendConfig(StringBuilder sb)
		{
			var settings = YaOptGlobal.Settings;
			sb.AppendLine("[YaOpt-NeedProbe] CONFIG: fastEcology=" +
				(DebugSettings.fastEcology ? "on" : "off") +
				"; beautyFastPath=" + On(settings?.OptBeautyFastPath) +
				"; moodThoughtDedup=" + On(settings?.OptMoodThoughtDedup) +
				"; statCache=" + On(settings?.OptStatCache) +
				"; nutritionStatCache=" + On(settings?.OptNutritionStatCache) +
				"; sleepHediffCache=" + On(settings?.OptSleepHediffCache) +
				"; terrorPrefilter=" + On(settings?.OptTerrorSourcePrefilter) +
				"; cameraUpdateRate=" + On(settings?.OptCameraUpdateRate) +
				"; fastTickInterval=" + On(settings?.OptFastTickInterval) +
				"; fastThingPhase=" + On(settings?.OptFastThingPhase));
		}

		private static string On(OptimizationOption option)
		{
			return option != null && option.Enabled ? "on" : "off";
		}

		/// <summary>
		/// Prints the observed gated fraction against the identity that ties it to the mean delta, so
		/// a cadence change is visible instead of being averaged away.
		/// </summary>
		private static void AppendGateCheck(StringBuilder sb, double gatedPercent)
		{
			var meanDelta = _intervalCalls > 0 ? _deltaSum * 1.0 / _intervalCalls : 0.0;
			var expected = meanDelta / 150.0 * 100.0;
			var tolerance = Math.Max(1.0, expected * 0.2);
			var ok = Math.Abs(expected - gatedPercent) <= tolerance;

			sb.AppendLine("[YaOpt-NeedProbe] GATE: observed " + gatedPercent.ToString("F1") +
				"%, predicted from mean delta " + expected.ToString("F2") + "% (" +
				(ok ? "ok" : "MISMATCH") + "); negative deltas " + _negativeDeltas +
				"; nested intervals " + _nestedIntervals);
		}

		private static void AppendClosure(StringBuilder sb, double intervalMs)
		{
			var bodyMs = _needTicksInside / PerMs;
			var unaccounted = intervalMs - bodyMs;
			if (unaccounted < 0)
				unaccounted = 0;

			sb.AppendLine("[YaOpt-NeedProbe] CLOSURE: interval " + intervalMs.ToString("F2") +
				" ms, need bodies " + bodyMs.ToString("F2") + " ms (" +
				(intervalMs > 0 ? (bodyMs * 100.0 / intervalMs).ToString("F1") : "0.0") +
				"%), unaccounted " + unaccounted.ToString("F2") +
				" ms (gate + loop + IsFrozen pre-read + probe)");

			var strayMs = _strayTicks / PerMs;
			var unkeyedMs = _unkeyedTicks / PerMs;
			sb.AppendLine("[YaOpt-NeedProbe] OUTSIDE: stray need calls " + _strayCalls + " (" +
				strayMs.ToString("F2") + " ms, no open interval); unkeyed " + _unkeyedCalls + " (" +
				unkeyedMs.ToString("F2") + " ms, no NeedDef); nested need frames " +
				_nestedNeedCalls);
		}

		private static void AppendCategory(StringBuilder sb, CategoryRow row)
		{
			var intervalMs = row.IntervalTicks / PerMs;
			sb.AppendLine("[YaOpt-NeedProbe]   " + Pad(row.Name, 10) + " " +
				row.Intervals.ToString().PadLeft(8) + " intervals " +
				(row.Intervals > 0 ? (row.Gated * 100.0 / row.Intervals).ToString("F1") : "0.0")
					.PadLeft(5) + "% gated " +
				row.NeedCalls.ToString().PadLeft(8) + " calls " +
				intervalMs.ToString("F2").PadLeft(8) + " ms " +
				(row.Intervals > 0 ? (intervalMs * 1000.0 / row.Intervals).ToString("F2") : "0.00")
					.PadLeft(7) + " us/interval " +
				(row.MaxInterval / PerUs).ToString("F1").PadLeft(8) + " us max");
		}

		private static void AppendDefs(StringBuilder sb)
		{
			var rows = _rows;
			if (rows == null)
				return;

			var order = new List<int>();
			for (var i = 0; i < rows.Length; i++)
			{
				if (rows[i].Calls != 0)
					order.Add(i);
			}
			if (order.Count == 0)
				return;
			order.Sort((a, b) => rows[b].Ticks.CompareTo(rows[a].Ticks));

			// Stray calls are outside any interval but still sit in a row, so the share denominator
			// has to include them or the table can add up to more than 100%.
			var shareBase = _needTicksInside + _strayTicks;

			sb.AppendLine("[YaOpt-NeedProbe] BY NEED DEF (ranked by total body time):");
			sb.AppendLine("[YaOpt-NeedProbe]   " + "def".PadRight(20) +
				"     ms  share   calls  us/call   max_us  frozen%  frozen_ms");
			for (var i = 0; i < order.Count && i < MaxRows; i++)
			{
				var index = order[i];
				var row = rows[index];
				var name = row.Name ?? (row.Def != null ? row.Def.defName : "index" + index);
				sb.AppendLine("[YaOpt-NeedProbe]   " + Pad(name, 20) + " " +
					Ms(row.Ticks).PadLeft(7) + " " +
					(shareBase > 0
						? (row.Ticks * 100.0 / shareBase).ToString("F1") : "0.0").PadLeft(5) + "% " +
					row.Calls.ToString().PadLeft(7) + " " +
					Us(row.Ticks, row.Calls).PadLeft(8) + " " +
					(row.Max / PerUs).ToString("F1").PadLeft(8) + " " +
					(row.Calls > 0 ? (row.FrozenCalls * 100.0 / row.Calls).ToString("F1") : "0.0")
						.PadLeft(6) + "% " +
					Ms(row.FrozenTicks).PadLeft(9));
			}
			if (order.Count > MaxRows)
				sb.AppendLine("[YaOpt-NeedProbe]   ... " + (order.Count - MaxRows) + " more def(s)");
		}

		private static void AppendDelta(StringBuilder sb)
		{
			var histogram = _deltaHistogram;
			if (histogram == null)
				return;

			sb.Append("[YaOpt-NeedProbe] DELTA:");
			for (var i = 0; i < DeltaBuckets; i++)
			{
				if (histogram[i] == 0)
					continue;
				var label = i == DeltaBuckets - 1 ? "16+" : i.ToString();
				sb.Append(" " + label + "=" + histogram[i]);
			}
			sb.AppendLine();
		}

		private static string Ms(long ticks)
		{
			return (ticks / PerMs).ToString("F2");
		}

		private static string Us(long ticks, long calls)
		{
			return calls > 0 ? (ticks / PerUs / calls).ToString("F1") : "0";
		}

		private static string Pad(string value, int width)
		{
			if (value == null)
				value = "?";
			return value.Length >= width ? value : value.PadRight(width);
		}

		private static void Reset()
		{
			_windowTicks = 0;
			_frameTicks = 0;
			_intervalTicks = 0;
			_intervalCalls = 0;
			_gatedIntervals = 0;
			_needCalls = 0;
			_needTicksInside = 0;
			_deltaSum = 0;
			_negativeDeltas = 0;
			_nestedIntervals = 0;
			_nestedNeedCalls = 0;
			_strayCalls = 0;
			_strayTicks = 0;
			_unkeyedCalls = 0;
			_unkeyedTicks = 0;
			_intervalDepth = 0;
			_intervalOpen = false;
			_intervalNeedCalls = 0;
			_needDepth = 0;
			_tickIntervalTicks = 0;
			_worstTick = 0;
			_worstTickAt = 0;
			_worstInterval = 0;
			_worstIntervalAt = 0;
			_worstIntervalPawnDef = null;
			_worstIntervalCategory = 0;
			_worstIntervalNeedCalls = 0;
			_worstCall = 0;
			_worstCallDef = null;
			_worstFrozenCall = 0;
			_worstFrozenCallDef = null;

			var rows = _rows;
			if (rows != null)
			{
				// A row is a struct: Array.Clear would wipe Def and Name too. Only counters restart,
				// so the next window reuses the keys instead of re-resolving them.
				for (var i = 0; i < rows.Length; i++)
				{
					rows[i].Ticks = 0;
					rows[i].Calls = 0;
					rows[i].Max = 0;
					rows[i].FrozenTicks = 0;
					rows[i].FrozenCalls = 0;
				}
			}

			var categories = _categories;
			if (categories != null)
			{
				for (var i = 0; i < categories.Length; i++)
				{
					categories[i].Intervals = 0;
					categories[i].Gated = 0;
					categories[i].NeedCalls = 0;
					categories[i].IntervalTicks = 0;
					categories[i].NeedTicks = 0;
					categories[i].MaxInterval = 0;
				}
			}

			if (_deltaHistogram != null)
				Array.Clear(_deltaHistogram, 0, _deltaHistogram.Length);
		}
	}
}
#endif
