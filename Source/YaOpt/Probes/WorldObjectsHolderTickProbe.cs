#if YAOPT_WORLDOBJECTS_PROBE
// WorldObjectsHolderTick probe: the world-object pass split into the defensive copy, the DoTick
// loop and the loop's own control flow, with every DoTick attributed to its WorldObjectDef.
// Compiled only when the YAOPT_WORLDOBJECTS_PROBE symbol is set:
//
//   dotnet build Source/YaOpt.sln -c Release -p:YaOptWorldObjectsProbe=true
//
// A normal build leaves this file empty; keep the probe out of shipped assemblies.
//
// What is measured, and where the boundaries come from:
//
//   TickManager.DoSingleTick calls Find.World.WorldTick() once per simulation tick, and that calls
//   worldObjects.WorldObjectsHolderTick(). The vanilla body is exactly two phases:
//
//     1. copy      tmpWorldObjects.Clear(); tmpWorldObjects.AddRange(worldObjects);
//     2. main loop for (i = 0; i < tmpWorldObjects.Count; i++) tmpWorldObjects[i].DoTick();
//
//   Phase 1 has no branch to anchor on, so the transpiler stamps one timestamp right after the
//   AddRange call: everything before that stamp is the copy. The copy volume is snapshotted in the
//   prefix from worldObjects.Count before the body clears or copies anything.
//
// How the main loop is split:
//
//     callvirt WorldObject::DoTick()  ->  call WorldObjectsHolderTickProbe.TrackDoTick(WorldObject)
//
//   A stack-neutral replacement: DoTick takes one WorldObject and returns void, the wrapper takes
//   the same argument and returns void. The wrapper records entry and exit stamps and remembers the
//   exit in _lastEnd. The next entry charges the difference to GAP: the for-increment, the bounds
//   check, the List indexer, the branch and the call site itself. The leftover against the measured
//   main phase is printed as UNACCOUNTED so broken accounting is visible instead of being folded
//   into DoTick.
//
// The interval split reads the body's own state instead of copying its predicate:
//
//   WorldObject.DoTick increments tickDelta and resets it to 0 inside the branch that runs
//   TickInterval. So tickDelta == 0 read after the call means "the interval phase ran on this
//   call"; any other value means "Tick only". Re-deriving the condition
//   (tickDelta > UpdateRateTicks || GenTicks.IsTickInterval(offset, rate)) would duplicate logic
//   that OptFastTickInterval rewrites, and would lie the moment a mod overrides UpdateRateTicks or
//   UpdateRateTickOffset; reading the side effect cannot.
//
//   That split is the reason this probe exists. UpdateRateTicks is 15 while the world map is not on
//   screen and 1 while it is, and the interval arm also fires on the per-object tick-interval
//   offset, so the branch runs on a small fraction of ticks normally and on every tick once the
//   player opens the world view. The CONFIG line names the rate the window ran under; the two call
//   counts in the dump then show whether the world view was open for most of it.
//
// Why nothing is sampled:
//
//   The phase split only closes if the per-iteration buckets sum to the measured main phase, so
//   every iteration is timed. A save carries tens to low hundreds of world objects, not thousands,
//   so four timestamps per object stay cheap next to the tick they sit in.
//
// What the numbers are good for:
//
//   - COPY: one whole-list AddRange per tick. A per-object figure near the timer floor is the
//     floor, not the copy; read the phase total next to the objects/frame figure.
//   - PLAIN vs INTERVAL: the every-tick comp walk versus the periodic one.
//     OptSkipEmptyWorldObjectTick targets the former and OptFastTickInterval the IsTickInterval
//     divide in the latter's gate. Build with each option off and on to size them on a real save.
//   - Per-def table: int_ms is the part of that def's row that also ran TickInterval, and int% is
//     how often that happened. Caravan is usually the leader there because its interval arm
//     carries the caravan needs, pather, tend and drug-policy chain; its plain arm is a base Tick
//     walk over comps. Do not read a high us/call on such a row as per-tick cost.
//
// Known limits, so the output is not over-read:
//
//   - DoTick is inclusive. Comp ticks, TickInterval and the holder fan-out at the end of the body
//     (ImportantPawnComp's pawn tick, for example) all sit inside the object's row.
//   - The interval flag is read after the body returns, so a body that throws still records its
//     partial time through try/finally but its flag falls back to "plain". Vanilla logs and keeps
//     going, which is what the player pays; only the split is approximate there.
//   - The per-def table reads worldObject.def after the timestamp is taken, so the probe's own
//     bookkeeping sits in GAP (about 2 ns per iteration), not in DoTick.
//   - A per-call figure below ~10 ns is the wrapper's own call overhead, not the object's cost.
//   - Publicized private members are read directly (worldObjects in the prefix, tickDelta in the
//     wrapper). A runtime that strips publicizing throws on the first tick; the probe is
//     diagnostic only and never ships.
//   - If any transpiler anchor is missing nothing is rewritten: prefix/postfix still report the
//     frame total, the dump prints instrumented=no and every phase column stays at zero. A
//     half-instrumented method would be worse than none.
//   - If the body throws before the postfix the frame is lost; the next prefix resets all frame
//     state, so a lost frame cannot corrupt the following one.
//   - The ledger is plain static, not [ThreadStatic]. WorldObjectsHolderTick runs inside
//     World.WorldTick on the Unity main thread and never from a worker. A nested call is detected
//     and left unmeasured instead.
//   - The probe's own loop split sees DoTick call sites, and the tick buckets never reach one: they
//     call Tick and TickInterval directly on the objects that are due. The bucket path is therefore
//     timed through the scheduler's own walk (RingStart / RingAfterTick / RingAfterInterval), which
//     exists only in probe builds, and a window that ran that way prints "mode bucket path" with the
//     two phases apart. The DoTick columns stay empty there by construction, not because nothing ran;
//     CopyItems (snapshotted in the prefix) is what proves the holder was not empty.
//   - The bucket path prints its own CHECK line: objects copied per frame against walks per frame, with
//     the number expected from the scheduler's membership and period beside it. That is what separates
//     "the ring visited one fifteenth of the list" from "the ring visited nothing".
//   - A window can contain both paths: the ring stands down when a mod patches the loop mid-session, and
//     takes over when the world view closes. Such a window prints "mode mixed" and both blocks, because
//     neither block's leftover belongs to the other and a single-mode reading makes a negative object
//     difference look like broken accounting.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using YaOpt.Prepatch;
using YaOpt.Settings;

