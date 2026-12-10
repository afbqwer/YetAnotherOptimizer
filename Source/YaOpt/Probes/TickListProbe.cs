#if YAOPT_TICKLIST_PROBE
// TickList.Tick probe: the whole tick-list frame split into register / deregister / main loop,
// and the main loop split again into the Destroyed check, DoTick and loop control.
// Compiled only when the YAOPT_TICKLIST_PROBE symbol is set:
//
//   dotnet build Source/YaOpt.sln -c Release -p:YaOptTickListProbe=true
//
// A normal build leaves this file empty; keep the probe out of shipped assemblies.
//
// What is measured, and where the boundaries come from:
//
//   TickManager.DoSingleTick calls tickListNormal.Tick(), tickListRare.Tick() and
//   tickListLong.Tick() once per simulation tick, so all three lists share one window and one
//   frame denominator. Inside Tick the vanilla body is exactly four phases:
//
//     1. register loop    BucketOf(t) + bucket.Add(t) for thingsToRegister
//     2. deregister loop  BucketOf(t) + bucket.Remove(t) for thingsToDeregister
//     3. fast ecology     only when DebugSettings.fastEcology: ClearCaches + TickLong on plants
//     4. main loop        the bucket selected by TicksGame % TickInterval
//
//   Phases 1 and 2 are bracketed by two stamps the transpiler inserts after each
//   thingsTo*.Clear() call. Phase 3 has no anchor of its own, so it is charged to the first
//   per-iteration gap (the PRELUDE column): everything between the deregister stamp and the
//   first Destroyed check, i.e. the fast-ecology block, the bucket selection and the first
//   List indexer read. With fastEcology off that column is a few hundred nanoseconds per frame.
//
// How the main loop is split:
//
//   Two calls inside the loop are rewritten to probe wrappers, both stack-neutral:
//
//     callvirt Thing::get_Destroyed()  ->  call TickListProbe.TrackDestroyed(Thing)
//     callvirt Thing::DoTick()         ->  call TickListProbe.TrackDoTick(Thing)
//
//   Every wrapper records a timestamp on entry and one on exit and remembers the exit stamp in
//   _lastEnd. The next entry then charges the difference to GAP: the for-increment, the bounds
//   check, the List indexer, the branch and the two call sites themselves. The four buckets add
//   up to the main phase, and the dump prints the leftover (UNACCOUNTED) so a broken accounting
//   is visible instead of being folded into DoTick.
//
// Why the Destroyed row needs a timer floor:
//
//   Thing.Destroyed is two comparisons against mapIndexOrState: about one nanosecond, which is
//   an order of magnitude below one Stopwatch.GetTimestamp() pair. Its per-call number is
//   therefore reported twice: the raw value the timestamps produced, and the same value minus a
//   floor measured at dump time by running empty timestamp pairs in a tight loop. The raw number
//   is the honest upper bound of "what the check costs inside this loop"; the net number is the
//   order of magnitude the getter itself contributes. Do not read the net value as exact.
//
// Why nothing is sampled:
//
//   The phase split only holds if the per-iteration buckets sum to the measured main phase, so
//   every iteration is timed. Sampling would break that closure and, worse, would let the probe
//   report a total that cannot be reconciled with the frame it claims to explain. The cost of
//   measuring everything is four timestamps per iterated thing, which the AI probe shows is
//   affordable for a diagnostic build, and the tick list is a once-per-tick sequential loop.
//
// What the numbers are good for:
//
//   - REGISTER / DEREGISTER: the deregister loop calls List.Remove, one linear scan per removed
//     thing. This is the cost OptFastListerRemove replaces; build with the option off and on to
//     size that optimisation on a real save instead of guessing from the item count.
//   - DESTROYED CALLS vs SKIPPED: a thing that is destroyed but still in a bucket costs a check
//     every tick and produces no DoTick. A non-zero skip rate on a def means the deregistration
//     path is not keeping up, which no amount of DoTick tuning will fix.
//   - DoTick per def: inclusive, so it includes Thing.DoTickContents for holders. A def with a
//     high max and a low mean is a spike source; a def with a high mean is a steady tax.
//
// Known limits, so the output is not over-read:
//
//   - DoTick is inclusive. Contained things ticked through Thing.DoTickContents are inside the
//     holder's row, and the AI probe attributes those separately. Do not add the two totals.
//   - A DoTick that throws still records its partial time (the wrapper uses try/finally) and the
//     exception itself is charged to the throwing def. Vanilla logs and continues in the same
//     loop, so this matches what the player pays.
//   - The per-def table reads thing.def.index after the timestamp is taken, so the probe's own
//     bookkeeping sits in GAP (about 1-2 ns per iteration). It is not in DoTick.
//   - Publicized private fields are read directly (tickType, thingsToRegister, thingsToDeregister).
//     A runtime that strips publicizing would throw on the first Tick; the probe is diagnostic
//     only and never ships.
//   - If any transpiler anchor is missing, nothing is rewritten: prefix/postfix still report the
//     three phases' totals, the dump prints instrumented=no and every per-iteration column stays
//     at zero. A half-instrumented method would be worse than none.
//   - If TickList.Tick throws before the postfix, the frame is lost; the next prefix resets all
//     frame state, so a lost frame cannot corrupt the following one.
//   - The ledger is plain static, not [ThreadStatic]. TickList.Tick is called from
//     TickManager.DoSingleTick on the Unity main thread and never from a worker, unlike the AI
//     probe's driver ledger. A nested call is detected and left unmeasured instead.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using HarmonyLib;
using Verse;

