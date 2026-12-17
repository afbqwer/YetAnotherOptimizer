#if YAOPT_AI_PROBE
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace YaOpt.Helpers
{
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
			// A prefix that returns false skips this one too, so guard the close below on state.
			if (__state != 0)
				AiTickProbe.EnterTick();
		}

		static void Postfix(long __state)
		{
			if (__state == 0)
				return;
			AiTickProbe.ExitTick(__state);
		}
	}

	// Root decision inclusive time. The residual against JobGiverWork is the cost of the rest of the
	// think tree (conditionals, need givers, priority sorting).
	[HarmonyPatch(typeof(Pawn_JobTracker), "DetermineNextJob")]
	internal static class Probe_DetermineNextJob
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.ThinkDecision);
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
			var giver = __instance as WorkGiver;
			AiTickProbe.EnterGiver(ref __state, giver?.def != null ? giver.def.index : -1);
		}

		static void Postfix(object __instance, MethodBase __originalMethod, AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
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

			AiTickProbe.End(bucket, __state);
			// Entry frames count the thing/cell decision once; ShouldSkip and the job producers are
			// inner steps of the same decision and would inflate the count.
			var entry = bucket == AiProbeBucket.ThingCheck || bucket == AiProbeBucket.CellCheck ||
				bucket == AiProbeBucket.NonScan;
			// The actual non-null Job result is recorded by Probe_WorkGiverJobResults. A JobOnThing
			// call that returns null is a rejected candidate, not an offer.
			AiTickProbe.RecordGiver(__state.GiverIndex, AiTickProbe.LastSelf(), entry);
		}
	}

	// Keep the result parameter typed as Job: one unified postfix cannot declare Job __result for
	// the bool-returning HasJobOnThing methods. This second pass only counts results and does not
	// open another timing frame.
	[HarmonyPatch]
	internal static class Probe_WorkGiverJobResults
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			var names = new[]
			{
				nameof(WorkGiver.NonScanJob),
				nameof(WorkGiver_Scanner.JobOnThing),
				nameof(WorkGiver_Scanner.JobOnCell)
			};
			yield return AccessTools.Method(typeof(WorkGiver), names[0]);
			yield return AccessTools.Method(typeof(WorkGiver_Scanner), names[1]);
			yield return AccessTools.Method(typeof(WorkGiver_Scanner), names[2]);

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

		static void Postfix(object __instance, Job __result)
		{
			if (__result == null || __instance is not WorkGiver giver || giver.def == null)
				return;
			AiTickProbe.RecordGiverJobResult(giver.def.index);
		}
	}

	[HarmonyPatch(typeof(GenClosest), nameof(GenClosest.ClosestThingReachable))]
	internal static class Probe_ClosestThingReachable
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.EnterSearch();
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state, ThingRequest thingReq)
		{
			// A prefix installed ahead of ours that returns false skips our prefix but still runs
			// this postfix, which then receives the default frame. Decrementing the search depth
			// there would corrupt an enclosing search, so the guard has to come first.
			if (!AiTickProbe.IsOpen(__state))
				return;
			var inclusive = AiTickProbe.End(AiProbeBucket.ClosestSearch, __state);
			// SavedGiver is the giver that was innermost when the search started, so a search issued
			// from inside a validator is charged to that validator's giver, not to the caller.
			// SearchGiver adds the case this used to miss: a search issued from JobGiver_Work's own
			// loop, whose giver is only known from the validator the search itself runs.
			var giver = AiTickProbe.SearchGiver(__state.SavedGiver);
			AiTickProbe.ExitSearch();
			AiTickProbe.RecordGiverSearch(giver, inclusive);
			// A negative giver means the search came from a think node, a toil or a mod, not
			// from a work scan. Grouping by request group says which target it was hunting for.
			AiTickProbe.RecordSearchGroup(thingReq.group, AiTickProbe.LastSelf(), giver < 0);
			if (giver < 0)
				AiTickProbe.RecordSearchCaller();
		}
	}

	// GenClosest.ClosestThing_Global_Reachable, the other half of the search space. ClosestThingReachable
	// has a frame and this one did not, so a joy giver that gave up because "no reachable chair on this
	// map" and one that gave up because a validator rejected 400 candidates were both charged to the
	// giver, and the two need opposite fixes. It always walks the caller's IEnumerable, so it is the
	// expensive half whenever it appears.
	[HarmonyPatch(typeof(GenClosest), nameof(GenClosest.ClosestThing_Global_Reachable))]
	internal static class Probe_ClosestThingGlobalReachable
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
			// Captured here because End restores the node stack before the postfix runs. SavedNode is
			// the "node that was open when this frame opened" slot, which is exactly this, and this
			// frame is never passed to EndNode so its other meaning (base-call dedup) is unused here.
			__state.SavedNode = AiTickProbe.OpenNode;
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			// Same reason as the regional patch: a prefix ahead of ours can return false, and the
			// postfix still runs with the default frame. Closing a frame that never opened would
			// decrement the enclosing depth and hand a bogus child interval to the parent.
			if (!AiTickProbe.IsOpen(__state))
				return;
			var inclusive = AiTickProbe.End(AiProbeBucket.GlobalSearch, __state);
			AiTickProbe.RecordNodeSearch(__state.SavedNode, inclusive);
			// TOP GIVERS already has a search column for the regional primitive. A work giver that
			// scans with AllowUnreachable or a global ThingsOfDef list goes through this one instead
			// (JobGiver_Work.cs:121), and until now that cost was reported as the giver's own self.
			AiTickProbe.RecordGiverSearch(__state.SavedGiver, inclusive);
		}
	}

	// Inside ClosestThingReachable. The outer frame only says how much the search cost; these three
	// calls split it into the early-out check, the region BFS and the non-reachable global fallback.
	// They are ordinary nested frames, so ClosestSearch self drops by exactly what they report.
	[HarmonyPatch(typeof(GenClosest), "EarlyOutSearch")]
	internal static class Probe_ClosestEarlyOut
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.ClosestEarlyOut, __state);
		}
	}

	[HarmonyPatch(typeof(GenClosest), nameof(GenClosest.RegionwiseBFSWorker))]
	internal static class Probe_ClosestRegionBfs
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.ClosestRegionBfs, __state);
		}
	}

	[HarmonyPatch(typeof(GenClosest), nameof(GenClosest.ClosestThing_Global))]
	internal static class Probe_ClosestGlobalList
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.ClosestGlobalList, __state);
		}
	}

	// One joy attempt, identified by def. JobGiver_GetJoy has a think-node row (it is a ThinkNode and
	// the dynamic patch names it by runtime type), but that row is the whole retry loop: vanilla draws
	// a giver by weight, asks it, clears its weight and draws again, so a single 9 ms call is 1..n
	// attempts and nothing in the dump could say which. JoyGiver.TryGiveJob is abstract, so the call
	// site is the only place that is both single and def-aware:
	// TryGiveJobFromJoyGiverDefDirect(JoyGiverDef, Pawn) is where every attempt passes, and vanilla
	// overrides it twice (InBed -> TryGiveJobWhileInBed, InGatheringArea -> TryGiveJobInGatheringArea),
	// so all declared overrides are collected the same way NodeMethods collects think nodes.
	[HarmonyPatch]
	internal static class Probe_JoyAttempt
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			var methods = JoyDirectMethods();
			for (var i = 0; i < methods.Count; i++)
				yield return methods[i];
		}

		private static List<MethodBase> JoyDirectMethods()
		{
			var result = new List<MethodBase>(4);
			var args = new[] { typeof(JoyGiverDef), typeof(Pawn) };
			Type[] types;
			try
			{
				types = typeof(JobGiver_GetJoy).Assembly.GetTypes();
			}
			catch (ReflectionTypeLoadException e)
			{
				types = e.Types;
			}
			for (var i = 0; i < types.Length; i++)
			{
				var type = types[i];
				// The base itself matters: plain JobGiver_GetJoy declares the method, the two
				// subclasses above override it, and a mod subclass may declare a third.
				if (type == null || !typeof(JobGiver_GetJoy).IsAssignableFrom(type))
					continue;
				var method = AccessTools.DeclaredMethod(type, "TryGiveJobFromJoyGiverDefDirect", args);
				if (method != null)
					result.Add(method);
			}
			// An empty target list makes Harmony drop the class and the joy table would read as "joy
			// attempts are free" instead of "the probe is gone", which is the failure mode the
			// conventions forbid.
			AiTickProbe.PatchedJoyAttempts = result.Count;
			if (result.Count == 0)
				YaOptMod.Warning("[YaOpt-Probe] no TryGiveJobFromJoyGiverDefDirect override found; " +
					"joy attempts unmeasured");
			return result;
		}

		static void Prefix(JoyGiverDef def, out AiTickProbe.Frame __state)
		{
			AiTickProbe.BeginJoyAttempt(out __state, def);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			AiTickProbe.EndJoyAttempt(__state);
		}
	}

	// Called once per work giver per scan, before ShouldSkip and before any candidate is touched.
	// This is the "am I allowed to do this at all" charge, 70-odd times per scan, and it was the
	// largest unprobed part of JobGiverWork self time.
	[HarmonyPatch(typeof(JobGiver_Work), "PawnCanUseWorkGiver")]
	internal static class Probe_PawnCanUseWorkGiver
	{
		static void Prefix(WorkGiver giver, out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
			AiTickProbe.EnterGiver(ref __state, giver?.def != null ? giver.def.index : -1);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.GiverUsable, __state);
			AiTickProbe.RecordGiver(__state.GiverIndex, AiTickProbe.LastSelf(), false);
		}
	}

	// The constant think tree runs on the interval tick, so it is a separate root: folding it into
	// DetermineNextJob would make the decision side look cheaper than it is.
	[HarmonyPatch(typeof(Pawn_JobTracker), "DetermineNextConstantThinkTreeJob")]
	internal static class Probe_DetermineNextConstantThinkTreeJob
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.ThinkConstant);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			AiTickProbe.End(AiProbeBucket.ThinkConstant, __state);
		}
	}

	// "Is there something better to do" while the pawn is already busy. On a sleeping pawn this is
	// the only decision-side cost it pays.
	[HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.CheckForJobOverride))]
	internal static class Probe_CheckForJobOverride
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.ThinkOverride);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			AiTickProbe.End(AiProbeBucket.ThinkOverride, __state);
		}
	}

	// Candidate enumeration. Often a lazy iterator, in which case this measures construction only
	// and the filtering is charged to the giver's own frame -- see the header.
	[HarmonyPatch]
	internal static class Probe_CandidateEnum
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			var names = new[]
			{
				nameof(WorkGiver_Scanner.PotentialWorkThingsGlobal),
				nameof(WorkGiver_Scanner.PotentialWorkCellsGlobal)
			};
			for (var i = 0; i < names.Length; i++)
				yield return AccessTools.Method(typeof(WorkGiver_Scanner), names[i]);

			foreach (var type in typeof(WorkGiver_Scanner).AllSubclasses())
			{
				for (var i = 0; i < names.Length; i++)
				{
					var method = AccessTools.DeclaredMethod(type, names[i]);
					if (method != null && method.DeclaringType == type)
						yield return method;
				}
			}
		}

		// The caller is JobGiver_Work, so SavedGiver is JobGiver_Work for every enumeration and
		// every scanner row showed 0.00. The instance is the scanner whose list is being built, so
		// the frame has to open as that giver.
		static void Prefix(WorkGiver_Scanner __instance, out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
			AiTickProbe.EnterGiver(ref __state, __instance?.def != null ? __instance.def.index : -1);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			var inclusive = AiTickProbe.End(AiProbeBucket.CandidateEnum, __state);
			AiTickProbe.RecordGiverEnum(__state.GiverIndex, inclusive);
		}
	}

	[HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob))]
	internal static class Probe_StartJob
	{
		static void Prefix(Job newJob, out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.StartJob);
			__state.JobDefIndex = AiTickProbe.DefIndex(newJob);
			__state.ShortWait = AiTickProbe.IsShortWait(newJob);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			var inclusive = AiTickProbe.End(AiProbeBucket.StartJob, __state);
			AiTickProbe.RecordStart(__state.JobDefIndex, inclusive);
			if (__state.ShortWait)
				AiTickProbe.RecordShortWaitStart(inclusive);
		}

		// JobDriver.TryMakePreToilReservations is abstract in 1.7 (243 overrides), so patching the
		// base method is impossible: Harmony tries to build a body for an abstract slot and the CLR
		// rejects it with InvalidProgramException. Bracket the single StartJob call site instead.
		//
		// Begin is a void static call inserted before the callvirt: it leaves the receiver and the
		// bool argument untouched. End runs after the callvirt and pushes nothing, so the returned
		// bool stays on the stack for the branch that consumes it. Labels move with the frame so a
		// branch to either instruction still opens/closes it; exception blocks stay where they are.
		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var list = new List<CodeInstruction>(instructions);
			var target = AccessTools.Method(typeof(JobDriver),
				nameof(JobDriver.TryMakePreToilReservations), new[] { typeof(bool) });
			var begin = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.BeginReservations));
			var end = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.EndReservations));
			if (target == null || begin == null || end == null)
				return list;

			var at = -1;
			for (var i = 0; i < list.Count; i++)
			{
				if (list[i].opcode != OpCodes.Callvirt || !Equals(list[i].operand, target))
					continue;
				if (at >= 0)
				{
					// More than one call site means the shape changed; measuring one of them and
					// pretending it is the whole reservation cost would be a silently wrong row.
					AiTickProbe.WarnUnmatched("Pawn_JobTracker.StartJob (multiple reservation calls)");
					return list;
				}
				at = i;
			}
			if (at < 0)
			{
				AiTickProbe.WarnUnmatched("Pawn_JobTracker.StartJob (no TryMakePreToilReservations call)");
				return list;
			}

			var beginIns = new CodeInstruction(OpCodes.Call, begin);
			beginIns.labels.AddRange(list[at].labels);
			list[at].labels.Clear();

			var endIns = new CodeInstruction(OpCodes.Call, end);
			if (at + 1 < list.Count)
			{
				endIns.labels.AddRange(list[at + 1].labels);
				list[at + 1].labels.Clear();
			}

			list.Insert(at, beginIns);
			list.Insert(at + 2, endIns);
			return list;
		}
	}

	// StartJob is the one number that "pool the driver, it costs 15 us" was based on, and it is a
	// sum of four unrelated things: tearing down the previous job, constructing the driver by
	// reflection, enumerating MakeNewToils into closures, and reserving the targets. Pooling only
	// removes the middle two, and only when the def is a known vanilla driver. These two frames and
	// the reservation frame in Probe_StartJob split the total so the decision is made on the part
	// that is actually addressable.
	[HarmonyPatch(typeof(Job), nameof(Job.MakeDriver))]
	internal static class Probe_MakeDriver
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.MakeDriver, __state);
		}
	}

	[HarmonyPatch(typeof(JobDriver), "SetupToils")]
	internal static class Probe_SetupToils
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.SetupToils, __state);
		}
	}

	// Counting the entry point a guard would actually sit on. JobTrackerTick runs for every spawned
	// pawn, driver or not, so a guard there pays for pawns that have nothing to skip; the two
	// counters give the ratio the cost has to be multiplied by.
	[HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.JobTrackerTick))]
	internal static class Probe_JobTrackerTick
	{
		static void Prefix(Pawn_JobTracker __instance)
		{
			AiTickProbe.RecordJobTrackerTick(__instance.curDriver != null);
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
			// Classify before the frame opens. ClassifyToil and ClassifySkip both read CurToil,
			// which is a 211-byte getter that CoreCLR never inlines; running them after Begin
			// charged that work to the driver and inflated every per-tick number in the dump by
			// roughly the cost of the very thing the probe was measuring.
			var defIndex = AiTickProbe.DefIndex(__instance.job);
			var shape = AiTickProbe.ClassifyToil(__instance);
			var skip = AiTickProbe.ClassifySkip(__instance);
			var toilIndex = AiTickProbe.ToilIndexOf(__instance);
			// The v3 shadow reads the toil age and the deadline, both still untouched at prefix time.
			var tick = AiTickProbe.ClassifyTick(__instance);
			AiTickProbe.ResetTickEndCheck();

			AiTickProbe.Begin(out __state, AiProbeBucket.DriverTick);
			__state.JobDefIndex = defIndex;
			AiTickProbe.SetDriverJob(defIndex);
			__state.Shape = shape;
			__state.Skip = skip;
			__state.ToilIndex = toilIndex;
			__state.Tick = tick;
		}

		static void Postfix(JobDriver __instance, AiTickProbe.Frame __state)
		{
			// DriverTick carries a skipping prefix from other mods; when it fires our prefix never ran.
			if (!AiTickProbe.IsOpen(__state))
				return;
			var inclusive = AiTickProbe.End(AiProbeBucket.DriverTick, __state);
			var self = AiTickProbe.LastSelf();
			AiTickProbe.RecordDriverExclusive(self);
			AiTickProbe.RecordShape(__state.Shape, self);
			AiTickProbe.RecordDriverType(__instance, __state.Skip, self, __state.Tick.Skippable, inclusive);
			AiTickProbe.RecordMode(__state.Tick.Mode, __state.Tick, inclusive, AiTickProbe.TickEndCheck());
			AiTickProbe.RecordJob(__state.JobDefIndex, inclusive, self, __state.ToilIndex);
			AiTickProbe.RecordPawn(__instance.pawn, __state.JobDefIndex, inclusive);
		}
	}

	// The delta-compressed driver tick. Kept as a sibling root rather than nested inside DriverTick
	// so a hot interval action cannot hide inside the per-tick numbers.
	[HarmonyPatch(typeof(JobDriver), nameof(JobDriver.DriverTickInterval))]
	internal static class Probe_DriverTickInterval
	{
		static void Prefix(JobDriver __instance, int delta, out AiTickProbe.Frame __state)
		{
			// Same ordering rule as DriverTick: read the def before the frame opens.
			var defIndex = AiTickProbe.DefIndex(__instance.job);
			var toil = __instance.CurToil;
			var hasAction = toil != null && (toil.tickIntervalAction != null ||
				(toil.preTickIntervalActions != null && toil.preTickIntervalActions.Count > 0));
			// Opened before the frame so the frame itself is not counted as its own child.
			AiTickProbe.BeginInterval();
			AiTickProbe.Begin(out __state, AiProbeBucket.DriverTickInterval);
			__state.JobDefIndex = defIndex;
			__state.IntervalDelta = delta;
			__state.IntervalAction = hasAction;
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			var inclusive = AiTickProbe.End(AiProbeBucket.DriverTickInterval, __state);
			AiTickProbe.EndInterval(__state.JobDefIndex, inclusive);
			AiTickProbe.RecordIntervalDelta(__state.JobDefIndex, __state.IntervalDelta, __state.IntervalAction);
		}
	}

	// OperateScanner's tickAction is three lines and yet one pawn held a whole window at 26 us per
	// tick in some windows and 2 us in others, with DriverTick max still under 130 us: the cost is
	// spread over every tick, not one spike. `Used` is the only non-trivial call in that action, so
	// measuring it turns "OperateScanner is expensive" into "this part of it is".
	[HarmonyPatch(typeof(CompScanner), nameof(CompScanner.Used))]
	internal static class Probe_ScannerUsed
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.CompScannerUsed, __state);
		}
	}

	// Toils_LayDown.LayDown's tickAction is the whole body of a sleeping pawn's driver tick. Splitting
	// it into its three calls says whether the 3.0 us/tick that LayDown measured is the bed effects,
	// the sleep/wake judgement, or neither (in which case it is the toil's preTickActions or a mod).
	[HarmonyPatch(typeof(Toils_LayDown), "ApplyBedRelatedEffects")]
	internal static class Probe_BedRelatedEffects
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.BedRelatedEffects, __state);
		}
	}

	// ApplyBedRelatedEffects was a single 6 ms row. Its vanilla body is one comfort call, one rest