namespace YaOpt.Helpers
{
	internal static class WorldObjectsHolderTickProbe
	{
		/// <summary>Ticks per dump window, matching the AI, precept, need and tick-list probes.</summary>
		internal const int WindowTicks = 600;

		private const int MaxRows = 20;

		private const int HistogramBuckets = 6;

		// Stopwatch.Frequency is a runtime value, so these stay static readonly (the same shape the
		// tick-list and precept probes use) rather than const.
		private static readonly double PerMs = Stopwatch.Frequency / 1000.0;
		private static readonly double PerUs = Stopwatch.Frequency / 1000000.0;
		private static readonly double PerNs = Stopwatch.Frequency / 1000000000.0;

		/// <summary>One WorldObjectsHolderTick frame. There is exactly one holder, so one row.</summary>
		private struct FrameRow
		{
			internal long Frames;
			internal long TotalTicks;
			internal long CopyTicks;
			internal long MainTicks;
			internal long PreludeTicks;
			internal long GapTicks;
			internal long DoTickTicks;
			internal long DoTickCalls;
			internal long IntervalTicks;
			internal long IntervalCalls;
			internal long PlainTicks;
			internal long PlainCalls;
			internal long CopyItems;
			internal long RingTickTicks;
			internal long RingIntervalTicks;
			internal long RingWalkCalls;
			internal long RingDoTickTicks;
			internal long RingDoTickCalls;
			internal long MaxRingWalk;
			internal long MaxFrame;
			internal int MaxFrameAt;
			internal long MaxCopy;
			internal long MaxDoTick;
			internal long MaxIntervalCall;
			internal long MaxPlainCall;
			internal int MaxObjects;
			internal long[] Histogram;
		}

		private struct DefRow
		{
			internal WorldObjectDef Def;
			internal string Name;
			internal long Ticks;
			internal long Calls;
			internal long IntervalTicks;
			internal long IntervalCalls;
			internal long RingTicks;
			internal long RingCalls;
			internal long RingTickTicks;
			internal long RingIntervalTicks;
			internal long RingMax;
			internal long Max;
		}

		private static FrameRow _frame;
		private static DefRow[] _defRows;

		private static long _frameStart;
		private static long _copyEnd;
		private static long _lastEnd;
		private static int _depth;
		private static bool _active;
		private static bool _instrumented;
		private static int _calls;
		private static int _copyItems;

		private static int _windowTicks;
		private static long _frameTicks;

		private static long _unkeyedTicks;
		private static long _unkeyedCalls;

		private static long _worstFrame;
		private static int _worstFrameAt;
		private static int _worstFrameObjects;
		private static long _worstDoTick;
		private static WorldObjectDef _worstDoTickDef;
		private static int _worstDoTickAt;

		private static int _rateSample = -1;
		private static bool _worldSelectedSample;

		// Carries the Tick half of a ring walk to the Interval half, so the two phases can be reported
		// apart while the def row gets the pair as one number.
		private static long _ringTickElapsed;

		/// <summary>Same buckets as the DoTick histogram, so the two are readable side by side.</summary>
		private static readonly string[] HistogramNames =
			{ "<1us", "1-4us", "4-16us", "16-64us", "64-256us", ">256us" };

		private static long[] _ringHistogram;

		// The single most expensive walk of the window, with its two phases kept apart: a settlement whose
		// stock exists spends its time inside TickInterval, an every-tick object inside DoTick.
		private static long _worstRingWalk;
		private static WorldObjectDef _worstRingWalkDef;
		private static int _worstRingWalkAt;
		private static long _worstRingWalkTick;
		private static long _worstRingWalkInterval;

		/// <summary>The game tick whose holder frame the bucket path measured itself, or -1.</summary>
		/// <remarks>
		/// The bucket path runs inside this mod's own prefix, and that prefix returns false. Harmony keeps
		/// calling the prefixes that follow it, so the probe's prefix can run after the walk instead of
		/// before it - and a frame opened at that point has nothing left to enclose. The walk therefore
		/// opens its own frame; this field is the latch that stops the prefix from opening a second, empty
		/// one for the same tick, which would double <see cref="FrameRow.Frames"/> and halve every per-frame
		/// figure in the window.
		/// </remarks>
		private static int _ringFrameTick = -1;

		/// <summary>Frames the bucket path opened itself, i.e. the prefix did not cover the walk.</summary>
		private static int _ringOwnedFrames;

		/// <summary>
		/// Holder ticks the walk ran in, however its frame was opened.
		/// </summary>
		/// <remarks>
		/// A mixed window has fewer ring walks than members / period, because the world map takes the loop
		/// back for part of it. The expected figure is scaled by this count rather than by the whole window,
		/// so 472 of 600 holder ticks reads as 1.07 expected walks instead of an apparent shortfall.
		/// </remarks>
		private static int _ringFrames;

		/// <summary>Holder frames skipped because the walk had already measured that tick.</summary>
		private static int _suppressedFrames;

		/// <summary>How often the walk asked for a timestamp, and how often no frame was open.</summary>
		private static int _ringStartCalls;
		private static int _ringStartMisses;

		/// <summary>True when the loop was rewritten to call the wrapper.</summary>
		internal static bool Instrumented => _instrumented;

		private static ref FrameRow Frame()
		{
			if (_frame.Histogram == null)
				_frame.Histogram = new long[HistogramBuckets];
			return ref _frame;
		}

		/// <summary>Opens one WorldObjectsHolderTick frame and snapshots the copy volume.</summary>
		internal static void EnterFrame(WorldObjectsHolder holder)
		{
			if (_ringFrameTick == GenTicks.TicksGame)
			{
				// The walk already measured this tick. Opening a second frame here would count the same
				// holder tick twice and add a frame whose work is zero, so it is dropped instead - and the
				// count of drops is printed, because they are the symptom of the prefix running after the
				// walk, not a normal event.
				_suppressedFrames++;
				_active = false;
				_depth = 0;
				return;
			}

			_depth++;
			if (_depth != 1)
			{
				// WorldObjectsHolderTick does not re-enter in vanilla. Treat a nested call as
				// unmeasured so the outer frame's buckets stay balanced instead of charged twice.
				_active = false;
				return;
			}

			_active = true;
			_calls = 0;
			// Read before the body runs: the copy is AddRange over exactly this list, and nothing
			// between the prefix and that call can change its count.
			_copyItems = holder != null ? holder.worldObjects.Count : 0;
			_copyEnd = 0;
			_lastEnd = 0;

			// Ask the object for the rate instead of restating the vanilla expression. The period is a
			// setting here and an override point for other mods, so a literal 15 in the dump is a guess
			// that stops matching the run it describes - and it reads as a bug when the interval count
			// then disagrees with it.
			var first = holder != null && holder.worldObjects.Count > 0 ? holder.worldObjects[0] : null;
			_rateSample = first != null ? first.UpdateRateTicks : -1;
			_worldSelectedSample = WorldRendererUtility.WorldSelected;

			ref var frame = ref Frame();
			frame.Frames++;
			_frameStart = Stopwatch.GetTimestamp();
		}