namespace YaOpt.Helpers
{
	internal static class TickListProbe
	{
		/// <summary>Ticks per dump window, matching the AI and precept probes.</summary>
		internal const int WindowTicks = 600;

		private const int MaxRows = 20;

		// TickerType: Never, Normal, Rare, Long. Never is unused (TickInterval is -1), but the
		// array is sized for it so a cast can be used as the row index without a special case.
		private const int ListCount = 4;

		private const int HistogramBuckets = 6;

		// Stopwatch.Frequency is a runtime value, so these stay static readonly (the same shape
		// PreceptTickProbe uses) rather than const.
		private static readonly double PerMs = Stopwatch.Frequency / 1000.0;
		private static readonly double PerUs = Stopwatch.Frequency / 1000000.0;
		private static readonly double PerNs = Stopwatch.Frequency / 1000000000.0;

		private struct ListRow
		{
			internal string Name;
			internal long Frames;
			internal long TotalTicks;
			internal long RegisterTicks;
			internal long DeregisterTicks;
			internal long MainTicks;
			internal long PreludeTicks;
			internal long GapTicks;
			internal long DestroyedTicks;
			internal long DoTickTicks;
			internal long DestroyedCalls;
			internal long DoTickCalls;
			internal long Skipped;
			internal long Iterations;
			internal long RegisterItems;
			internal long DeregisterItems;
			internal long MaxFrame;
			internal int MaxFrameAt;
			internal long MaxDoTick;
			internal long MaxDestroyed;
			internal int MaxIterations;
			internal long[] Histogram;
		}

		private struct DefRow
		{
			internal ThingDef Def;
			internal string Name;
			internal long Ticks;
			internal long Calls;
			internal long Skips;
			internal long Max;
		}

		private static ListRow[] _rows;
		private static DefRow[] _defRows;

		private static long _frameStart;
		private static long _registerEnd;
		private static long _deregisterEnd;
		private static long _lastEnd;
		private static int _rowIndex;
		private static int _depth;
		private static bool _active;
		private static bool _instrumented;
		private static int _iterations;
		private static int _registerItems;
		private static int _deregisterItems;

		private static int _windowTicks;
		private static long _frameTicks;

		private static long _worstFrame;
		private static int _worstFrameList;
		private static int _worstFrameAt;
		private static long _worstDoTick;
		private static ThingDef _worstDoTickDef;
		private static int _worstDoTickAt;

		/// <summary>True when the loop was rewritten to call the two wrappers.</summary>
		internal static bool Instrumented => _instrumented;

		private static ListRow[] Rows()
		{
			var rows = _rows;
			if (rows != null)
				return rows;
			rows = new ListRow[ListCount];
			for (var i = 0; i < rows.Length; i++)
			{
				rows[i].Name = ((TickerType)i).ToString();
				rows[i].Histogram = new long[HistogramBuckets];
			}
			_rows = rows;
			return rows;
		}