// stat read, one TickResting, an interval-gated meta icon and rare bed thoughts; bracketing the
// call sites separates them without patching the globally hot methods themselves.
[HarmonyPatch(typeof(Toils_LayDown), "ApplyBedRelatedEffects")]
	internal static class Probe_BedRelatedEffectsParts
	{
		[HarmonyPriority(Priority.Last)]
		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var list = new List<CodeInstruction>(instructions);
			var gainComfort = AccessTools.Method(typeof(PawnUtility),
				nameof(PawnUtility.GainComfortFromCellIfPossible),
				new[] { typeof(Pawn), typeof(int), typeof(bool) });
			var getStat = AccessTools.Method(typeof(StatExtension), nameof(StatExtension.GetStatValue),
				new[] { typeof(Thing), typeof(StatDef), typeof(bool), typeof(int) });
			// OptBedRestStatCache replaces this call with its own wrapper before the probe runs.
			// Accept both operands so the probe build measures the same call the player build runs.
			var cachedStat = AccessTools.Method(typeof(BedRestStatCache), nameof(BedRestStatCache.GetStatValue),
				new[] { typeof(Thing), typeof(StatDef), typeof(bool), typeof(int) });
			var tickResting = AccessTools.Method(typeof(Need_Rest), nameof(Need_Rest.TickResting),
				new[] { typeof(float) });
			var metaIcon = AccessTools.Method(typeof(FleckMaker), nameof(FleckMaker.ThrowMetaIcon),
				new[] { typeof(IntVec3), typeof(Map), typeof(FleckDef), typeof(float) });
			var bedThoughts = AccessTools.Method(typeof(Toils_LayDown), "ApplyBedThoughts",
				new[] { typeof(Pawn), typeof(Building_Bed) });
			var begin = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.BeginInline));
			var end = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.EndInline));
			if (gainComfort == null || getStat == null || cachedStat == null || tickResting == null ||
				metaIcon == null || bedThoughts == null || begin == null || end == null)
			{
				AiTickProbe.WarnUnmatched("Toils_LayDown.ApplyBedRelatedEffects (missing reflection member)");
				return list;
			}

			var comfortSites = CallSites(list, gainComfort);
			var statSites = CallSites(list, getStat);
			statSites.AddRange(CallSites(list, cachedStat));
			var restSites = CallSites(list, tickResting);
			var iconSites = CallSites(list, metaIcon);
			var thoughtSites = CallSites(list, bedThoughts);
			if (comfortSites.Count != 1 || statSites.Count != 1 || restSites.Count != 1 ||
				iconSites.Count != 2 || thoughtSites.Count != 1)
			{
				AiTickProbe.WarnUnmatched("Toils_LayDown.ApplyBedRelatedEffects (comfort=" +
					comfortSites.Count + ", stat=" + statSites.Count + ", rest=" + restSites.Count +
					", icon=" + iconSites.Count + ", thoughts=" + thoughtSites.Count + ")");
				return list;
			}

			var map = new Dictionary<int, AiProbeBucket>(6);
			map[comfortSites[0]] = AiProbeBucket.LayDownComfort;
			map[statSites[0]] = AiProbeBucket.LayDownRestStat;
			map[restSites[0]] = AiProbeBucket.LayDownRestTick;
			map[iconSites[0]] = AiProbeBucket.LayDownMetaIcon;
			map[iconSites[1]] = AiProbeBucket.LayDownMetaIcon;
			map[thoughtSites[0]] = AiProbeBucket.LayDownBedThoughts;

			var result = new List<CodeInstruction>(list.Count + 18);
			for (var i = 0; i < list.Count; i++)
			{
				var ins = list[i];
				AiProbeBucket bucket;
				if (!map.TryGetValue(i, out bucket))
				{
					result.Add(ins);
					continue;
				}
				// Stack before the call holds the call's arguments; a void static begin that only
				// consumes a pushed bucket int leaves them intact. End consumes nothing and leaves
				// any return value for the next instruction.
				var ldc = new CodeInstruction(OpCodes.Ldc_I4, (int)bucket);
				ldc.labels.AddRange(ins.labels);
				ldc.blocks.AddRange(ins.blocks);
				ins.labels.Clear();
				ins.blocks.Clear();
				result.Add(ldc);
				result.Add(new CodeInstruction(OpCodes.Call, begin));
				result.Add(ins);
				result.Add(new CodeInstruction(OpCodes.Call, end));
			}
			return result;
		}

		private static List<int> CallSites(List<CodeInstruction> list, MethodInfo target)
		{
			var sites = new List<int>();
			for (var i = 0; i < list.Count; i++)
			{
				var ins = list[i];
				if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt) &&
					Equals(ins.operand, target))
					sites.Add(i);
			}
			return sites;
		}
	}