		/// <summary>Closes the frame and folds every phase into the window.</summary>
		internal static void LeaveFrame()
		{
			if (_depth > 0)
				_depth--;
			if (!_active || _depth != 0)
				return;
			_active = false;

			var now = Stopwatch.GetTimestamp();
			ref var frame = ref Frame();

			var total = now - _frameStart;
			if (total < 0)
				total = 0;

			frame.TotalTicks += total;
			frame.CopyItems += _copyItems;

			if (_copyEnd != 0)
			{
				var copy = _copyEnd - _frameStart;
				if (copy > 0)
				{
					frame.CopyTicks += copy;
					if (copy > frame.MaxCopy)
						frame.MaxCopy = copy;
				}
				var main = now - _copyEnd;
				if (main > 0)
					frame.MainTicks += main;
			}
			else
			{
				// Transpiler fallback: no copy boundary was stamped, so the whole frame is "main".
				// The dump states that the phase split is unavailable instead of reporting zeros.
				frame.MainTicks += total;
			}

			if (total > frame.MaxFrame)
			{
				frame.MaxFrame = total;
				frame.MaxFrameAt = _windowTicks + 1;
			}
			if (_calls > frame.MaxObjects)
				frame.MaxObjects = _calls;
			if (total > _worstFrame)
			{
				_worstFrame = total;
				_worstFrameAt = _windowTicks + 1;
				_worstFrameObjects = _calls;
			}
		}

		/// <summary>End of the copy; the transpiler inserts this after the AddRange call.</summary>
		internal static void MarkCopyEnd()
		{
			if (!_active || _copyEnd != 0)
				return;
			_copyEnd = Stopwatch.GetTimestamp();
			// Seeds the first iteration's gap the same way the tick-list probe seeds its prelude.
			_lastEnd = _copyEnd;
		}

		/// <summary>Times one WorldObject.DoTick and charges it to its def and to its phase.</summary>
		internal static void TrackDoTick(WorldObject worldObject)
		{
			if (!_active)
			{
				worldObject.DoTick();
				return;
			}

			var start = Stopwatch.GetTimestamp();
			if (_lastEnd != 0)
			{
				var gap = start - _lastEnd;
				if (gap > 0)
				{
					ref var pending = ref Frame();
					if (_calls == 0)
						pending.PreludeTicks += gap;
					else
						pending.GapTicks += gap;
				}
			}

			// False for a throwing body: the flag is only meaningful once the body returned, and a
			// failed tick is charged to the plain row rather than guessed at.
			var interval = false;
			try
			{
				worldObject.DoTick();
				// tickDelta is reset to 0 only inside the branch that ran TickInterval.
				interval = worldObject.tickDelta == 0;
			}
			finally
			{
				var end = Stopwatch.GetTimestamp();
				var elapsed = end - start;
				if (elapsed < 0)
					elapsed = 0;
				_lastEnd = end;
				RecordDoTick(worldObject, elapsed, interval);
			}
		}

		private static void RecordDoTick(WorldObject worldObject, long elapsed, bool interval)
		{
			ref var frame = ref Frame();
			frame.DoTickTicks += elapsed;
			frame.DoTickCalls++;
			_calls++;

			if (interval)
			{
				frame.IntervalTicks += elapsed;
				frame.IntervalCalls++;
				if (elapsed > frame.MaxIntervalCall)
					frame.MaxIntervalCall = elapsed;
			}
			else
			{
				frame.PlainTicks += elapsed;
				frame.PlainCalls++;
				if (elapsed > frame.MaxPlainCall)
					frame.MaxPlainCall = elapsed;
			}

			if (elapsed > frame.MaxDoTick)
				frame.MaxDoTick = elapsed;
			if (elapsed > _worstDoTick)
			{
				_worstDoTick = elapsed;
				_worstDoTickDef = worldObject.def;
				_worstDoTickAt = _windowTicks + 1;
			}

			AddHistogram(frame.Histogram, elapsed);
			AddDoTick(worldObject, elapsed, interval);
		}

		/// <summary>
		/// Starts timing one object the tick buckets are about to visit.
		/// </summary>
		/// <remarks>
		/// Called from the scheduler's own walk. The DoTick call site this probe rewrites is not on the
		/// ring's path at all - the ring calls Tick and TickInterval directly - so without these entry
		/// points a window with the buckets active reports zero calls and no cost. Returns 0 when no frame
		/// is open, which every ring entry point reads as "not measuring".
		/// </remarks>
		internal static long RingStart()
		{
			_ringStartCalls++;
			if (_active)
				return Stopwatch.GetTimestamp();

			_ringStartMisses++;
			return 0;
		}

		/// <summary>
		/// Opens the measurement frame from the walk itself, when no frame is open yet.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The probe's prefix is not guaranteed to run before the walk: the bucket path is inside a prefix
		/// of this mod that returns false, and Harmony carries on with the prefixes after it. A frame opened
		/// there encloses nothing, which is how a window with the ring running reported zero walks and a
		/// main phase of 0.02 ms - the cost of two timestamps, not of the loop.
		/// </para>
		/// <para>
		/// So the walk opens its own frame when the prefix did not. Sampling happens before the frame's
		/// start stamp so the probe's own reads are not charged to the loop.
		/// </para>
		/// </remarks>
		/// <returns>True when this call opened the frame, which the caller must close.</returns>
		internal static bool RingFrameEnter(List<WorldObject> objects)
		{
			// Counted before the early return: a frame the prefix already opened is still a holder tick the
			// walk ran in, and the expected-volume figure has to know about it either way.
			_ringFrames++;

			// A nested bucket path cannot happen - the walk runs once per holder tick - but a frame
			// already open means the prefix did its job and this call has nothing to add.
			if (_active || _depth != 0)
				return false;

			_ringFrameTick = GenTicks.TicksGame;
			_ringOwnedFrames++;

			_calls = 0;
			_copyItems = objects != null ? objects.Count : 0;
			_copyEnd = 0;
			_lastEnd = 0;
			_rateSample = objects != null && objects.Count > 0 ? objects[0].UpdateRateTicks : -1;
			_worldSelectedSample = WorldRendererUtility.WorldSelected;

			_active = true;
			_depth = 1;
			ref var frame = ref Frame();
			frame.Frames++;
			_frameStart = Stopwatch.GetTimestamp();
			return true;
		}