		/// <summary>Opens one TickList.Tick frame and snapshots the pending register volumes.</summary>
		internal static void EnterFrame(TickList list)
		{
			_depth++;
			if (_depth != 1)
			{
				// TickList.Tick does not re-enter in vanilla. Treat a nested call as unmeasured so
				// the outer frame's buckets stay balanced instead of being charged twice.
				_active = false;
				return;
			}

			var rows = Rows();
			var type = list != null ? (int)list.tickType : (int)TickerType.Normal;
			if (type < 0 || type >= rows.Length)
				type = (int)TickerType.Normal;

			_rowIndex = type;
			_active = true;
			_iterations = 0;
			_registerItems = list != null ? list.thingsToRegister.Count : 0;
			_deregisterItems = list != null ? list.thingsToDeregister.Count : 0;
			_registerEnd = 0;
			_deregisterEnd = 0;
			_lastEnd = 0;
			_frameStart = Stopwatch.GetTimestamp();
			rows[type].Frames++;
		}

		/// <summary>Closes the frame and folds every phase into its row.</summary>
		internal static void LeaveFrame()
		{
			if (_depth > 0)
				_depth--;
			if (!_active || _depth != 0)
				return;
			_active = false;

			var now = Stopwatch.GetTimestamp();
			var rows = Rows();
			var index = _rowIndex;
			ref var row = ref rows[index];

			var total = now - _frameStart;
			if (total < 0)
				total = 0;
			row.TotalTicks += total;
			row.Iterations += _iterations;
			row.RegisterItems += _registerItems;
			row.DeregisterItems += _deregisterItems;
			if (_registerEnd != 0)
				row.RegisterTicks += _registerEnd - _frameStart;
			if (_deregisterEnd != 0)
			{
				row.DeregisterTicks += _deregisterEnd - (_registerEnd != 0 ? _registerEnd : _frameStart);
				row.MainTicks += now - _deregisterEnd;
			}
			else
			{
				// Transpiler fallback: no boundary was stamped, so the whole frame is "main". The
				// dump states that the phase split is unavailable instead of reporting zeros.
				row.MainTicks += total;
			}

			if (total > row.MaxFrame)
			{
				row.MaxFrame = total;
				row.MaxFrameAt = _windowTicks + 1;
			}
			if (_iterations > row.MaxIterations)
				row.MaxIterations = _iterations;
			if (total > _worstFrame)
			{
				_worstFrame = total;
				_worstFrameList = index;
				_worstFrameAt = _windowTicks + 1;
			}
		}

		/// <summary>End of the register loop; the transpiler inserts this after the Clear call.</summary>
		internal static void MarkRegisterEnd()
		{
			if (!_active || _registerEnd != 0)
				return;
			_registerEnd = Stopwatch.GetTimestamp();
		}

		/// <summary>End of the deregister loop; also seeds the first iteration's gap.</summary>
		internal static void MarkDeregisterEnd()
		{
			if (!_active || _deregisterEnd != 0)
				return;
			_deregisterEnd = Stopwatch.GetTimestamp();
			_lastEnd = _deregisterEnd;
		}

		/// <summary>Times the Destroyed check and returns the same answer the getter would.</summary>
		internal static bool TrackDestroyed(Thing thing)
		{
			if (!_active)
				return thing.Destroyed;

			var rows = Rows();
			ref var row = ref rows[_rowIndex];
			var start = Stopwatch.GetTimestamp();
			if (_lastEnd != 0)
			{
				var gap = start - _lastEnd;
				if (gap > 0)
				{
					if (_iterations == 0)
						row.PreludeTicks += gap;
					else
						row.GapTicks += gap;
				}
			}

			var destroyed = thing.Destroyed;
			var end = Stopwatch.GetTimestamp();
			var elapsed = end - start;
			if (elapsed < 0)
				elapsed = 0;
			row.DestroyedTicks += elapsed;
			row.DestroyedCalls++;
			_iterations++;
			_lastEnd = end;
			if (elapsed > row.MaxDestroyed)
				row.MaxDestroyed = elapsed;

			if (destroyed)
			{
				row.Skipped++;
				BumpSkip(thing);
			}
			return destroyed;
		}

