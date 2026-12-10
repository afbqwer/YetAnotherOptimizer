#if YAOPT_PRECEPT_PROBE
// Diagnostic probe: "which PreceptDef costs the most per tick?"
// Compiled only when the YAOPT_PRECEPT_PROBE symbol is set:
//
//   dotnet build Source/YaOpt.sln -c Release -p:YaOptPreceptProbe=true
//
// A normal build leaves this file empty; keep the probe out of shipped assemblies. The probe is a
// companion to PreceptTickCache, which skips precepts whose runtime type does not override Tick.
//
// What is measured:
//
//   Ideo.IdeoTick walks precepts[i].Tick() every tick. In vanilla 1.7 the base Precept.Tick is an
//   empty method and only Precept_Role and Precept_Ritual override it. The probe times each call
//   to an overriding Tick and attributes the elapsed ticks to that precept's PreceptDef. The
//   window dump then ranks defs by total time, so the expensive def is named instead of hiding in
//   an "ideo tick" average.
//
// Why the base method is not patched:
//
//   An empty base Tick produces no useful timing row, and patching it would (a) be seen as a
//   foreign patch by PreceptTickCache.FindConflict and close the fast path, and (b) record
//   thousands of zero-cost calls when the fast path is off. Probe_PreceptTickMethods therefore
//   patches only declared overrides. Call counts and timings are identical in both modes: the
//   fast path and the vanilla loop both dispatch to the same overrides.
//
// Accounting rules:
//
//   - Elapsed time is Stopwatch ticks, converted to ms only in the dump. Two timestamp reads per
//     call are the whole hot-path cost; there is no dictionary lookup, closure or allocation.
//   - Rows are indexed by PreceptDef.index, the same stable database index the other probes use.
//     The array is grown on demand and never shrinks; row keys and names survive Reset so a new
//     window does not re-resolve them.
//   - The window is TickManager.DoSingleTick, so time is only accumulated while the simulation
//     runs. A per-tick scratch records the worst tick and the single slowest call within it.
//
// Known limits, so the output is not over-read:
//
//   - This is inclusive time of the override. If a precept's Tick calls into shared helpers, that
//     cost belongs to the precept that called it, not to a global bucket.
//   - The frame denominator is the whole DoSingleTick call, including map and pawn ticks, so the
//     frame percentage is a share of the simulation, not of IdeoTick itself.
//   - The fastest defs sit below the noise floor of two timestamp reads. Read the volume leaders,
//     not the last rows.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using RimWorld;
using Verse;
using YaOpt.Prepatch;

namespace YaOpt.Helpers
{
	internal static class PreceptTickProbe
	{
		/// <summary>Ticks per dump window, matching the AI tick probe.</summary>
		public const int WindowTicks = 600;

		private const int MaxRows = 20;

		private static readonly double PerMs = Stopwatch.Frequency / 1000.0;

		private struct DefRow
		{
			internal PreceptDef Def;
			internal string Name;
			internal long Ticks;
			internal long Calls;
			internal long Max;
		}

		private static DefRow[] _rows;
		private static int _windowTicks;
		private static long _frameTicks;
		private static long _preceptTicks;
		private static long _preceptCalls;
		private static long _tickPreceptTicks;
		private static long _tickMaxCall;
		private static PreceptDef _tickMaxDef;
		private static long _worstTick;
		private static int _worstTickAt;
		private static long _worstCall;
		private static PreceptDef _worstCallDef;

		/// <summary>Starts one call's timing frame. Called by every patched override.</summary>
		internal static void Begin(out long startedAt)
		{
			startedAt = Stopwatch.GetTimestamp();
		}

		/// <summary>Charges one finished call to its PreceptDef and the current tick.</summary>
		internal static void End(long startedAt, Precept precept)
		{
			var elapsed = Stopwatch.GetTimestamp() - startedAt;
			if (elapsed < 0)
				elapsed = 0;

			_preceptTicks += elapsed;
			_preceptCalls++;
			_tickPreceptTicks += elapsed;

			var def = precept?.def;
			if (def == null)
				return;

			var index = def.index;
			if (index < 0)
				return;

			var rows = _rows;
			if (rows == null || index >= rows.Length)
			{
				var size = Math.Max(index + 1, DefDatabase<PreceptDef>.AllDefsListForReading.Count + 1);
				Array.Resize(ref rows, Math.Max(size, 64));
				_rows = rows;
			}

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

			if (elapsed > _tickMaxCall)
			{
				_tickMaxCall = elapsed;
				_tickMaxDef = def;
			}
		}

		/// <summary>Clears the per-tick scratch at the start of a simulation tick.</summary>
		internal static void EnterTick()
		{
			_tickPreceptTicks = 0;
			_tickMaxCall = 0;
			_tickMaxDef = null;
		}