		/// <summary>Closes a frame <see cref="RingFrameEnter"/> opened.</summary>
		internal static void RingFrameLeave(bool opened)
		{
			if (!opened || !_active)
				return;
			LeaveFrame();
		}

		/// <summary>Closes the Tick half and opens the interval half of one ring walk.</summary>
		internal static long RingAfterTick(long start, WorldObject worldObject)
		{
			if (start == 0)
				return 0;

			var now = Stopwatch.GetTimestamp();
			_ringTickElapsed = now - start;
			if (_ringTickElapsed < 0)
				_ringTickElapsed = 0;
			Frame().RingTickTicks += _ringTickElapsed;
			return now;
		}

		/// <summary>Closes the interval half of one ring walk and charges the pair to its def.</summary>
		internal static void RingAfterInterval(long start, WorldObject worldObject)
		{
			if (start == 0)
				return;

			var elapsed = Stopwatch.GetTimestamp() - start;
			if (elapsed < 0)
				elapsed = 0;

			var tick = _ringTickElapsed;
			var pair = elapsed + tick;

			ref var frame = ref Frame();
			frame.RingIntervalTicks += elapsed;
			frame.RingWalkCalls++;

			if (pair > frame.MaxRingWalk)
				frame.MaxRingWalk = pair;

			if (pair > _worstRingWalk)
			{
				_worstRingWalk = pair;
				_worstRingWalkDef = worldObject.def;
				_worstRingWalkAt = _windowTicks + 1;
				_worstRingWalkTick = tick;
				_worstRingWalkInterval = elapsed;
			}

			AddHistogram(RingHistogram(), pair);
			AddRing(worldObject, tick, elapsed);
		}

		/// <summary>Times the DoTick the ring runs for an object that has to be visited every tick.</summary>
		internal static void RingAfterDoTick(long start, WorldObject worldObject)
		{
			if (start == 0)
				return;

			var elapsed = Stopwatch.GetTimestamp() - start;
			if (elapsed < 0)
				elapsed = 0;

			ref var frame = ref Frame();
			frame.RingDoTickTicks += elapsed;
			frame.RingDoTickCalls++;
			AddRing(worldObject, 0, elapsed);
		}

		private static long[] RingHistogram()
		{
			var histogram = _ringHistogram;
			if (histogram != null)
				return histogram;
			histogram = new long[HistogramBuckets];
			_ringHistogram = histogram;
			return histogram;
		}

		private static void AddRing(WorldObject worldObject, long tick, long interval)
		{
			var def = worldObject.def;
			var elapsed = tick + interval;
			if (def == null || def.index < 0)
			{
				_unkeyedCalls++;
				_unkeyedTicks += elapsed;
				return;
			}

			var index = def.index;
			var rows = DefRows();
			if (index >= rows.Length)
				rows = GrowDefRows(index);

			ref var row = ref rows[index];
			row.RingTicks += elapsed;
			row.RingCalls++;
			row.RingTickTicks += tick;
			row.RingIntervalTicks += interval;
			if (elapsed > row.RingMax)
				row.RingMax = elapsed;
			if (row.Def == null)
			{
				row.Def = def;
				row.Name = def.defName;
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
			rows = new DefRow[64];
			_defRows = rows;
			return rows;
		}

		private static DefRow[] GrowDefRows(int index)
		{
			var rows = _defRows;
			var size = rows == null ? 64 : rows.Length;
			size = Math.Max(Math.Max(index + 1, size * 2), 64);
			Array.Resize(ref rows, size);
			_defRows = rows;
			return rows;
		}

		private static void AddDoTick(WorldObject worldObject, long elapsed, bool interval)
		{
			var def = worldObject.def;
			if (def == null || def.index < 0)
			{
				_unkeyedCalls++;
				_unkeyedTicks += elapsed;
				return;
			}

			var index = def.index;
			var rows = DefRows();
			if (index >= rows.Length)
				rows = GrowDefRows(index);

			ref var row = ref rows[index];
			row.Ticks += elapsed;
			row.Calls++;
			if (elapsed > row.Max)
				row.Max = elapsed;
			if (interval)
			{
				row.IntervalTicks += elapsed;
				row.IntervalCalls++;
			}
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
				ref var frame = ref Frame();
				if (frame.Frames == 0)
					return;

				var floorNs = MeasureTimerFloorNs();
				var sb = new StringBuilder();
				sb.AppendLine("[YaOpt-WorldObjectsProbe] ===== window " + WindowTicks + " ticks =====");
				sb.AppendLine("[YaOpt-WorldObjectsProbe] CONFIG: emptyWorldObjectTick=" +
					On(YaOptGlobal.Settings?.OptSkipEmptyWorldObjectTick) +
					" (patched=" + (PrepatcherState.WorldObjectCompTickPatched ? "yes" : "no") +
					", active=" + (PrepatcherState.WorldObjectCompTickActive ? "yes" : "no") + ")" +
					"; fastTickInterval=" + On(YaOptGlobal.Settings?.OptFastTickInterval) +
					"; slowWorldObjectTick=" + On(YaOptGlobal.Settings?.OptSlowWorldObjectTick) +
					" (patched=" + (PrepatcherState.WorldObjectPeriodPatched ? "yes" : "no") +
					", active=" + (WorldObjectPeriodGate.Active ? "yes" : "no") +
					", period=" + (YaOptGlobal.Settings?.WorldObjectTickPeriod.ToString() ?? "n/a") + ")" +
					"; worldSelected=" + (_worldSelectedSample ? "yes" : "no") +
					"; UpdateRateTicks=" + (_rateSample >= 0 ? _rateSample.ToString() : "n/a (holder empty)") +
					"; fastEcology=" + (DebugSettings.fastEcology ? "on" : "off") +
					"; instrumented=" + (_instrumented ? "yes (copy stamp + DoTick wrapper)" : "no (transpiler fallback)") +
					"; timer floor=" + floorNs.ToString("F1") + " ns/pair");

				var frameMs = frameTicks / PerMs;
				var holderMs = frame.TotalTicks / PerMs;
				sb.AppendLine("[YaOpt-WorldObjectsProbe] HOLDER: " + holderMs.ToString("F2") + " ms of " +
					frameMs.ToString("F2") + " ms DoSingleTick (" +
					(frameMs > 0 ? (holderMs * 100.0 / frameMs).ToString("F2") : "0.00") + "%), " +
					(holderMs / WindowTicks).ToString("F4") + " ms/tick avg, " +
					(frame.Frames > 0 ? (frame.DoTickCalls * 1.0 / frame.Frames).ToString("F1") : "0.0") +
					" DoTick/frame, " +
					(frame.Frames > 0 ? (frame.CopyItems * 1.0 / frame.Frames).ToString("F1") : "0.0") +
					" in the holder");

				AppendPhases(sb, frame, floorNs);
				AppendTopDefs(sb);
				AppendRingDefs(sb);

				if (_worstFrame > 0)
					sb.AppendLine("[YaOpt-WorldObjectsProbe] WORST FRAME: tick " + _worstFrameAt + ", " +
						Ms(_worstFrame) + " ms, " + _worstFrameObjects + " objects");
				if (_worstDoTick > 0)
					sb.AppendLine("[YaOpt-WorldObjectsProbe] WORST DoTick: " +
						(_worstDoTickDef?.defName ?? "?") + " at tick " + _worstDoTickAt + ", " +
						(_worstDoTick / PerUs).ToString("F1") + " us");
				if (_worstRingWalk > 0)
					sb.AppendLine("[YaOpt-WorldObjectsProbe] WORST ring walk: " +
						(_worstRingWalkDef?.defName ?? "?") + " at tick " + _worstRingWalkAt + ", " +
						(_worstRingWalk / PerUs).ToString("F1") + " us (Tick " +
						(_worstRingWalkTick / PerUs).ToString("F2") + " us, TickInterval " +
						(_worstRingWalkInterval / PerUs).ToString("F2") + " us)");

				YaOptMod.Log(sb.ToString());
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("[YaOpt-WorldObjectsProbe] dump failed: " + ex);
			}
		}