		/// <summary>Times one DoTick, then charges it to its ThingDef.</summary>
		internal static void TrackDoTick(Thing thing)
		{
			if (!_active)
			{
				thing.DoTick();
				return;
			}

			var rows = Rows();
			ref var row = ref rows[_rowIndex];
			var start = Stopwatch.GetTimestamp();
			if (_lastEnd != 0)
			{
				var gap = start - _lastEnd;
				if (gap > 0)
					row.GapTicks += gap;
			}

			try
			{
				thing.DoTick();
			}
			finally
			{
				var end = Stopwatch.GetTimestamp();
				var elapsed = end - start;
				if (elapsed < 0)
					elapsed = 0;
				_lastEnd = end;
				row.DoTickTicks += elapsed;
				row.DoTickCalls++;
				if (elapsed > row.MaxDoTick)
					row.MaxDoTick = elapsed;
				if (elapsed > _worstDoTick)
				{
					_worstDoTick = elapsed;
					_worstDoTickDef = thing.def;
					_worstDoTickAt = _windowTicks + 1;
				}
				AddHistogram(row.Histogram, elapsed);
				AddDoTick(thing, elapsed);
			}
		}

		/// <summary>Closes the 600-tick window driven by TickManager.DoSingleTick.</summary>
		internal static void Tick(long frameTicks)
		{
			_frameTicks += frameTicks > 0 ? frameTicks : 0;
			if (++_windowTicks < WindowTicks)
				return;
			_windowTicks = 0;
			var ticks = _frameTicks;
			Dump(ticks);
			Reset();
		}

		private static void AddHistogram(long[] histogram, long elapsed)
		{
			if (elapsed < PerUs)
				histogram[0]++;
			else if (elapsed < PerUs * 4)
				histogram[1]++;
			else if (elapsed < PerUs * 16)
				histogram[2]++;
			else if (elapsed < PerUs * 64)
				histogram[3]++;
			else if (elapsed < PerUs * 256)
				histogram[4]++;
			else
				histogram[5]++;
		}

		private static DefRow[] DefRows()
		{
			var rows = _defRows;
			if (rows != null)
				return rows;
			rows = new DefRow[256];
			_defRows = rows;
			return rows;
		}

		private static DefRow[] GrowDefRows(int index)
		{
			var rows = _defRows;
			var size = rows == null ? 256 : rows.Length;
			size = Math.Max(Math.Max(index + 1, size * 2), 256);
			Array.Resize(ref rows, size);
			_defRows = rows;
			return rows;
		}

		private static void AddDoTick(Thing thing, long elapsed)
		{
			var def = thing.def;
			if (def == null)
				return;
			var index = def.index;
			if (index < 0)
				return;

			var rows = DefRows();
			if (index >= rows.Length)
				rows = GrowDefRows(index);

			ref var row = ref rows[index];
			row.Ticks += elapsed;
			row.Calls++;
			if (elapsed > row.Max)
				row.Max = elapsed;
			if (row.Def == null)
			{
				row.Def = def;
				row.Name = def.defName;
			}
		}

		private static void BumpSkip(Thing thing)
		{
			var def = thing.def;
			if (def == null)
				return;
			var index = def.index;
			if (index < 0)
				return;

			var rows = DefRows();
			if (index >= rows.Length)
				rows = GrowDefRows(index);

			ref var row = ref rows[index];
			row.Skips++;
			if (row.Def == null)
			{
				row.Def = def;
				row.Name = def.defName;
			}
		}

