#if YAOPT_WORKGIVER_PROBE
// Aggregate work-giver decision probe. Compiled only when the YAOPT_WORKGIVER_PROBE symbol is set:
//
//   dotnet build Source/YaOpt.sln -c Release -p:YaOptWorkGiverProbe=true
//
// or set <YaOptWorkGiverProbe>true</YaOptWorkGiverProbe> in the gitignored Source/UserSettings.props.
// A normal build leaves this file empty; keep the probes out of shipped builds.
//
// The probe is deliberately ledger-first. The primary question is "how much of a tick does the
// work decision cost, and how does that scale with pawns and candidates", not "which single giver
// is slow". Every bucket is a process-wide aggregate over a fixed game-time window; per-giver
// numbers are printed only after the totals so the scale effect stays visible.
//
// Timing uses a ThreadStatic child-tick accumulator so nested probe frames subtract their children.
// An unprobed call (TryFindBestBetterStorageFor, CanReserve, ...) lands in the self time of the
// nearest probed ancestor, which is the giver that caused it.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace YaOpt.Helpers
{
	internal enum WorkGiverProbeBucket
	{
		ThinkDecision,
		JobGiverWork,
		GiverGate,
		NonScan,
		ThingCheck,
		ThingJob,
		CellCheck,
		CellJob,
		ClosestSearch,
		StartJob,
		Count
	}

	internal static class WorkGiverProbe
	{
		internal struct Frame
		{
			public long Start;
			public long SavedChild;
		}

		private sealed class Ledger
		{
			public long Calls;
			public long Self;
			public long Inclusive;
			public long Max;
		}

		public const int WindowTicks = 600;

		[ThreadStatic] private static Ledger[] _threadBuckets;
		[ThreadStatic] private static long[] _threadGivers;
		[ThreadStatic] private static long _childTicks;

		private static int _windowTicks;
		private static double _perMs = Stopwatch.Frequency / 1000.0;

		public static bool Enabled = true;

		private static Ledger[] Buckets()
		{
			var buckets = _threadBuckets;
			if (buckets == null)
			{
				buckets = new Ledger[(int)WorkGiverProbeBucket.Count];
				for (var i = 0; i < buckets.Length; i++)
					buckets[i] = new Ledger();
				_threadBuckets = buckets;
			}
			return buckets;
		}

		private static long[] Givers()
		{
			var givers = _threadGivers;
			if (givers == null)
			{
				givers = new long[DefDatabase<WorkGiverDef>.AllDefsListForReading.Count + 1];
				_threadGivers = givers;
			}
			return givers;
		}

		internal static void Begin(out Frame frame)
		{
			frame.Start = Stopwatch.GetTimestamp();
			frame.SavedChild = _childTicks;
			_childTicks = 0;
		}

		internal static long End(WorkGiverProbeBucket bucket, Frame frame)
		{
			var inclusive = Stopwatch.GetTimestamp() - frame.Start;
			var self = inclusive - _childTicks;
			if (self < 0)
				self = 0;
			_childTicks = frame.SavedChild + inclusive;

			var ledger = Buckets()[(int)bucket];
			ledger.Calls++;
			ledger.Self += self;
			ledger.Inclusive += inclusive;
			if (self > ledger.Max)
				ledger.Max = self;
			return inclusive;
		}

		internal static void RecordGiver(WorkGiver giver, long inclusive)
		{
			if (giver?.def == null)
				return;
			var index = giver.def.index;
			var givers = Givers();
			if (index < givers.Length)
				givers[index] += inclusive;
		}

		internal static void Tick()
		{
			if (!Enabled || ++_windowTicks < WindowTicks)
				return;
			_windowTicks = 0;
			Dump();
			Reset();
		}

		public static void Reset()
		{
			var buckets = _threadBuckets;
			if (buckets == null)
				return;
			for (var i = 0; i < buckets.Length; i++)
			{
				buckets[i].Calls = 0;
				buckets[i].Self = 0;
				buckets[i].Inclusive = 0;
				buckets[i].Max = 0;
			}
			var givers = _threadGivers;
			if (givers != null)
				Array.Clear(givers, 0, givers.Length);
		}

		public static void Dump()
		{
			try
			{
				var buckets = _threadBuckets;
				if (buckets == null)
					return;
				var think = buckets[(int)WorkGiverProbeBucket.ThinkDecision];
				if (think.Calls == 0)
					return;

				var sb = new StringBuilder();
				var mapCount = Find.Maps?.Count ?? 0;
				var pawnCount = 0;
				if (Find.Maps != null)
				{
					for (var i = 0; i < Find.Maps.Count; i++)
						pawnCount += Find.Maps[i].mapPawns?.AllPawnsCount ?? 0;
				}

				sb.AppendLine("[YaOpt-Probe] ===== window " + WindowTicks + " ticks | " + mapCount +
					" maps | " + pawnCount + " pawns =====");
				sb.AppendLine("[YaOpt-Probe] LEDGER (self time, sorted):");

				var order = new List<int>();
				for (var i = 0; i < buckets.Length; i++)
				{
					if (i != (int)WorkGiverProbeBucket.ThinkDecision && buckets[i].Calls > 0)
						order.Add(i);
				}
				order.Sort((a, b) => buckets[b].Self.CompareTo(buckets[a].Self));

				sb.AppendLine("[YaOpt-Probe]   ThinkDecision (root) : " + Ms(think.Inclusive) +
					" ms inclusive, " + think.Calls + " calls, " + Us(think.Inclusive, think.Calls) + " us/call");
				for (var i = 0; i < order.Count; i++)
				{
					var index = order[i];
					var ledger = buckets[index];
					var name = ((WorkGiverProbeBucket)index).ToString().PadRight(18);
					sb.AppendLine("[YaOpt-Probe]   " + name + " : " + Ms(ledger.Self) + " ms self, " +
						Ms(ledger.Inclusive) + " ms incl, " + ledger.Calls + " calls, " +
						Us(ledger.Self, ledger.Calls) + " us/call, max " + Us(ledger.Max, 1) + " us");
				}

				sb.AppendLine("[YaOpt-Probe]   ResidualThink       : " + Ms(think.Self) +
					" ms (think tree minus JobGiverWork)");

				var candidates = buckets[(int)WorkGiverProbeBucket.ThingCheck].Calls +
					buckets[(int)WorkGiverProbeBucket.CellCheck].Calls;
				var created = buckets[(int)WorkGiverProbeBucket.ThingJob].Calls +
					buckets[(int)WorkGiverProbeBucket.CellJob].Calls +
					buckets[(int)WorkGiverProbeBucket.NonScan].Calls;
				var thinkMsTotal = think.Inclusive / _perMs;
				sb.AppendLine("[YaOpt-Probe] SCALE: " + (thinkMsTotal / WindowTicks).ToString("F3") +
					" ms/tick, " + (thinkMsTotal / WindowTicks * 60).ToString("F1") +
					" ms/game-second, " + (pawnCount > 0 ? (thinkMsTotal / WindowTicks * 60 / pawnCount).ToString("F3") : "?") +
					" ms/pawn/game-second, " + (candidates / (double)think.Calls).ToString("F1") +
					" candidates/think, " + created + " jobs created");

				var givers = _threadGivers;
				if (givers != null)
				{
					var all = DefDatabase<WorkGiverDef>.AllDefsListForReading;
					var rows = new List<KeyValuePair<string, long>>();
					for (var i = 0; i < givers.Length; i++)
					{
						if (givers[i] == 0)
							continue;
						var name = i < all.Count ? all[i].defName : "index" + i;
						rows.Add(new KeyValuePair<string, long>(name, givers[i]));
					}
					rows.Sort((a, b) => b.Value.CompareTo(a.Value));
					sb.AppendLine("[YaOpt-Probe] TOP GIVERS (inclusive, top 15):");
					for (var i = 0; i < rows.Count && i < 15; i++)
						sb.AppendLine("[YaOpt-Probe]   " + rows[i].Key.PadRight(34) + " " +
							(rows[i].Value / _perMs).ToString("F2") + " ms");
				}

				if (_childTicks != 0)
					sb.AppendLine("[YaOpt-Probe] WARNING: unbalanced nested frames, accumulator=" + _childTicks);

				YaOptMod.Log(sb.ToString());
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("[YaOpt-Probe] dump failed: " + ex);
			}
		}

		private static string Ms(long ticks)
		{
			return (ticks / _perMs).ToString("F2");
		}

		private static string Us(long ticks, long calls)
		{
			return calls > 0 ? (ticks / _perMs * 1000.0 / calls).ToString("F1") : "0";
		}
	}

	// Advances the aggregate window. DoSingleTick is the game's single global tick entry point, so
	// the window advances only while the simulation actually runs.
	[HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
	internal static class Probe_TickWindow
	{
		static void Postfix()
		{
			WorkGiverProbe.Tick();
		}
	}

	// Root decision inclusive time. The residual against JobGiverWork is the cost of the rest of the
	// think tree (conditionals, need givers, priority sorting).
	[HarmonyPatch(typeof(Pawn_JobTracker), "DetermineNextJob")]
	internal static class Probe_DetermineNextJob
	{
		static void Prefix(out WorkGiverProbe.Frame __state)
		{
			WorkGiverProbe.Begin(out __state);
		}

		static void Postfix(WorkGiverProbe.Frame __state)
		{
			WorkGiverProbe.End(WorkGiverProbeBucket.ThinkDecision, __state);
		}
	}

	// ThinkNode_PrioritySorter is intentionally not probed here. The snapshot patch owns that method
	// and short-circuits it with a false prefix; stacking a second stateful patch on the same method
	// risks unbalanced frames. sorter cost stays visible in ResidualThink instead.

	[HarmonyPatch(typeof(JobGiver_Work), nameof(JobGiver_Work.TryIssueJobPackage))]
	internal static class Probe_JobGiverWork
	{
		static void Prefix(out WorkGiverProbe.Frame __state)
		{
			WorkGiverProbe.Begin(out __state);
		}

		static void Postfix(WorkGiverProbe.Frame __state)
		{
			WorkGiverProbe.End(WorkGiverProbeBucket.JobGiverWork, __state);
		}
	}

	// Patching the base slot and every declared override: most expensive givers (Repair, CleanFilth,
	// DoBill subclasses) override these methods, so a base-only patch would miss them entirely.
	[HarmonyPatch]
	internal static class Probe_WorkGiverMethods
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			var names = new[]
			{
				nameof(WorkGiver.ShouldSkip),
				nameof(WorkGiver.NonScanJob),
				nameof(WorkGiver_Scanner.HasJobOnThing),
				nameof(WorkGiver_Scanner.JobOnThing),
				nameof(WorkGiver_Scanner.HasJobOnCell),
				nameof(WorkGiver_Scanner.JobOnCell)
			};
			yield return AccessTools.Method(typeof(WorkGiver), names[0]);
			yield return AccessTools.Method(typeof(WorkGiver), names[1]);
			for (var i = 2; i < names.Length; i++)
				yield return AccessTools.Method(typeof(WorkGiver_Scanner), names[i]);

			foreach (var type in typeof(WorkGiver).AllSubclasses())
			{
				for (var i = 0; i < names.Length; i++)
				{
					var method = AccessTools.DeclaredMethod(type, names[i]);
					if (method != null && method.DeclaringType == type)
						yield return method;
				}
			}
		}

		static void Prefix(object __instance, MethodBase __originalMethod, out WorkGiverProbe.Frame __state)
		{
			WorkGiverProbe.Begin(out __state);
		}

		static void Postfix(object __instance, MethodBase __originalMethod, WorkGiverProbe.Frame __state)
		{
			var name = __originalMethod?.Name;
			WorkGiverProbeBucket bucket;
			if (name == nameof(WorkGiver.ShouldSkip))
				bucket = WorkGiverProbeBucket.GiverGate;
			else if (name == nameof(WorkGiver.NonScanJob))
				bucket = WorkGiverProbeBucket.NonScan;
			else if (name == nameof(WorkGiver_Scanner.HasJobOnThing))
				bucket = WorkGiverProbeBucket.ThingCheck;
			else if (name == nameof(WorkGiver_Scanner.JobOnThing))
				bucket = WorkGiverProbeBucket.ThingJob;
			else if (name == nameof(WorkGiver_Scanner.HasJobOnCell))
				bucket = WorkGiverProbeBucket.CellCheck;
			else
				bucket = WorkGiverProbeBucket.CellJob;

			var inclusive = WorkGiverProbe.End(bucket, __state);
			if (__instance is WorkGiver giver &&
				(bucket == WorkGiverProbeBucket.ThingJob || bucket == WorkGiverProbeBucket.CellJob ||
				 bucket == WorkGiverProbeBucket.NonScan))
				WorkGiverProbe.RecordGiver(giver, inclusive);
		}
	}

	[HarmonyPatch(typeof(GenClosest), nameof(GenClosest.ClosestThingReachable))]
	internal static class Probe_ClosestThingReachable
	{
		static void Prefix(out WorkGiverProbe.Frame __state)
		{
			WorkGiverProbe.Begin(out __state);
		}

		static void Postfix(WorkGiverProbe.Frame __state)
		{
			WorkGiverProbe.End(WorkGiverProbeBucket.ClosestSearch, __state);
		}
	}

	[HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob))]
	internal static class Probe_StartJob
	{
		static void Prefix(out WorkGiverProbe.Frame __state)
		{
			WorkGiverProbe.Begin(out __state);
		}

		static void Postfix(WorkGiverProbe.Frame __state)
		{
			WorkGiverProbe.End(WorkGiverProbeBucket.StartJob, __state);
		}
	}
}
#endif