		/// <summary>Folds the finished tick's scratch into the window's worst-case rows.</summary>
		internal static void ExitTick()
		{
			if (_tickPreceptTicks > _worstTick)
			{
				_worstTick = _tickPreceptTicks;
				_worstTickAt = _windowTicks + 1;
			}
			if (_tickMaxCall > _worstCall)
			{
				_worstCall = _tickMaxCall;
				_worstCallDef = _tickMaxDef;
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
				var rows = _rows;
				if (rows == null || _preceptCalls == 0)
					return;

				var sb = new StringBuilder();
				sb.AppendLine("[YaOpt-PreceptProbe] ===== window " + WindowTicks + " ticks =====");
				var settings = YaOptGlobal.Settings;
				var ideoPeers = PreceptTickCache.DescribeIdeoTickPeers();
				sb.AppendLine("[YaOpt-PreceptProbe] CONFIG: OptIdeoCheck=" +
					(settings?.OptIdeoCheck?.Enabled == true ? "on" : "off") +
					"; ideoUsable=" + PrepatcherState.IdeoTickUsable +
					"; ideoConflict=" + PrepatcherState.IdeoTickConflict +
					"; ideoPeers=" + (ideoPeers.Length != 0 ? ideoPeers : "none") +
					"; localGate=" + (PrepatcherState.IdeoLocalHolderActive ? "on" : "off") +
					"; localIdeos=" + IdeoLocalHolderGate.LocalIdeoCount +
					"; ritualSkip=" + (PrepatcherState.PreceptRitualSkipActive ? "on" : "off") +
					" (basePreceptPatch=" + PrepatcherState.BasePreceptTickPatched +
					", ritualPatch=" + PrepatcherState.PreceptRitualTickPatched +
					", baseTriggerPatch=" + PrepatcherState.BaseTriggerTickPatched +
					", dateTriggerPatch=" + PrepatcherState.DateTriggerTickPatched + ")" +
					"; only declared Tick overrides are timed in either mode");

				var frameMs = _frameTicks / PerMs;
				var preceptMs = _preceptTicks / PerMs;
				sb.AppendLine("[YaOpt-PreceptProbe] PRECEPT TICK: " + preceptMs.ToString("F2") + " ms, " +
					_preceptCalls + " calls, " + Us(_preceptTicks, _preceptCalls) + " us/call, " +
					(preceptMs / WindowTicks).ToString("F4") + " ms/tick, " +
					(frameMs > 0 ? (preceptMs * 100.0 / frameMs).ToString("F2") : "0.00") + "% of frame");

				var order = new List<int>();
				for (var i = 0; i < rows.Length; i++)
				{
					if (rows[i].Calls != 0)
						order.Add(i);
				}
				order.Sort((a, b) => rows[b].Ticks.CompareTo(rows[a].Ticks));
				sb.AppendLine("[YaOpt-PreceptProbe] BY PRECEPT DEF (ranked by total tick time):");
				sb.AppendLine("[YaOpt-PreceptProbe]   " + "def".PadRight(40) +
					"     ms  share   calls  us/call      max");
				for (var i = 0; i < order.Count && i < MaxRows; i++)
				{
					var index = order[i];
					var row = rows[index];
					var name = row.Name ?? (row.Def != null ? row.Def.defName : "index" + index);
					sb.AppendLine("[YaOpt-PreceptProbe]   " + name.PadRight(40) + " " +
						Ms(row.Ticks).PadLeft(7) + " " +
						(_preceptTicks > 0
							? (row.Ticks * 100.0 / _preceptTicks).ToString("F1") : "0.0").PadLeft(5) + "% " +
						row.Calls.ToString().PadLeft(7) + " " +
						Us(row.Ticks, row.Calls).PadLeft(8) + " " + Us(row.Max, 1).PadLeft(8));
				}
				if (order.Count > MaxRows)
					sb.AppendLine("[YaOpt-PreceptProbe]   ... " + (order.Count - MaxRows) + " more def(s)");

				if (_worstTick > 0)
					sb.AppendLine("[YaOpt-PreceptProbe] WORST TICK: tick " + _worstTickAt + ", " +
						Ms(_worstTick) + " ms of precept ticks");
				if (_worstCall > 0)
					sb.AppendLine("[YaOpt-PreceptProbe] WORST CALL: " +
						(_worstCallDef?.defName ?? "?") + ", " + Us(_worstCall, 1) + " us");

				YaOptMod.Log(sb.ToString());
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("[YaOpt-PreceptProbe] dump failed: " + ex);
			}
		}

		private static void Reset()
		{
			_windowTicks = 0;
			_frameTicks = 0;
			_preceptTicks = 0;
			_preceptCalls = 0;
			_tickPreceptTicks = 0;
			_tickMaxCall = 0;
			_tickMaxDef = null;
			_worstTick = 0;
			_worstTickAt = 0;
			_worstCall = 0;
			_worstCallDef = null;

			var rows = _rows;
			if (rows == null)
				return;
			// A row is a struct: Array.Clear would wipe the Def key and name as well. Only the
			// counters restart, so the next window reuses the keys instead of re-resolving them.
			for (var i = 0; i < rows.Length; i++)
			{
				rows[i].Ticks = 0;
				rows[i].Calls = 0;
				rows[i].Max = 0;
			}
		}

		private static string Ms(long ticks)
		{
			return (ticks / PerMs).ToString("F2");
		}

		private static string Us(long ticks, long calls)
		{
			return calls > 0 ? (ticks / PerMs * 1000.0 / calls).ToString("F1") : "0";
		}
	}
}
#endif