		private static void Dump(long frameTicks)
		{
			try
			{
				var rows = _rows;
				if (rows == null)
					return;

				var anyFrame = false;
				for (var i = 0; i < rows.Length; i++)
				{
					if (rows[i].Frames != 0)
						anyFrame = true;
				}
				if (!anyFrame)
					return;

				var floorNs = MeasureTimerFloorNs();
				var sb = new StringBuilder();
				sb.AppendLine("[YaOpt-TickListProbe] ===== window " + WindowTicks + " ticks =====");
				sb.AppendLine("[YaOpt-TickListProbe] CONFIG: fastEcology=" +
					(DebugSettings.fastEcology ? "on (TickLong on plants, all buckets)" : "off") +
					"; fastListerRemove=" +
					(YaOptGlobal.Settings?.OptFastListerRemove?.Enabled == true ? "on" : "off") +
					"; instrumented=" + (_instrumented ? "yes" : "no (transpiler fallback)") +
					"; timer floor=" + floorNs.ToString("F1") + " ns/pair");

				var frameMs = frameTicks / PerMs;
				var listTicks = 0L;
				for (var i = 0; i < rows.Length; i++)
					listTicks += rows[i].TotalTicks;
				var listMs = listTicks / PerMs;
				sb.AppendLine("[YaOpt-TickListProbe] TICKLIST " + listMs.ToString("F2") + " ms of " +
					frameMs.ToString("F2") + " ms DoSingleTick (" +
					(frameMs > 0 ? (listMs * 100.0 / frameMs).ToString("F1") : "0.0") + "%), " +
					(listMs / WindowTicks).ToString("F4") + " ms/tick avg");

				sb.AppendLine("[YaOpt-TickListProbe] LIST       frames      ms  ms/tick   %all    iters" +
					"    skips  skip%  us/tick");
				for (var i = 0; i < rows.Length; i++)
				{
					var row = rows[i];
					if (row.Frames == 0)
						continue;
					var ms = row.TotalTicks / PerMs;
					sb.AppendLine("[YaOpt-TickListProbe]   " + Pad(row.Name, 8) + " " +
						row.Frames.ToString().PadLeft(8) + " " + ms.ToString("F2").PadLeft(7) + " " +
						(ms / WindowTicks).ToString("F4").PadLeft(8) + " " +
						(listTicks > 0 ? (row.TotalTicks * 100.0 / listTicks).ToString("F1") : "0.0")
							.PadLeft(5) + "% " +
						row.Iterations.ToString().PadLeft(8) + " " +
						row.Skipped.ToString().PadLeft(8) + " " +
						(row.Iterations > 0 ? (row.Skipped * 100.0 / row.Iterations).ToString("F2") : "0.00")
							.PadLeft(5) + "% " +
						(row.DoTickCalls > 0
							? (row.DoTickTicks / PerUs / row.DoTickCalls).ToString("F1") : "0").PadLeft(8));
				}

				for (var i = 0; i < rows.Length; i++)
				{
					var row = rows[i];
					if (row.Frames == 0)
						continue;
					AppendPhases(sb, row, floorNs);
				}

				var defs = _defRows;
				if (defs != null)
				{
					AppendTopDefs(sb, defs);
					AppendTopSkips(sb, defs);
				}

				if (_worstFrame > 0)
					sb.AppendLine("[YaOpt-TickListProbe] WORST FRAME: " +
						(rows[_worstFrameList].Name ?? "?") + " at tick " + _worstFrameAt + ", " +
						Ms(_worstFrame) + " ms");
				if (_worstDoTick > 0)
					sb.AppendLine("[YaOpt-TickListProbe] WORST DoTick: " +
						(_worstDoTickDef?.defName ?? "?") + " at tick " + _worstDoTickAt + ", " +
						(_worstDoTick / PerUs).ToString("F1") + " us");

				YaOptMod.Log(sb.ToString());
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("[YaOpt-TickListProbe] dump failed: " + ex);
			}
		}