[HarmonyPatch(typeof(RestUtility), nameof(RestUtility.ShouldWakeUp))]
	internal static class Probe_ShouldWakeUp
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.RestShouldWakeUp, __state);
		}
	}

	[HarmonyPatch(typeof(RestUtility), nameof(RestUtility.CanFallAsleep))]
	internal static class Probe_CanFallAsleep
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.RestCanFallAsleep, __state);
		}
	}

	// HarvestDesignated spends 16.3 us per interval action and its vanilla body is two lines:
	// skills.Learn (already probed) and WorkDonePerTick, which is one GetStatValue(PlantWorkSpeed).
	// The stat is not cacheable in vanilla, so every call walks traits, hediffs, precepts, genes and
	// apparel. Probing the helper instead of StatWorker.GetValue keeps this affordable: one call
	// per harvest tick (~1000 per window) versus a stat getter the whole game calls thousands of
	// times per tick.
	[HarmonyPatch(typeof(JobDriver_PlantWork), nameof(JobDriver_PlantWork.WorkDonePerTick))]
	internal static class Probe_PlantWorkDonePerTick
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.PlantWorkSpeed, __state);
		}
	}

	// "Is an enemy near me", 18-24 regions of breadth-first traversal, once per 100 ticks per
	// spawned pawn. It runs from Pawn_MindState, outside every root frame the ledger has, so an
	// optimisation that answers it in O(1) had no measured size. MindStateTickInterval is also the
	// caller that runs for every pawn regardless of state, which is why it is tagged separately.
	[HarmonyPatch(typeof(PawnUtility), nameof(PawnUtility.EnemiesAreNearby))]
	internal static class Probe_EnemiesAreNearby
	{
		static void Prefix()
		{
			AiTickProbe.BeginEnemyScan();
		}

		static void Postfix(Pawn pawn, bool __result)
		{
			AiTickProbe.EndEnemyScan(pawn, __result);
		}
	}

	// Tags the 100-tick refresh so Probe_EnemiesAreNearby can split its own bucket by caller. The
	// method also ticks mental state and inspiration, which is why this is a depth counter around
	// the whole body rather than a name check: the enemy call is the only EnemiesAreNearby inside
	// it, so anything recorded while the counter is open came from here.
	[HarmonyPatch(typeof(Pawn_MindState), nameof(Pawn_MindState.MindStateTickInterval))]
	internal static class Probe_MindStateTick
	{
		static void Prefix()
		{
			AiTickProbe.EnterMindStateTick();
		}

		static void Postfix()
		{
			AiTickProbe.ExitMindStateTick();
		}
	}

	// Every toil that declares an activeSkill pays for this once per tick, and four mods patch
	// SkillRecord.Learn inside it. If the scanner cost is not in Used, it is here.	[HarmonyPatch(typeof(Pawn_SkillTracker), nameof(Pawn_SkillTracker.Learn))]
	internal static class Probe_SkillLearn
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.SkillTrackerLearn, __state);
		}
	}

	// Iterates globalFailConditions and the current toil's endConditions on every tick. Mod-added
	// fail conditions live here, and a condition that scans the map shows up as driver cost even
	// though the driver body is innocent.
	[HarmonyPatch(typeof(JobDriver), "CheckCurrentToilEndOrFail")]
	internal static class Probe_ToilEndCheck
	{
		static void Prefix(JobDriver __instance, out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
			var def = __instance.job?.def;
			__state.JobDefIndex = def != null ? def.index : -1;
			AiTickProbe.ConditionDetailEnter(__state.JobDefIndex);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			// Unconditional: a condition that threw between Start and End must not leave a start
			// value behind for the next window to charge against.
			AiTickProbe.ConditionDetailLeave();
			if (!AiTickProbe.IsOpen(__state))
				return;
			var inclusive = AiTickProbe.End(AiProbeBucket.DriverEndCheck, __state);
			AiTickProbe.AddTickEndCheck(inclusive);
			AiTickProbe.RecordJobEndCheck(__state.JobDefIndex, inclusive);
		}

		// Brackets every fail-condition delegate, so the dump can split the end check into its
		// conditions and the framework around them. The shape is fixed by the compiler:
		//
		//   ldloc <i>                                  loop index
		//   callvirt List<Func<JobCondition>>::get_Item(int32)
		//   callvirt Func<JobCondition>::Invoke()
		//   stloc <condition>
		//
		// Only seven instructions are added per site. `dup` copies the loop index that get_Item is
		// about to consume, ConditionStart* consumes the copy, so the stack is unchanged for
		// get_Item. After Invoke the JobCondition is duplicated once for the result recorder and the
		// driver (`ldarg.0`) is pushed for the toil age; the recorder consumes both, leaving the
		// JobCondition for the following stloc. ConditionEnd is a void call. Both loop operands are
		// matched by MethodInfo, never by name.
		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var list = new List<CodeInstruction>(instructions);
			var getItem = AccessTools.Method(typeof(List<Func<JobCondition>>), "get_Item",
				new[] { typeof(int) });
			var invoke = AccessTools.Method(typeof(Func<JobCondition>), "Invoke");
			var globalStart = AccessTools.Method(typeof(AiTickProbe),
				nameof(AiTickProbe.ConditionStartGlobal));
			var toilStart = AccessTools.Method(typeof(AiTickProbe),
				nameof(AiTickProbe.ConditionStartToil));
			var end = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.ConditionEnd));
			var nameCall = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.ConditionName));
			var record = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.RecordConditionResult));
			if (getItem == null || invoke == null || globalStart == null || toilStart == null || end == null ||
				nameCall == null || record == null)
			{
				YaOptMod.Warning("[YaOpt-Probe] Condition detail: Func<JobCondition> members or probe " +
					"entry points were not found; leaving CheckCurrentToilEndOrFail unchanged.");
				return list;
			}

			// Locate every site before mutating anything: a partial match must leave the method as
			// it was, not half-instrumented.
			var sites = new List<int>(2);
			for (var i = 2; i < list.Count; i++)
			{
				if (list[i].opcode != OpCodes.Callvirt || !Equals(list[i].operand, invoke))
					continue;
				if (list[i - 1].opcode != OpCodes.Callvirt || !Equals(list[i - 1].operand, getItem))
					continue;
				if (!IsLdloc(list[i - 2].opcode))
					continue;
				sites.Add(i - 1);
			}

			if (sites.Count == 0)
			{
				YaOptMod.Warning("[YaOpt-Probe] Condition detail: no List<Func<JobCondition>>.get_Item " +
					"site precedes an Invoke in CheckCurrentToilEndOrFail; leaving it unchanged.");
				return list;
			}

			// Back to front, so inserting does not shift a site that is still pending. Vanilla checks
			// globalFailConditions first and the current toil's endConditions second, so site order
			// is the side.
			for (var s = sites.Count - 1; s >= 0; s--)
			{
				var at = sites[s];
				var invokeAt = at + 1;
				var isToil = s > 0;

				// After Invoke: the JobCondition is on the stack and stays there. The recorder gets
				// its own copy via dup, and ldarg.0 supplies the driver so the toil age can be read.
				// Stack: JC -> JC,JC -> JC,JC,driver -> JC (recorder consumes the last two).
				list.Insert(invokeAt + 1, new CodeInstruction(OpCodes.Call, end));
				list.InsertRange(invokeAt + 1, new[]
				{
					new CodeInstruction(OpCodes.Dup),
					new CodeInstruction(OpCodes.Ldarg_0),
					new CodeInstruction(OpCodes.Call, record)
				});

				// Between get_Item and Invoke: duplicate the delegate so it can be named without
				// consuming it. The stack goes Func -> Func,Func -> Func, so Invoke still sees one
				// and the verifier is happy. Labels on Invoke move to the dup, which is now the
				// first instruction of that position.
				var dupFunc = new CodeInstruction(OpCodes.Dup);
				dupFunc.labels.AddRange(list[invokeAt].labels);
				dupFunc.blocks.AddRange(list[invokeAt].blocks);
				list[invokeAt].labels.Clear();
				list[invokeAt].blocks.Clear();
				list.Insert(invokeAt, new CodeInstruction(OpCodes.Call, nameCall));
				list.Insert(invokeAt, dupFunc);

				// Before get_Item: duplicate the index, record the slot and the start timestamp.
				// `dup` inherits the labels and exception blocks, because it becomes the first
				// instruction of whatever previously started at get_Item.
				var startCall = new CodeInstruction(OpCodes.Call, isToil ? toilStart : globalStart);
				var dup = new CodeInstruction(OpCodes.Dup);
				dup.labels.AddRange(list[at].labels);
				dup.blocks.AddRange(list[at].blocks);
				list[at].labels.Clear();
				list[at].blocks.Clear();
				list.Insert(at, startCall);
				list.Insert(at, dup);
			}

			return list;
		}

		private static bool IsLdloc(OpCode op)
		{
			return op == OpCodes.Ldloc || op == OpCodes.Ldloc_S || op == OpCodes.Ldloc_0 ||
				op == OpCodes.Ldloc_1 || op == OpCodes.Ldloc_2 || op == OpCodes.Ldloc_3;
		}
	}

	// Toil transitions: cleanup, preInitActions, initAction and the recursion into an instantly
	// completing toil. Instant-toil cascades all land in this one frame, which is why the per-call
	// number matters more than the count.
	[HarmonyPatch(typeof(JobDriver), "TryActuallyStartNextToil")]
	internal static class Probe_ToilAdvance
	{
		// The def is read before the transition. A cascade that ends the job inside this frame is
		// still charged to the job that was running, which is the one whose initAction ran.
		static void Prefix(JobDriver __instance, out AiTickProbe.Frame __state)
		{
			// Read def and wait shape before the frame opens, same as DriverTick.
			var defIndex = AiTickProbe.DefIndex(__instance.job);
			var shortWait = AiTickProbe.IsShortWait(__instance.job);
			AiTickProbe.Begin(out __state);
			__state.JobDefIndex = defIndex;
			__state.ShortWait = shortWait;
			AiTickProbe.SetDriverJob(defIndex);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			var inclusive = AiTickProbe.End(AiProbeBucket.DriverToilAdvance, __state);
			AiTickProbe.RecordJobToilAdvance(__state.JobDefIndex, inclusive);
			if (__state.ShortWait)
				AiTickProbe.RecordShortWaitAdvance(inclusive);
		}

		// Split the advance into the three call sites that can actually be expensive: the previous
		// toil's Cleanup, the preInitActions delegates and the initAction delegate. All three are
		// bracketed with stack-preserving void calls inserted immediately around the existing call;
		// branches into the call enter the matching begin call because its labels move with it.
		[HarmonyPriority(Priority.Last)]
		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var list = new List<CodeInstruction>(instructions);
			var cleanup = AccessTools.Method(typeof(Toil), "Cleanup", new[] { typeof(int), typeof(JobDriver) });
			var invoke = AccessTools.Method(typeof(Action), "Invoke");
			var beginCleanup = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.BeginToilCleanup));
			var beginPreInit = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.BeginToilPreInit));
			var beginInit = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.BeginToilInit));
			var end = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.EndInline));
			if (cleanup == null || invoke == null || beginCleanup == null || beginPreInit == null ||
				beginInit == null || end == null)
			{
				AiTickProbe.WarnUnmatched("JobDriver.TryActuallyStartNextToil (missing reflection member)");
				return list;
			}

			var cleanupAt = -1;
			var cleanupCount = 0;
			var preInitAt = -1;
			var initAt = -1;
			var invokeCount = 0;
			for (var i = 0; i < list.Count; i++)
			{
				var ins = list[i];
				if (IsCall(ins, cleanup))
				{
					cleanupAt = i;
					cleanupCount++;
					continue;
				}
				if (!IsCall(ins, invoke))
					continue;
				invokeCount++;
				var kind = ClassifyToilInvoke(list, i);
				if (kind == 1)
					preInitAt = i;
				else if (kind == 2)
					initAt = i;
			}
			if (cleanupCount != 1 || invokeCount != 2 || preInitAt < 0 || initAt < 0)
			{
				AiTickProbe.WarnUnmatched("JobDriver.TryActuallyStartNextToil (cleanup=" + cleanupCount +
					", invokes=" + invokeCount + ", preInit=" + (preInitAt >= 0) +
					", init=" + (initAt >= 0) + ")");
				return list;
			}

			var result = new List<CodeInstruction>(list.Count + 12);
			for (var i = 0; i < list.Count; i++)
			{
				var ins = list[i];
				if (i == cleanupAt)
				{
					var begin = new CodeInstruction(OpCodes.Call, beginCleanup);
					begin.labels.AddRange(ins.labels);
					begin.blocks.AddRange(ins.blocks);
					ins.labels.Clear();
					ins.blocks.Clear();
					result.Add(begin);
					result.Add(ins);
					result.Add(new CodeInstruction(OpCodes.Call, end));
					continue;
				}
				if (i == preInitAt || i == initAt)
				{
					// Stack on entry: Action. Dup it so Begin consumes the copy and Invoke gets
					// the original, exactly like the preTickActions bracket in DriverTick.
					var dup = new CodeInstruction(OpCodes.Dup);
					dup.labels.AddRange(ins.labels);
					dup.blocks.AddRange(ins.blocks);
					ins.labels.Clear();
					ins.blocks.Clear();
					result.Add(dup);
					result.Add(new CodeInstruction(OpCodes.Call, i == preInitAt ? beginPreInit : beginInit));
					result.Add(ins);
					result.Add(new CodeInstruction(OpCodes.Call, end));
					continue;
				}
				result.Add(ins);
			}
			return result;
		}

		private static bool IsCall(CodeInstruction ins, MethodInfo target)
		{
			return (ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt) &&
				Equals(ins.operand, target);
		}

		// 1 = preInitActions, 2 = initAction, 0 = unknown. Walking back stops at a branch because
		// the field and the Invoke then belong to different basic blocks.
		private static int ClassifyToilInvoke(List<CodeInstruction> list, int index)
		{
			var floor = index - 24;
			if (floor < 0)
				floor = 0;
			for (var i = index - 1; i >= floor; i--)
			{
				var ins = list[i];
				if (ins.opcode == OpCodes.Ldfld && ins.operand is FieldInfo field &&
					field.DeclaringType == typeof(Toil))
				{
					if (field.Name == "preInitActions")
						return 1;
					if (field.Name == "initAction")
						return 2;
					return 0;
				}
				var flow = ins.opcode.FlowControl;
				if (flow == FlowControl.Branch || flow == FlowControl.Cond_Branch)
					return 0;
			}
			return 0;
		}
	}

	// The two helpers behind the largest ToilInit delegate rows. PlaceHauledThingInCell's init
	// lambda falls back to the store-cell search; Slaughter's init lambda calls DoExecutionByCut,
	// whose 47 ms max was hidden inside a 0.70 ms/window row. Nested so they come out of ToilInit.
	[HarmonyPatch(typeof(StoreUtility), nameof(StoreUtility.TryFindBestBetterStoreCellFor))]
	internal static class Probe_StoreCellSearch
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.StoreCellSearch, __state);
		}
	}

	[HarmonyPatch(typeof(StoreUtility), nameof(StoreUtility.TryFindBestBetterStoreCellForIn))]
	internal static class Probe_StoreCellSearchIn
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.StoreCellSearchIn, __state);
		}
	}

	[HarmonyPatch(typeof(StoreUtility), "TryFindBestBetterStoreCellForWorker")]
	internal static class Probe_StoreCellWorker
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.StoreCellWorker, __state);
		}
	}

	[HarmonyPatch(typeof(ExecutionUtility), nameof(ExecutionUtility.DoExecutionByCut))]
	internal static class Probe_ExecutionCut
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.ExecutionCut, __state);
		}
	}

	// The think tree above JobGiver_Work. Every concrete override of TryIssueJobPackage is patched
	// and named by its runtime type, because a mod giver inherits ThinkNode_JobGiver without
	// overriding it: the declaring method would print the base class and hide the mod.
	[HarmonyPatch]
	internal static class Probe_ThinkNodes
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			return AiTickProbe.NodeMethods("TryIssueJobPackage");
		}

		static void Prefix(ThinkNode __instance, out AiTickProbe.Frame __state)
		{
			AiTickProbe.BeginNode(out __state, __instance.GetType(), AiProbeBucket.ThinkNode);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.EndNode(AiProbeBucket.ThinkNode, __state);
		}
	}

	// Priority is a separate pass: ThinkNode_PrioritySorter calls GetPriority on every child before
	// any of them runs. A getter that scans the map costs nothing in TryIssueJobPackage and
	// everything here, which is why it needs its own rows.
	[HarmonyPatch]
	internal static class Probe_ThinkPriorities
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			return AiTickProbe.NodeMethods("GetPriority");
		}

		static void Prefix(ThinkNode __instance, out AiTickProbe.Frame __state)
		{
			AiTickProbe.BeginNode(out __state, __instance.GetType(), AiProbeBucket.ThinkPriority);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.EndNode(AiProbeBucket.ThinkPriority, __state);
		}
	}

	// Job teardown. StartJob was measured from the beginning; the chain that mirrors it was not.
	// EndCurrentJob reads the def before cleanup so a job that ends and immediately starts another
	// is still charged to the one being torn down.
	[HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob))]
	internal static class Probe_EndCurrentJob
	{
		static void Prefix(Pawn_JobTracker __instance, out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.JobEnd);
			__state.JobDefIndex = AiTickProbe.DefIndex(__instance.curJob);
			__state.ShortWait = AiTickProbe.IsShortWait(__instance.curJob);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			var inclusive = AiTickProbe.End(AiProbeBucket.JobEnd, __state);
			AiTickProbe.RecordJobEnd(__state.JobDefIndex, inclusive, AiTickProbe.LastSelf());
			if (__state.ShortWait)
				AiTickProbe.RecordShortWaitEnd(AiTickProbe.LastSelf());
		}
	}

	// Inside EndCurrentJob: lord notification, reservation release, driver cleanup, stance cancel,
	// carried-thing drop. Nested under JobEnd, so its self is the part EndCurrentJob does not do
	// itself and its inclusive is what the driver's own Cleanup costs.
	[HarmonyPatch(typeof(Pawn_JobTracker), "CleanupCurrentJob")]
	internal static class Probe_CleanupCurrentJob
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.JobCleanup);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.JobCleanup, __state);
		}
	}

	// JobDriver.Cleanup is virtual. Only the base body is patched, so a subclass that overrides it
	// without calling base is not measured here -- treat the number as a lower bound.
	[HarmonyPatch(typeof(JobDriver), nameof(JobDriver.Cleanup))]
	internal static class Probe_DriverCleanup
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.DriverCleanup);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.DriverCleanup, __state);
		}
	}

	// DriverTick's body is a straight line: preTickActions, tickAction, mote. Neither the first nor
	// the second has a frame, so both were folded into DriverSelf and a mod's AddPreTickAction was
	// indistinguishable from a vanilla tickAction. The two call sites differ only in the field that
	// supplied the delegate, so the transpiler classifies each callvirt Action::Invoke by walking
	// back to the nearest Toil field. A site that cannot be classified is left untouched, and a
	// method that matches nothing at all is returned unchanged.
	[HarmonyPatch(typeof(JobDriver), nameof(JobDriver.DriverTick))]
	internal static class Probe_DriverTickBody
	{
		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var list = new List<CodeInstruction>(instructions);
			var beginPre = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.BeginPreTick));
			var endPre = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.EndPreTick));
			var beginTick = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.BeginTickAction));
			var endTick = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.EndTickAction));
			var beginMote = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.BeginMote));
			var endMote = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.EndMote));
			if (beginPre == null || endPre == null || beginTick == null || endTick == null ||
				beginMote == null || endMote == null)
				return list;

			var result = new List<CodeInstruction>(list.Count + 8);
			var matched = 0;
			var matchedMote = 0;
			for (var i = 0; i < list.Count; i++)
			{
				var ins = list[i];
				if (ins.opcode == OpCodes.Callvirt && ins.operand is MethodInfo moteMethod &&
					moteMethod.DeclaringType == typeof(Mote) && moteMethod.Name == nameof(Mote.Maintain))
				{
					// job.mote.Maintain() runs at the end of DriverTick after tickAction. It is a
					// callvirt on the job, not a delegate, and used to be folded into DriverSelf.
					// Both inserted calls are void static and consume nothing, so the receiver and
					// stack stay as they are. Any label on the callvirt moves to the begin call so a
					// branch into this point still opens the frame.
					var begin = new CodeInstruction(OpCodes.Call, beginMote);
					begin.labels.AddRange(ins.labels);
					begin.blocks.AddRange(ins.blocks);
					ins.labels.Clear();
					ins.blocks.Clear();
					result.Add(begin);
					result.Add(ins);
					result.Add(new CodeInstruction(OpCodes.Call, endMote));
					matchedMote++;
					continue;
				}
				var kind = IsActionInvoke(ins) ? ClassifyInvoke(list, i) : 0;
				if (kind == 1)
				{
					// The delegate is already on the stack for Invoke. Dup it so the begin call can
					// name it without consuming the copy Invoke needs: stack Func -> Func,Func -> Func.
					result.Add(new CodeInstruction(OpCodes.Dup));
					result.Add(new CodeInstruction(OpCodes.Call, beginPre));
				}
				else if (kind == 2)
				{
					result.Add(new CodeInstruction(OpCodes.Dup));
					result.Add(new CodeInstruction(OpCodes.Call, beginTick));
				}
				if (kind != 0)
					matched++;
				result.Add(ins);
				if (kind == 1)
					result.Add(new CodeInstruction(OpCodes.Call, endPre));
				else if (kind == 2)
					result.Add(new CodeInstruction(OpCodes.Call, endTick));
			}
			// No anchor means the body is not the shape this probe understands. Keep vanilla and say
			// so, instead of inserting a begin without an end.
			if (matched == 0)
			{
				AiTickProbe.WarnUnmatched("JobDriver.DriverTick (Action.Invoke)");
				return list;
			}
			if (matchedMote == 0)
				AiTickProbe.WarnUnmatched("JobDriver.DriverTick (Mote.Maintain)");
			return result;
		}

		private static bool IsActionInvoke(CodeInstruction ins)
		{
			return ins.opcode == OpCodes.Callvirt && ins.operand is MethodInfo method &&
				method.DeclaringType == typeof(Action) && method.Name == "Invoke";
		}

		// 1 = preTickActions, 2 = tickAction, 0 = unknown. Walking back stops at a branch because
		// the field and the call then belong to different basic blocks.
		private static int ClassifyInvoke(List<CodeInstruction> list, int index)
		{
			var floor = index - 24;
			if (floor < 0)
				floor = 0;
			for (var i = index - 1; i >= floor; i--)
			{
				var ins = list[i];
				if (ins.opcode == OpCodes.Ldfld && ins.operand is FieldInfo field &&
					field.DeclaringType == typeof(Toil))
				{
					if (field.Name == "preTickActions")
						return 1;
					if (field.Name == "tickAction")
						return 2;
					return 0;
				}
				var flow = ins.opcode.FlowControl;
				if (flow == FlowControl.Branch || flow == FlowControl.Cond_Branch)
					return 0;
			}
			return 0;
		}
	}

	// The wait interval action. BestAttackTarget was the only part this probe could see, and it
	// turned out to be 1.1% of all searches: the 3.9 us per call must be the nine-cell fire scan
	// and the faction query, not the target search.
	[HarmonyPatch(typeof(JobDriver_Wait), "CheckForAutoAttack")]
	internal static class Probe_WaitAutoAttack
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.WaitAutoAttack);
		}

		static void Postfix(JobDriver_Wait __instance, AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.WaitAutoAttack, __state);
			// A hostile-presence shortcut can only answer this scan for player-faction pawns, so
			// the split decides how much of the bucket a shortcut could ever reach. Without it the
			// size depends on how many wild animals happen to be wandering that window.
			var pawn = __instance?.pawn;
			AiTickProbe.RecordWaitAutoAttack(pawn != null && pawn.Faction == Faction.OfPlayer,
				AiTickProbe.LastSelf());
		}
	}

	// The faction target query CheckForAutoAttack runs every time. Nested under WaitAutoAttack, so
	// it splits that bucket instead of adding to it.
	[HarmonyPatch(typeof(AttackTargetsCache), nameof(AttackTargetsCache.TargetsHostileToFaction))]
	internal static class Probe_HostileTargetQuery
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.HostileTargetQuery);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.HostileTargetQuery, __state);
		}
	}

	// Vanilla's catch-all for a driver that threw. Every DriverTick, condition, toil advance and
	// setup path funnels through here, so a per-def count is the baseline the adaptive K=1 demotion
	// is measured against. The concrete driver is passed by the vanilla callers that have one; the
	// pawn's current job is the fallback.
	[HarmonyPatch(typeof(JobUtility), nameof(JobUtility.TryStartErrorRecoverJob))]
	internal static class Probe_ErrorRecover
	{
		static void Prefix(Pawn pawn, JobDriver concreteDriver)
		{
			AiTickProbe.RecordErrorRecover(concreteDriver, pawn);
		}
	}
}
#endif