		private static void AppendPhases(StringBuilder sb, FrameRow frame, double floorNs)
		{
			sb.AppendLine("[YaOpt-WorldObjectsProbe] PHASES (window total / us per frame):");
			sb.AppendLine("[YaOpt-WorldObjectsProbe]   copy       " + Ms(frame.CopyTicks).PadLeft(8) +
				" ms " + PerFrame(frame.CopyTicks, frame.Frames).PadLeft(8) + " us  items " +
				frame.CopyItems + " (" + RawNs(frame.CopyTicks, frame.CopyItems) + " ns/object raw, " +
				NetNs(frame.CopyTicks, frame.CopyItems, floorNs) + " ns net, max frame " +
				Ms(frame.MaxCopy) + " ms" +
				(frame.CopyTicks == 0 && frame.CopyItems > 0
					? "; no copy ran at all, because the bucket path skips the body"
					: string.Empty) + ")");
			sb.AppendLine("[YaOpt-WorldObjectsProbe]   main       " + Ms(frame.MainTicks).PadLeft(8) +
				" ms " + PerFrame(frame.MainTicks, frame.Frames).PadLeft(8) + " us");

			if (!_instrumented)
			{
				sb.AppendLine("[YaOpt-WorldObjectsProbe]   loop detail unavailable (transpiler fallback); " +
					"the copy phase is inside the total");
				return;
			}

			var ring = frame.RingWalkCalls > 0 || frame.RingDoTickCalls > 0;
			var vanilla = frame.DoTickCalls > 0;

			// Both paths can run inside one window: the ring stands down when a mod patches the loop, takes
			// over when the world view closes, and a slider move rebuilds it. Each block then covers its own
			// share, and neither block's leftover belongs to the other, so both are printed instead of
			// picking one. Reading a mixed window as a single mode is what makes an object difference of
			// -310 look like broken accounting.
			if (ring && vanilla)
				sb.AppendLine("[YaOpt-WorldObjectsProbe]   mode       mixed (both paths ran in this window; " +
					"each block below covers its own share)");
			else if (ring)
				sb.AppendLine("[YaOpt-WorldObjectsProbe]   mode       bucket path (the loop was taken over)");

			if (ring)
				AppendRingPhases(sb, frame, floorNs);
			if (vanilla)
				AppendVanillaPhases(sb, frame, ring);
			if (ring || vanilla)
				return;

			// An empty holder and a skipped loop read the same from the loop's side and mean opposite
			// things, so print which one it was. CopyItems is snapshotted in the prefix, before the body
			// can clear anything: non-zero means the objects were there and the body never ran.
			if (frame.CopyItems == 0)
			{
				sb.AppendLine("[YaOpt-WorldObjectsProbe]   the holder was empty every tick (nothing to measure)");
				return;
			}

			sb.AppendLine("[YaOpt-WorldObjectsProbe]   the loop was skipped with " +
				(frame.CopyItems * 1.0 / frame.Frames).ToString("F1") + " objects/frame waiting, and the " +
				"bucket path reported nothing: the scheduler walked no object and called no DoTick. Either " +
				"the ring is empty (every object on the every-tick path would still call DoTick) or the " +
				"probe hooks are missing." +
				" The walk asked for a timestamp " + _ringStartCalls + " times, " + _ringStartMisses +
				" of them with no frame open (" + _ringOwnedFrames + " frames opened from the walk, " +
				_suppressedFrames + " holder frames suppressed).");
		}