		private static void AppendPhases(StringBuilder sb, ListRow row, double floorNs)
		{
			var name = row.Name ?? "?";
			sb.AppendLine("[YaOpt-TickListProbe] PHASES " + name + " (window total / us per frame):");
			sb.AppendLine("[YaOpt-TickListProbe]   register   " + Ms(row.RegisterTicks).PadLeft(8) +
				" ms " + PerFrame(row.RegisterTicks, row.Frames).PadLeft(8) + " us  items " +
				row.RegisterItems);
			sb.AppendLine("[YaOpt-TickListProbe]   deregister " + Ms(row.DeregisterTicks).PadLeft(8) +
				" ms " + PerFrame(row.DeregisterTicks, row.Frames).PadLeft(8) + " us  items " +
				row.DeregisterItems);
			sb.AppendLine("[YaOpt-TickListProbe]   main       " + Ms(row.MainTicks).PadLeft(8) +
				" ms " + PerFrame(row.MainTicks, row.Frames).PadLeft(8) + " us");

			if (!_instrumented)
			{
				sb.AppendLine("[YaOpt-TickListProbe]   loop detail unavailable (transpiler fallback); " +
					"main phase is the whole frame");
				return;
			}
			if (row.DestroyedCalls == 0)
			{
				sb.AppendLine("[YaOpt-TickListProbe]   no iterations in this window " +
					"(empty bucket, or the interval never came up)");
				return;
			}

			var accounted = row.DestroyedTicks + row.DoTickTicks + row.PreludeTicks + row.GapTicks;
			var unaccounted = row.MainTicks - accounted;
			if (unaccounted < 0)
				unaccounted = 0;

			sb.AppendLine("[YaOpt-TickListProbe]   main split: DoTick " + Ms(row.DoTickTicks) +
				" ms (" + row.DoTickCalls + " calls, " + Us(row.DoTickTicks, row.DoTickCalls) +
				" us/call, max " + (row.MaxDoTick / PerUs).ToString("F1") + " us); " +
				"Destroyed " + Ms(row.DestroyedTicks) + " ms (" + row.DestroyedCalls + " calls, " +
				RawNs(row.DestroyedTicks, row.DestroyedCalls) + " ns/call raw, " +
				NetNs(row.DestroyedTicks, row.DestroyedCalls, floorNs) + " ns net, max " +
				(row.MaxDestroyed / PerNs).ToString("F1") + " ns); " +
				"prelude " + Ms(row.PreludeTicks) + " ms; gap " + Ms(row.GapTicks) + " ms; " +
				"unaccounted " + Ms(unaccounted) + " ms");

			var hist = row.Histogram;
			if (hist != null && row.Iterations > 0)
			{
				var names = new[] { "<1us", "1-4us", "4-16us", "16-64us", "64-256us", ">256us" };
				sb.Append("[YaOpt-TickListProbe]   DoTick histogram:");
				for (var i = 0; i < names.Length && i < hist.Length; i++)
					sb.Append(" " + names[i] + "=" + hist[i]);
				sb.AppendLine();
				sb.AppendLine("[YaOpt-TickListProbe]   per iteration: " +
					(row.MainTicks / PerUs / row.Iterations).ToString("F2") +
					" us, max iterations in one frame " + row.MaxIterations +
					", worst frame tick " + row.MaxFrameAt);
			}
		}

		private static void AppendTopDefs(StringBuilder sb, DefRow[] defs)
		{
			var total = 0L;
			var order = new List<int>(64);
			for (var i = 0; i < defs.Length; i++)
			{
				if (defs[i].Calls == 0)
					continue;
				total += defs[i].Ticks;
				order.Add(i);
			}
			if (order.Count == 0)
				return;
			order.Sort((a, b) => defs[b].Ticks.CompareTo(defs[a].Ticks));

			sb.AppendLine("[YaOpt-TickListProbe] TOP THING DEFS by DoTick (inclusive, ranked):");
			sb.AppendLine("[YaOpt-TickListProbe]   " + "def".PadRight(38) +
				"      ms  share   calls  us/call   max_us  skips");
			for (var i = 0; i < order.Count && i < MaxRows; i++)
			{
				var index = order[i];
				var row = defs[index];
				var name = row.Name ?? (row.Def != null ? row.Def.defName : "index" + index);
				sb.AppendLine("[YaOpt-TickListProbe]   " + Pad(name, 38) + " " +
					Ms(row.Ticks).PadLeft(7) + " " +
					(total > 0 ? (row.Ticks * 100.0 / total).ToString("F1") : "0.0").PadLeft(5) + "% " +
					row.Calls.ToString().PadLeft(7) + " " + Us(row.Ticks, row.Calls).PadLeft(8) + " " +
					(row.Max / PerUs).ToString("F1").PadLeft(8) + " " + row.Skips.ToString().PadLeft(7));
			}
			if (order.Count > MaxRows)
				sb.AppendLine("[YaOpt-TickListProbe]   ... " + (order.Count - MaxRows) + " more def(s)");
		}

