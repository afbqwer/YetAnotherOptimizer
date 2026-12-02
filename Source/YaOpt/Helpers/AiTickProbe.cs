#if YAOPT_AI_PROBE
// Unified AI tick probe: think tree (JobGiver), work givers and job drivers in one ledger.
// Compiled only when the YAOPT_AI_PROBE symbol is set:
//
//   dotnet build Source/YaOpt.sln -c Release -p:YaOptAiProbe=true
//
// -p:YaOptWorkGiverProbe=true still works; it maps onto the same switch.
// A normal build leaves this file empty; keep the probes out of shipped builds.
//
// The probe is deliberately ledger-first. The primary question is "how much of a tick does the
// decision and execution of jobs cost, and how does that scale with pawns and candidates", not
// "which single giver is slow". Every bucket is a process-wide aggregate over a fixed game-time
// window; per-giver and per-job numbers are printed only after the totals so the scale effect
// stays visible.
//
// Why job driver cost is usually misattributed. JobDriver.DriverTick runs once per spawned pawn
// per tick and spends most of that time inside delegates: Toil.tickAction, Toil.preTickActions and
// the fail conditions. A sampling profiler charges delegate time to the caller, so an expensive
// toil action is reported as DriverTick self time even though the driver body itself only
// decrements a counter and compares references. The driver section therefore splits the tick into:
//
//   DriverSelf   framework (CurToil lookups, JobChanged checks, tick counters) plus the toil's
//                tickAction, preTickActions and mote. A uniform cost across job defs means it is
//                the framework; a few defs standing out in TOP JOBS mean their tickAction.
//   EndCheck     globalFailConditions and the current toil's endConditions, iterated every tick.
//                Mod-added fail conditions live here; one that scans the map shows up as driver
//                cost but has nothing to do with the driver.
//   ToilAdvance  cleanup, preInitActions and initAction of the next toil, including the cascade
//                through instant toils. High counts per pawn-tick mean toil churn.
//
// Timing uses a ThreadStatic child-tick accumulator so nested probe frames subtract their
// children. The accumulator is shared by all three sections, so a driver tick that ends its job
// and re-enters the think tree is not counted twice.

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
	internal enum AiProbeBucket
	{
		// Root of the think tree.
		ThinkDecision,
		// Work giver decision.
		JobGiverWork,
		GiverGate,
		NonScan,
		ThingCheck,
		ThingJob,
		CellCheck,
		CellJob,
		// Shared by the decision and the execution side.
		ClosestSearch,
		StartJob,
		// Job driver execution.
		DriverTick,
		DriverEndCheck,
		DriverToilAdvance,
		DriverTickInterval,
		Count
	}

	internal static class AiTickProbe
	{
		internal struct Frame
		{
			public long Start;
			public long SavedChild;
			public int JobDefIndex;
		}

		private sealed class Ledger
		{
			public long Calls;
			public long Self;
			public long Inclusive;
			public long Max;
		}

		private struct JobLedger
		{
			public long Calls;
			public long Inclusive;
		}

		public const int WindowTicks = 600;

		[ThreadStatic] private static Ledger[] _threadBuckets;
		[ThreadStatic] private static long[] _threadGivers;
		[ThreadStatic] private static JobLedger[] _threadJobs;
		[ThreadStatic] private static long _childTicks;

		private static int _windowTicks;
		private static long _frameTicks;
		private static readonly double _perMs = Stopwatch.Frequency / 1000.0;

		public static bool Enabled = true;

		private static Ledger[] Buckets()
		{
			var buckets = _threadBuckets;
			if (buckets == null)
			{
				buckets = new Ledger[(int)AiProbeBucket.Count];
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

		private static JobLedger[] Jobs()
		{
			var jobs = _threadJobs;
			var needed = DefDatabase<JobDef>.AllDefsListForReading.Count + 1;
			if (jobs == null || jobs.Length < needed)
			{
				jobs = new JobLedger[needed];
				_threadJobs = jobs;
			}
			return jobs;
		}

		internal static void Begin(out Frame frame)
		{
			frame.Start = Stopwatch.GetTimestamp();
			frame.SavedChild = _childTicks;
			frame.JobDefIndex = -1;
			_childTicks = 0;
		}

		internal static long End(AiProbeBucket bucket, Frame frame)
		{
			// A prefix that returns false skips every later prefix but not the postfix, so a frame
			// that was never opened arrives here with Start == 0. Recording it would add a
			// timestamp-sized sample and overwrite the parent accumulator.
			if (frame.Start == 0)
				return 0;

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

		internal static void RecordJob(int jobDefIndex, long inclusive)
		{
			if (jobDefIndex < 0)
				return;
			var jobs = Jobs();
			if (jobDefIndex >= jobs.Length)
				return;
			jobs[jobDefIndex].Calls++;
			jobs[jobDefIndex].Inclusive += inclusive;
		}

		internal static void Tick(long frameTicks)
		{
			if (!Enabled)
				return;
			_frameTicks += frameTicks;
			if (++_windowTicks < WindowTicks)
				return;
			_windowTicks = 0;
			Dump();
			Reset();
		}

		public static void Reset()
		{
			_frameTicks = 0;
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
			var jobs = _threadJobs;
			if (jobs != null)
				Array.Clear(jobs, 0, jobs.Length);
		}

		public static void Dump()
		{
			try
			{
				var buckets = _threadBuckets;
				if (buckets == null)
					return;
				var think = buckets[(int)AiProbeBucket.ThinkDecision];
				var driver = buckets[(int)AiProbeBucket.DriverTick];
				if (think.Calls == 0 && driver.Calls == 0)
					return;

				var sb = new StringBuilder();
				var mapCount = Find.Maps?.Count ?? 0;
				var pawnCount = 0;
				if (Find.Maps != null)
				{
					for (var i = 0; i < Find.Maps.Count; i++)
						pawnCount += Find.Maps[i].mapPawns?.AllPawnsCount ?? 0;
				}

				var frameMs = _frameTicks / _perMs;
				sb.AppendLine("[YaOpt-Probe] ===== window " + WindowTicks + " ticks | " + mapCount +
					" maps | " + pawnCount + " pawns =====");
				sb.AppendLine("[YaOpt-Probe] FRAME: " + Ms(_frameTicks) + " ms = " +
					(frameMs / WindowTicks).ToString("F3") + " ms/tick");

				sb.AppendLine("[YaOpt-Probe] BUDGET (share of the window):");
				AppendRoot(sb, "ThinkTree", think, frameMs);
				AppendRoot(sb, "JobDriver", driver, frameMs);

				sb.AppendLine("[YaOpt-Probe] WORK GIVER LEDGER (self time, sorted):");
				var order = new List<int>(buckets.Length);
				for (var i = 0; i < buckets.Length; i++)
				{
					if (i == (int)AiProbeBucket.ThinkDecision || i == (int)AiProbeBucket.DriverTick ||
						i == (int)AiProbeBucket.DriverEndCheck || i == (int)AiProbeBucket.DriverToilAdvance ||
						i == (int)AiProbeBucket.DriverTickInterval)
						continue;
					if (buckets[i].Calls > 0)
						order.Add(i);
				}
				order.Sort((a, b) => buckets[b].Self.CompareTo(buckets[a].Self));
				for (var i = 0; i < order.Count; i++)
				{
					var index = order[i];
					var ledger = buckets[index];
					var name = ((AiProbeBucket)index).ToString().PadRight(18);
					sb.AppendLine("[YaOpt-Probe]   " + name + " : " + Ms(ledger.Self) + " ms self, " +
						Ms(ledger.Inclusive) + " ms incl, " + ledger.Calls + " calls, " +
						Us(ledger.Self, ledger.Calls) + " us/call, max " + Us(ledger.Max, 1) + " us");
				}
				sb.AppendLine("[YaOpt-Probe]   ResidualThink      : " + Ms(think.Self) +
					" ms (think tree minus probed work givers)");

				var candidates = buckets[(int)AiProbeBucket.ThingCheck].Calls +
					buckets[(int)AiProbeBucket.CellCheck].Calls;
				var created = buckets[(int)AiProbeBucket.ThingJob].Calls +
					buckets[(int)AiProbeBucket.CellJob].Calls +
					buckets[(int)AiProbeBucket.NonScan].Calls;

				AppendDriverSection(sb, buckets, driver);
				AppendGivers(sb);
				AppendJobs(sb, driver);

				sb.AppendLine("[YaOpt-Probe] SCALE: think " +
					(think.Inclusive / _perMs / WindowTicks).ToString("F3") + " ms/tick, " +
					(think.Calls > 0 ? (candidates / (double)think.Calls).ToString("F1") : "0") +
					" candidates/think, " + created + " jobs created");
				sb.AppendLine("[YaOpt-Probe]        driver " +
					(driver.Inclusive / _perMs / WindowTicks).ToString("F3") + " ms/tick, " +
					Us(driver.Inclusive, driver.Calls) + " us/pawn-tick, " +
					(driver.Calls > 0
						? (buckets[(int)AiProbeBucket.DriverToilAdvance].Calls * 100.0 / driver.Calls).ToString("F1")
						: "0") + " toil advances per 100 pawn-ticks");

				if (_childTicks != 0)
					sb.AppendLine("[YaOpt-Probe] WARNING: unbalanced nested frames, accumulator=" + _childTicks);

				YaOptMod.Log(sb.ToString());
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("[YaOpt-Probe] dump failed: " + ex);
			}
		}

		private static void AppendRoot(StringBuilder sb, string name, Ledger root, double frameMs)
		{
			var ms = root.Inclusive / _perMs;
			var share = frameMs > 0 ? ms / frameMs * 100.0 : 0.0;
			sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(10) + " " + ms.ToString("F2").PadLeft(9) + " ms  " +
				share.ToString("F1").PadLeft(5) + "%  " + (ms / WindowTicks).ToString("F3").PadLeft(8) +
				" ms/tick  " + root.Calls + " calls  " + Us(root.Inclusive, root.Calls) + " us/call");
		}

		private static void AppendDriverSection(StringBuilder sb, Ledger[] buckets, Ledger driver)
		{
			var endCheck = buckets[(int)AiProbeBucket.DriverEndCheck];
			var advance = buckets[(int)AiProbeBucket.DriverToilAdvance];
			var interval = buckets[(int)AiProbeBucket.DriverTickInterval];

			sb.AppendLine("[YaOpt-Probe] JOB DRIVER (per pawn-tick):");
			sb.AppendLine("[YaOpt-Probe]   DriverTick        : " + Ms(driver.Inclusive) + " ms incl, " +
				driver.Calls + " calls, " + Us(driver.Inclusive, driver.Calls) + " us/call, max " +
				Us(driver.Max, 1) + " us");
			sb.AppendLine("[YaOpt-Probe]   DriverSelf        : " + Ms(driver.Self) +
				" ms (framework + toil tickAction + preTickActions + mote)");
			sb.AppendLine("[YaOpt-Probe]   EndCheck          : " + Ms(endCheck.Inclusive) + " ms incl, " +
				endCheck.Calls + " calls, " + Us(endCheck.Inclusive, endCheck.Calls) + " us/call");
			sb.AppendLine("[YaOpt-Probe]   ToilAdvance       : " + Ms(advance.Inclusive) + " ms incl, " +
				advance.Calls + " calls, " + Us(advance.Inclusive, advance.Calls) + " us/call");
			sb.AppendLine("[YaOpt-Probe]   DriverTickInterval: " + Ms(interval.Inclusive) + " ms incl, " +
				interval.Calls + " calls, " + Us(interval.Inclusive, interval.Calls) + " us/call");
		}

		private static void AppendGivers(StringBuilder sb)
		{
			var givers = _threadGivers;
			if (givers == null)
				return;
			var all = DefDatabase<WorkGiverDef>.AllDefsListForReading;
			var rows = new List<int>();
			for (var i = 0; i < givers.Length; i++)
			{
				if (givers[i] != 0)
					rows.Add(i);
			}
			rows.Sort((a, b) => givers[b].CompareTo(givers[a]));
			sb.AppendLine("[YaOpt-Probe] TOP GIVERS (inclusive, top 15):");
			for (var i = 0; i < rows.Count && i < 15; i++)
			{
				var name = rows[i] < all.Count ? all[rows[i]].defName : "index" + rows[i];
				sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(34) + " " +
					(givers[rows[i]] / _perMs).ToString("F2") + " ms");
			}
		}

		private static void AppendJobs(StringBuilder sb, Ledger driver)
		{
			var jobs = _threadJobs;
			if (jobs == null)
				return;
			var all = DefDatabase<JobDef>.AllDefsListForReading;
			var rows = new List<int>();
			for (var i = 0; i < jobs.Length; i++)
			{
				if (jobs[i].Calls != 0)
					rows.Add(i);
			}
			rows.Sort((a, b) => jobs[b].Inclusive.CompareTo(jobs[a].Inclusive));
			sb.AppendLine("[YaOpt-Probe] TOP JOBS (driver inclusive, top 15):");
			for (var i = 0; i < rows.Count && i < 15; i++)
			{
				var ledger = jobs[rows[i]];
				var name = rows[i] < all.Count ? all[rows[i]].defName : "index" + rows[i];
				var share = driver.Inclusive > 0 ? ledger.Inclusive * 100.0 / driver.Inclusive : 0.0;
				sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(34) + " " + Ms(ledger.Inclusive).PadLeft(8) +
					" ms  " + share.ToString("F1").PadLeft(5) + "%  " + ledger.Calls + " calls  " +
					Us(ledger.Inclusive, ledger.Calls) + " us/call");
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

	// Advances the aggregate window and accumulates total frame time, so every root bucket can be
	// reported as a share of the tick instead of a number without a denominator. DoSingleTick is
	// the game's single global tick entry point, so the window advances only while the simulation
	// actually runs.
	[HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
	internal static class Probe_TickWindow
	{
		static void Prefix(out long __state)
		{
			__state = Stopwatch.GetTimestamp();
		}

		static void Postfix(long __state)
		{
			AiTickProbe.Tick(__state > 0 ? Stopwatch.GetTimestamp() - __state : 0);
		}
	}

	// Root decision inclusive time. The residual against JobGiverWork is the cost of the rest of the
	// think tree (conditionals, need givers, priority sorting).
	[HarmonyPatch(typeof(Pawn_JobTracker), "DetermineNextJob")]
	internal static class Probe_DetermineNextJob
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			AiTickProbe.End(AiProbeBucket.ThinkDecision, __state);
		}
	}

	// ThinkNode_PrioritySorter is intentionally not probed here. The snapshot patch owns that method
	// and short-circuits it with a false prefix; stacking a second stateful patch on the same method
	// risks unbalanced frames. sorter cost stays visible in ResidualThink instead.

	[HarmonyPatch(typeof(JobGiver_Work), nameof(JobGiver_Work.TryIssueJobPackage))]
	internal static class Probe_JobGiverWork
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			AiTickProbe.End(AiProbeBucket.JobGiverWork, __state);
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

		static void Prefix(object __instance, MethodBase __originalMethod, out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(object __instance, MethodBase __originalMethod, AiTickProbe.Frame __state)
		{
			var name = __originalMethod?.Name;
			AiProbeBucket bucket;
			if (name == nameof(WorkGiver.ShouldSkip))
				bucket = AiProbeBucket.GiverGate;
			else if (name == nameof(WorkGiver.NonScanJob))
				bucket = AiProbeBucket.NonScan;
			else if (name == nameof(WorkGiver_Scanner.HasJobOnThing))
				bucket = AiProbeBucket.ThingCheck;
			else if (name == nameof(WorkGiver_Scanner.JobOnThing))
				bucket = AiProbeBucket.ThingJob;
			else if (name == nameof(WorkGiver_Scanner.HasJobOnCell))
				bucket = AiProbeBucket.CellCheck;
			else
				bucket = AiProbeBucket.CellJob;

			var inclusive = AiTickProbe.End(bucket, __state);
			if (__instance is WorkGiver giver &&
				(bucket == AiProbeBucket.ThingJob || bucket == AiProbeBucket.CellJob ||
				 bucket == AiProbeBucket.NonScan))
				AiTickProbe.RecordGiver(giver, inclusive);
		}
	}

	[HarmonyPatch(typeof(GenClosest), nameof(GenClosest.ClosestThingReachable))]
	internal static class Probe_ClosestThingReachable
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			AiTickProbe.End(AiProbeBucket.ClosestSearch, __state);
		}
	}

	[HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob))]
	internal static class Probe_StartJob
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			AiTickProbe.End(AiProbeBucket.StartJob, __state);
		}
	}

	// DriverTick is the per-pawn per-tick entry point: one call for every spawned pawn on every
	// tick, whether or not the pawn is doing anything useful. Bounded by pawn count, not by job
	// activity, so it is the first number to look at when the AI share of a tick surprises you.
	[HarmonyPatch(typeof(JobDriver), nameof(JobDriver.DriverTick))]
	internal static class Probe_DriverTick
	{
		static void Prefix(JobDriver __instance, out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
			var def = __instance.job?.def;
			__state.JobDefIndex = def != null ? def.index : -1;
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			var inclusive = AiTickProbe.End(AiProbeBucket.DriverTick, __state);
			AiTickProbe.RecordJob(__state.JobDefIndex, inclusive);
		}
	}

	// The delta-compressed driver tick. Kept as a sibling root rather than nested inside DriverTick
	// so a hot interval action cannot hide inside the per-tick numbers.
	[HarmonyPatch(typeof(JobDriver), nameof(JobDriver.DriverTickInterval))]
	internal static class Probe_DriverTickInterval
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			AiTickProbe.End(AiProbeBucket.DriverTickInterval, __state);
		}
	}

	// Iterates globalFailConditions and the current toil's endConditions on every tick. Mod-added
	// fail conditions live here, and a condition that scans the map shows up as driver cost even
	// though the driver body is innocent.
	[HarmonyPatch(typeof(JobDriver), "CheckCurrentToilEndOrFail")]
	internal static class Probe_ToilEndCheck
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			AiTickProbe.End(AiProbeBucket.DriverEndCheck, __state);
		}
	}

	// Toil transitions: cleanup, preInitActions, initAction and the recursion into an instantly
	// completing toil. Instant-toil cascades all land in this one frame, which is why the per-call
	// number matters more than the count.
	[HarmonyPatch(typeof(JobDriver), "TryActuallyStartNextToil")]
	internal static class Probe_ToilAdvance
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			AiTickProbe.End(AiProbeBucket.DriverToilAdvance, __state);
		}
	}
}
#endif