		/// <summary>Prints the vanilla loop's split, for a window that ran it.</summary>
		private static void AppendVanillaPhases(StringBuilder sb, FrameRow frame, bool mixed)
		{
			var accounted = frame.DoTickTicks + frame.PreludeTicks + frame.GapTicks;
			var unaccounted = frame.MainTicks - accounted;
			if (unaccounted < 0)
				unaccounted = 0;

			sb.AppendLine("[YaOpt-WorldObjectsProbe]   main split: DoTick " + Ms(frame.DoTickTicks) +
				" ms (" + frame.DoTickCalls + " calls, " + Us(frame.DoTickTicks, frame.DoTickCalls) +
				" us/call, max " + (frame.MaxDoTick / PerUs).ToString("F1") + " us); " +
				"prelude " + Ms(frame.PreludeTicks) + " ms; gap " + Ms(frame.GapTicks) + " ms; " +
				(mixed
					? "unaccounted not reported (main also holds the bucket path)"
					: "unaccounted " + Ms(unaccounted) + " ms"));

			// The two phase rows are inclusive of Tick and of the holder fan-out, so the difference
			// between their per-call figures is the TickInterval body, not the whole interval call.
			sb.AppendLine("[YaOpt-WorldObjectsProbe]   plain      " + Ms(frame.PlainTicks).PadLeft(8) +
				" ms " + frame.PlainCalls.ToString().PadLeft(8) + " calls " +
				Us(frame.PlainTicks, frame.PlainCalls).PadLeft(8) + " us/call  max " +
				(frame.MaxPlainCall / PerUs).ToString("F1") + " us");
			sb.AppendLine("[YaOpt-WorldObjectsProbe]   interval   " + Ms(frame.IntervalTicks).PadLeft(8) +
				" ms " + frame.IntervalCalls.ToString().PadLeft(8) + " calls " +
				Us(frame.IntervalTicks, frame.IntervalCalls).PadLeft(8) + " us/call  max " +
				(frame.MaxIntervalCall / PerUs).ToString("F1") + " us");

			var hist = frame.Histogram;
			if (hist != null)
			{
				sb.Append("[YaOpt-WorldObjectsProbe]   DoTick histogram:");
				for (var i = 0; i < HistogramNames.Length && i < hist.Length; i++)
					sb.Append(" " + HistogramNames[i] + "=" + hist[i]);
				sb.AppendLine();
			}

			// The copy is the loop's own source, so these two volumes are the same number unless
			// something rewrote the list mid-loop, or the other path held part of the window.
			var copied = frame.Frames > 0 ? frame.CopyItems * 1.0 / frame.Frames : 0.0;
			var ticked = frame.Frames > 0 ? frame.DoTickCalls * 1.0 / frame.Frames : 0.0;
			sb.AppendLine("[YaOpt-WorldObjectsProbe] CHECK: copied " + copied.ToString("F1") +
				" objects/frame, ticked " + ticked.ToString("F1") + " (difference " +
				(ticked - copied).ToString("F1") + ")" +
				(mixed ? "; the rest went through the bucket path" : string.Empty) +
				(_unkeyedCalls > 0
					? "; unkeyed " + _unkeyedCalls + " calls (" + Ms(_unkeyedTicks) +
						" ms, world object with no def)"
					: string.Empty) +
				"; max objects in one frame " + frame.MaxObjects +
				"; worst frame tick " + frame.MaxFrameAt);
		}

		/// <summary>Prints the bucket path, which reaches no DoTick call site to time.</summary>
		/// <remarks>
		/// The two phases the ring calls are timed separately because they are not comparable work:
		/// <c>Tick</c> is empty for a ring member by construction (the eligibility test rejects any object
		/// whose comps override <c>CompTick</c>), while <c>TickInterval</c> carries the real per-period work
		/// and receives the whole period as its delta.
		/// </remarks>
		private static void AppendRingPhases(StringBuilder sb, FrameRow frame, double floorNs)
		{
			var pair = frame.RingTickTicks + frame.RingIntervalTicks;
			var walks = frame.RingWalkCalls;
			var perFrame = frame.Frames > 0 ? walks * 1.0 / frame.Frames : 0.0;

			sb.AppendLine("[YaOpt-WorldObjectsProbe]   ring walk  " + Ms(pair).PadLeft(8) +
				" ms " + perFrame.ToString("F2").PadLeft(8) + " walks/frame  " +
				Us(pair, walks).PadLeft(6) + " us/walk  max " + (frame.MaxRingWalk / PerUs).ToString("F1") + " us");
			sb.AppendLine("[YaOpt-WorldObjectsProbe]   ring split: Tick " + Ms(frame.RingTickTicks) +
				" ms, TickInterval " + Ms(frame.RingIntervalTicks) + " ms (" +
				NetNs(pair, walks, floorNs) + " ns net per walk)");

			if (frame.RingDoTickCalls > 0)
			{
				sb.AppendLine("[YaOpt-WorldObjectsProbe]   every tick " + Ms(frame.RingDoTickTicks).PadLeft(8) +
					" ms " + (frame.Frames > 0 ? (frame.RingDoTickCalls * 1.0 / frame.Frames).ToString("F2") : "0.00")
						.PadLeft(8) + " DoTick/frame  " +
					Us(frame.RingDoTickTicks, frame.RingDoTickCalls).PadLeft(6) + " us/call");
			}

			var ringHist = _ringHistogram;
			if (ringHist != null && walks > 0)
			{
				sb.Append("[YaOpt-WorldObjectsProbe]   walk histogram:");
				for (var i = 0; i < HistogramNames.Length && i < ringHist.Length; i++)
					sb.Append(" " + HistogramNames[i] + "=" + ringHist[i]);
				sb.AppendLine();
			}

			// Only meaningful when nothing else ran: in a mixed window MainTicks also holds the vanilla
			// loop, and subtracting one path's cost from it would report the other path as overhead.
			if (frame.DoTickCalls == 0)
			{
				// What is left of the measured loop is the walk itself: index, list access, the two calls and
				// the tickDelta reset. Printed rather than folded away, so a broken accounting shows up here.
				var unaccounted = frame.MainTicks - pair - frame.RingDoTickTicks;
				if (unaccounted < 0)
					unaccounted = 0;
				sb.AppendLine("[YaOpt-WorldObjectsProbe]   loop overhead " + Ms(unaccounted) + " ms; " +
					"copied " + (frame.Frames > 0 ? (frame.CopyItems * 1.0 / frame.Frames).ToString("F1") : "0.0") +
					" objects/frame were offered to it");
			}

			// The volume half of the claim: how much of the copied list the ring actually visited. Expected
			// is members divided by period, so a ring that walks nothing, or one that walks the whole list,
			// reads as a mismatch instead of as an unexplained fast window.
			var copied = frame.Frames > 0 ? frame.CopyItems * 1.0 / frame.Frames : 0.0;
			var everyPerFrame = frame.Frames > 0 ? frame.RingDoTickCalls * 1.0 / frame.Frames : 0.0;
			var held = WorldObjectTickScheduler.RingCount;
			var period = WorldObjectTickScheduler.Interval;
			var share = frame.Frames > 0 ? _ringFrames * 1.0 / frame.Frames : 0.0;
			var expected = period > 0 ? held * share / period : 0.0;
			sb.AppendLine("[YaOpt-WorldObjectsProbe] CHECK: copied " + copied.ToString("F1") +
				" objects/frame, walked " + perFrame.ToString("F2") + " through the ring (expected " +
				expected.ToString("F2") + " from " + held + " members at period " + period + " over " +
				_ringFrames + " of " + frame.Frames + " holder ticks), " +
				WorldObjectTickScheduler.EveryTickCount + " on the every-tick path, so " +
				// The every-tick set is walked too - through DoTick, not through the ring - so leaving it
				// out of this subtraction would report 23 more skipped objects than the list really has.
				(copied - perFrame - everyPerFrame).ToString("F1") + " objects/frame were skipped" +
				(_unkeyedCalls > 0
					? "; unkeyed " + _unkeyedCalls + " walks (" + Ms(_unkeyedTicks) +
						" ms, world object with no def)"
					: string.Empty) +
				(_ringOwnedFrames > 0
					? "; the walk opened its own frame " + _ringOwnedFrames + " times (" +
						_suppressedFrames + " holder frames suppressed)"
					: string.Empty));
		}