		private static void AppendTopSkips(StringBuilder sb, DefRow[] defs)
		{
			var order = new List<int>(16);
			var total = 0L;
			for (var i = 0; i < defs.Length; i++)
			{
				if (defs[i].Skips == 0)
					continue;
				total += defs[i].Skips;
				order.Add(i);
			}
			if (order.Count == 0)
				return;
			order.Sort((a, b) => defs[b].Skips.CompareTo(defs[a].Skips));

			sb.AppendLine("[YaOpt-TickListProbe] DESTROYED BUT STILL IN A BUCKET (" + total +
				" skipped checks, ranked by skips):");
			for (var i = 0; i < order.Count && i < MaxRows; i++)
			{
				var index = order[i];
				var row = defs[index];
				var name = row.Name ?? (row.Def != null ? row.Def.defName : "index" + index);
				var sweep = row.Calls + row.Skips;
				sb.AppendLine("[YaOpt-TickListProbe]   " + Pad(name, 38) + " " +
					row.Skips.ToString().PadLeft(8) + " skips  (" +
					(sweep > 0 ? (row.Skips * 100.0 / sweep).ToString("F1") : "0.0") + "% of its checks)");
			}
			if (order.Count > MaxRows)
				sb.AppendLine("[YaOpt-TickListProbe]   ... " + (order.Count - MaxRows) + " more def(s)");
		}

		private static double MeasureTimerFloorNs()
		{
			const int pairs = 4096;
			var acc = 0L;
			for (var i = 0; i < pairs; i++)
			{
				var start = Stopwatch.GetTimestamp();
				var end = Stopwatch.GetTimestamp();
				acc += end - start;
			}
			return acc / PerNs / pairs;
		}

		private static string Ms(long ticks)
		{
			return (ticks / PerMs).ToString("F2");
		}

		private static string Us(long ticks, long calls)
		{
			return calls > 0 ? (ticks / PerUs / calls).ToString("F1") : "0";
		}

		private static string PerFrame(long ticks, long frames)
		{
			return frames > 0 ? (ticks / PerUs / frames).ToString("F2") : "0.00";
		}

		private static string RawNs(long ticks, long calls)
		{
			return calls > 0 ? (ticks / PerNs / calls).ToString("F1") : "0";
		}

		private static string NetNs(long ticks, long calls, double floorNs)
		{
			if (calls <= 0)
				return "0";
			var net = ticks / PerNs / calls - floorNs;
			// A negative remainder means the check cost less than the timer pair that measured it.
			// Print it as zero rather than as a negative time.
			return (net > 0 ? net : 0).ToString("F1");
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
			_worstFrame = 0;
			_worstFrameList = 0;
			_worstFrameAt = 0;
			_worstDoTick = 0;
			_worstDoTickDef = null;
			_worstDoTickAt = 0;

			var rows = _rows;
			if (rows != null)
			{
				for (var i = 0; i < rows.Length; i++)
				{
					ref var row = ref rows[i];
					row.Frames = 0;
					row.TotalTicks = 0;
					row.RegisterTicks = 0;
					row.DeregisterTicks = 0;
					row.MainTicks = 0;
					row.PreludeTicks = 0;
					row.GapTicks = 0;
					row.DestroyedTicks = 0;
					row.DoTickTicks = 0;
					row.DestroyedCalls = 0;
					row.DoTickCalls = 0;
					row.Skipped = 0;
					row.Iterations = 0;
					row.RegisterItems = 0;
					row.DeregisterItems = 0;
					row.MaxFrame = 0;
					row.MaxFrameAt = 0;
					row.MaxDoTick = 0;
					row.MaxDestroyed = 0;
					row.MaxIterations = 0;
					if (row.Histogram != null)
						Array.Clear(row.Histogram, 0, row.Histogram.Length);
				}
			}

			// Def rows keep their Def key and name: a new window reuses them instead of resolving
			// the same defName again, the same rule the precept probe follows.
			var defs = _defRows;
			if (defs != null)
			{
				for (var i = 0; i < defs.Length; i++)
				{
					defs[i].Ticks = 0;
					defs[i].Calls = 0;
					defs[i].Skips = 0;
					defs[i].Max = 0;
				}
			}
		}

		/// <summary>
		/// Rewrites the two loop calls and inserts the two phase stamps. Every anchor is located
		/// and validated before anything is written; a mismatch returns the original sequence.
		/// </summary>
		internal static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
		{
			var list = new List<CodeInstruction>(instructions);
			var destroyed = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Destroyed));
			var doTick = AccessTools.Method(typeof(Thing), nameof(Thing.DoTick));
			var trackDestroyed = AccessTools.Method(typeof(TickListProbe), nameof(TrackDestroyed));
			var trackDoTick = AccessTools.Method(typeof(TickListProbe), nameof(TrackDoTick));
			var markRegister = AccessTools.Method(typeof(TickListProbe), nameof(MarkRegisterEnd));
			var markDeregister = AccessTools.Method(typeof(TickListProbe), nameof(MarkDeregisterEnd));
			if (destroyed == null || doTick == null || trackDestroyed == null ||
				trackDoTick == null || markRegister == null || markDeregister == null)
			{
				Warn("probe targets could not be resolved");
				return list;
			}