		/// <summary>Ranks defs by the cost the bucket path charged them.</summary>
		private static void AppendRingDefs(StringBuilder sb)
		{
			var defs = _defRows;
			if (defs == null)
				return;

			var total = 0L;
			var order = new List<int>(64);
			for (var i = 0; i < defs.Length; i++)
			{
				if (defs[i].RingCalls == 0)
					continue;
				total += defs[i].RingTicks;
				order.Add(i);
			}
			if (order.Count == 0)
				return;
			order.Sort((a, b) => defs[b].RingTicks.CompareTo(defs[a].RingTicks));

			sb.AppendLine("[YaOpt-WorldObjectsProbe] TOP WORLD OBJECT DEFS by ring walk (Tick + TickInterval, ranked):");
			sb.AppendLine("[YaOpt-WorldObjectsProbe]   " + "def".PadRight(38) +
				"      ms  share   walks  us/walk  max_us " + "tick_ms".PadLeft(8) + "  int_ms");
			for (var i = 0; i < order.Count && i < MaxRows; i++)
			{
				var index = order[i];
				var row = defs[index];
				var name = row.Name ?? (row.Def != null ? row.Def.defName : "index" + index);
				sb.AppendLine("[YaOpt-WorldObjectsProbe]   " + Pad(name, 38) + " " +
					Ms(row.RingTicks).PadLeft(7) + " " +
					(total > 0 ? (row.RingTicks * 100.0 / total).ToString("F1") : "0.0").PadLeft(5) + "% " +
					row.RingCalls.ToString().PadLeft(7) + " " + Us(row.RingTicks, row.RingCalls).PadLeft(8) + " " +
					(row.RingMax / PerUs).ToString("F1").PadLeft(7) + " " +
					Ms(row.RingTickTicks).PadLeft(8) + " " + Ms(row.RingIntervalTicks));
			}
			if (order.Count > MaxRows)
				sb.AppendLine("[YaOpt-WorldObjectsProbe]   ... " + (order.Count - MaxRows) + " more def(s)");
		}

		private static void AppendTopDefs(StringBuilder sb)
		{
			var defs = _defRows;
			if (defs == null)
				return;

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

			sb.AppendLine("[YaOpt-WorldObjectsProbe] TOP WORLD OBJECT DEFS by DoTick (inclusive, ranked):");
			sb.AppendLine("[YaOpt-WorldObjectsProbe]   " + "def".PadRight(38) +
				"      ms  share   calls  us/call   max_us   int_ms   int%");
			for (var i = 0; i < order.Count && i < MaxRows; i++)
			{
				var index = order[i];
				var row = defs[index];
				var name = row.Name ?? (row.Def != null ? row.Def.defName : "index" + index);
				sb.AppendLine("[YaOpt-WorldObjectsProbe]   " + Pad(name, 38) + " " +
					Ms(row.Ticks).PadLeft(7) + " " +
					(total > 0 ? (row.Ticks * 100.0 / total).ToString("F1") : "0.0").PadLeft(5) + "% " +
					row.Calls.ToString().PadLeft(7) + " " + Us(row.Ticks, row.Calls).PadLeft(8) + " " +
					(row.Max / PerUs).ToString("F1").PadLeft(8) + " " +
					Ms(row.IntervalTicks).PadLeft(8) + " " +
					(row.Calls > 0 ? (row.IntervalCalls * 100.0 / row.Calls).ToString("F1") : "0.0")
						.PadLeft(5) + "%");
			}
			if (order.Count > MaxRows)
				sb.AppendLine("[YaOpt-WorldObjectsProbe]   ... " + (order.Count - MaxRows) + " more def(s)");
		}

		private static string On(OptimizationOption option)
		{
			return option != null && option.Enabled ? "on" : "off";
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
			return calls > 0 ? (ticks / PerNs / calls).ToString("F2") : "0";
		}

		private static string NetNs(long ticks, long calls, double floorNs)
		{
			if (calls <= 0)
				return "0";
			var net = ticks / PerNs / calls - floorNs;
			// A negative remainder means one element cost less than the timer pair that measured it.
			// Print it as zero rather than as a negative time.
			return (net > 0 ? net : 0).ToString("F2");
		}

		private static string Pad(string value, int width)
		{
			if (value == null)
				value = "?";
			return value.Length >= width ? value : value.PadRight(width);
		}