			var destroyedAt = -1;
			var doTickAt = -1;
			var registerClearAt = -1;
			var deregisterClearAt = -1;
			for (var i = 0; i < list.Count; i++)
			{
				var code = list[i];
				if (code.opcode != OpCodes.Call && code.opcode != OpCodes.Callvirt)
					continue;

				if (Equals(code.operand, destroyed))
				{
					if (destroyedAt >= 0)
					{
						Warn("found more than one get_Destroyed call");
						return list;
					}
					destroyedAt = i;
					continue;
				}
				if (Equals(code.operand, doTick))
				{
					if (doTickAt >= 0)
					{
						Warn("found more than one DoTick call");
						return list;
					}
					doTickAt = i;
					continue;
				}
				if (IsClearAfterField(list, i, "thingsToRegister"))
				{
					registerClearAt = i;
					continue;
				}
				if (IsClearAfterField(list, i, "thingsToDeregister"))
					deregisterClearAt = i;
			}

			if (destroyedAt < 0 || doTickAt < 0 || registerClearAt < 0 || deregisterClearAt < 0)
			{
				Warn("anchors missing (destroyed=" + destroyedAt + ", doTick=" + doTickAt +
					", registerClear=" + registerClearAt + ", deregisterClear=" + deregisterClearAt + ")");
				return list;
			}
			if (destroyedAt > doTickAt || registerClearAt > deregisterClearAt ||
				registerClearAt > destroyedAt)
			{
				Warn("anchors out of the expected order");
				return list;
			}

			// Inserting a stamp before an exception block boundary would move the block marker.
			// Vanilla has none at these two points; refuse the rewrite if that ever changes.
			if (list[registerClearAt + 1].blocks.Count != 0 ||
				list[deregisterClearAt + 1].blocks.Count != 0)
			{
				Warn("a Clear call is followed by an exception block boundary");
				return list;
			}

			// Replacements first: they keep the instruction in place, so indices stay valid and
			// labels/blocks on the call site are untouched.
			list[destroyedAt].opcode = OpCodes.Call;
			list[destroyedAt].operand = trackDestroyed;
			list[doTickAt].opcode = OpCodes.Call;
			list[doTickAt].operand = trackDoTick;

			// Higher index first so the lower insertion does not shift it. The stamp takes the
			// following instruction's labels: a branch into that point must still stamp.
			InsertStamp(list, deregisterClearAt + 1, markDeregister);
			InsertStamp(list, registerClearAt + 1, markRegister);

			_instrumented = true;
			return list;
		}

		private static bool IsClearAfterField(List<CodeInstruction> list, int index, string fieldName)
		{
			if (index <= 0)
				return false;
			var call = list[index];
			if (call.opcode != OpCodes.Callvirt || !(call.operand is MethodInfo method) ||
				method.Name != "Clear" || method.DeclaringType == null ||
				!method.DeclaringType.IsGenericType)
			{
				return false;
			}
			if (method.DeclaringType.GetGenericTypeDefinition() != typeof(List<>))
				return false;
			if (method.DeclaringType.GetGenericArguments()[0] != typeof(Thing))
				return false;

			var load = list[index - 1];
			return load.opcode == OpCodes.Ldfld && load.operand is FieldInfo field &&
				field.DeclaringType == typeof(TickList) && field.Name == fieldName;
		}

		private static void InsertStamp(List<CodeInstruction> list, int at, MethodInfo stamp)
		{
			var following = list[at];
			var instruction = new CodeInstruction(OpCodes.Call, stamp);
			instruction.labels.AddRange(following.labels);
			following.labels.Clear();
			list.Insert(at, instruction);
		}

		private static void Warn(string message)
		{
			YaOptMod.Warning("[YaOpt-TickListProbe] transpiler: " + message +
				"; TickList.Tick left untouched, phase totals only");
		}
	}
}
#endif