		private static void Reset()
		{
			_frameTicks = 0;
			_unkeyedTicks = 0;
			_unkeyedCalls = 0;
			_worstFrame = 0;
			_worstFrameAt = 0;
			_worstFrameObjects = 0;
			_worstDoTick = 0;
			_worstDoTickDef = null;
			_worstDoTickAt = 0;
			_worstRingWalk = 0;
			_worstRingWalkDef = null;
			_worstRingWalkAt = 0;
			_worstRingWalkTick = 0;
			_worstRingWalkInterval = 0;
			_ringFrameTick = -1;
			_ringOwnedFrames = 0;
			_suppressedFrames = 0;
			_ringFrames = 0;
			_ringStartCalls = 0;
			_ringStartMisses = 0;

			ref var frame = ref Frame();
			frame.Frames = 0;
			frame.TotalTicks = 0;
			frame.CopyTicks = 0;
			frame.MainTicks = 0;
			frame.PreludeTicks = 0;
			frame.GapTicks = 0;
			frame.DoTickTicks = 0;
			frame.DoTickCalls = 0;
			frame.IntervalTicks = 0;
			frame.IntervalCalls = 0;
			frame.PlainTicks = 0;
			frame.PlainCalls = 0;
			frame.CopyItems = 0;
			frame.MaxFrame = 0;
			frame.MaxFrameAt = 0;
			frame.MaxCopy = 0;
			frame.MaxDoTick = 0;
			frame.MaxIntervalCall = 0;
			frame.MaxPlainCall = 0;
			frame.MaxObjects = 0;
			frame.RingTickTicks = 0;
			frame.RingIntervalTicks = 0;
			frame.RingWalkCalls = 0;
			frame.RingDoTickTicks = 0;
			frame.RingDoTickCalls = 0;
			frame.MaxRingWalk = 0;
			_ringTickElapsed = 0;
			if (frame.Histogram != null)
				Array.Clear(frame.Histogram, 0, frame.Histogram.Length);
			if (_ringHistogram != null)
				Array.Clear(_ringHistogram, 0, _ringHistogram.Length);

			// Def rows keep their Def key and name: a new window reuses them instead of resolving
			// the same defName again, the same rule the precept and tick-list probes follow.
			var defs = _defRows;
			if (defs != null)
			{
				for (var i = 0; i < defs.Length; i++)
				{
					defs[i].Ticks = 0;
					defs[i].Calls = 0;
					defs[i].IntervalTicks = 0;
					defs[i].IntervalCalls = 0;
					defs[i].Max = 0;
					// The ring columns are cleared here too: a window that never took the bucket path must
					// not print a table left over from the one that did.
					defs[i].RingTicks = 0;
					defs[i].RingCalls = 0;
					defs[i].RingTickTicks = 0;
					defs[i].RingIntervalTicks = 0;
					defs[i].RingMax = 0;
				}
			}
		}

		/// <summary>
		/// Rewrites the DoTick call and inserts the copy stamp. Every anchor is located and validated
		/// before anything is written; a mismatch returns the original sequence.
		/// </summary>
		internal static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
		{
			var list = new List<CodeInstruction>(instructions);
			var copyStamp = AccessTools.Method(typeof(WorldObjectsHolderTickProbe), nameof(MarkCopyEnd));
			var doTick = AccessTools.Method(typeof(WorldObject), nameof(WorldObject.DoTick));
			var trackDoTick = AccessTools.Method(typeof(WorldObjectsHolderTickProbe), nameof(TrackDoTick));
			// The holder's private list; read directly by EnterFrame through the publicizer, so
			// matching the field operand costs nothing at run time here.
			var worldObjectsField = AccessTools.Field(typeof(WorldObjectsHolder), "worldObjects");
			if (copyStamp == null || doTick == null || trackDoTick == null || worldObjectsField == null)
			{
				Warn("probe targets could not be resolved");
				return list;
			}

			var addRangeAt = -1;
			var doTickAt = -1;
			for (var i = 0; i < list.Count; i++)
			{
				var code = list[i];
				if (code.opcode != OpCodes.Call && code.opcode != OpCodes.Callvirt)
					continue;

				if (IsAddRangeOfWorldObjects(code))
				{
					if (addRangeAt >= 0)
					{
						Warn("found more than one AddRange call");
						return list;
					}
					addRangeAt = i;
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
				}
			}

			if (addRangeAt < 0 || doTickAt < 0)
			{
				Warn("anchors missing (addRange=" + addRangeAt + ", doTick=" + doTickAt + ")");
				return list;
			}
			if (addRangeAt >= doTickAt)
			{
				Warn("anchors out of the expected order");
				return list;
			}
			if (addRangeAt < 1)
			{
				Warn("the AddRange call has no preceding load to validate");
				return list;
			}

			// The stamp must follow the copy of the holder's list, not some other AddRange.
			var loadList = list[addRangeAt - 1];
			if (loadList.opcode != OpCodes.Ldfld || !Equals(loadList.operand, worldObjectsField))
			{
				Warn("the AddRange call does not read WorldObjectsHolder.worldObjects");
				return list;
			}
			if (addRangeAt + 1 >= list.Count)
			{
				Warn("the AddRange call is the last instruction");
				return list;
			}
			// Inserting a stamp at an exception block boundary would move the block marker.
			// Vanilla has none there; refuse the rewrite if that ever changes.
			if (list[addRangeAt + 1].blocks.Count != 0)
			{
				Warn("the AddRange call is followed by an exception block boundary");
				return list;
			}

			// Replacement first: it keeps the instruction in place, so indices stay valid and the
			// call site's labels and blocks are untouched.
			list[doTickAt].opcode = OpCodes.Call;
			list[doTickAt].operand = trackDoTick;

			// The stamp takes the following instruction's labels: a branch into that point must
			// still stamp.
			InsertStamp(list, addRangeAt + 1, copyStamp);

			_instrumented = true;
			return list;
		}

		/// <summary>
		/// True for <c>List&lt;WorldObject&gt;.AddRange(IEnumerable&lt;WorldObject&gt;)</c>. Matched structurally
		/// because an instantiated generic method's <see cref="MemberInfo"/> is not a stable identity across
		/// lookups; the declaring type and its generic argument pin the exact overload instead.
		/// </summary>
		private static bool IsAddRangeOfWorldObjects(CodeInstruction code)
		{
			if (!(code.operand is MethodInfo method) || method.Name != "AddRange")
				return false;
			var type = method.DeclaringType;
			if (type == null || !type.IsGenericType || type.GetGenericTypeDefinition() != typeof(List<>))
				return false;
			return type.GetGenericArguments()[0] == typeof(WorldObject) &&
				method.GetParameters().Length == 1;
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
			YaOptMod.Warning("[YaOpt-WorldObjectsProbe] transpiler: " + message +
				"; WorldObjectsHolderTick left untouched, frame totals only");
		}
	}
}
#endif
