#if YAOPT_NEED_PROBE
// Harmony entry points for NeedTickProbe. See that file for the accounting rules.
//
// Four anchors, the first three one per level of the chain and the fourth nested inside the big
// need bodies:
//
//   TickManager.DoSingleTick        the 600-tick window and the frame denominator.
//   Pawn_NeedsTracker.NeedsTrackerTickInterval
//                                   the interval span and its delta. This is the only producer of
//                                   NeedInterval in vanilla, so bracketing it also brackets every
//                                   body the def table attributes.
//   every declared NeedInterval     the body itself, charged to its NeedDef.
//   sub-stages of Food/Rest/Mood    fixed stage rows (STAGES) for the callees that dominate those
//                                   three bodies. A prefix only arms when the outer need body is
//                                   the matching vanilla class; see NeedTickProbe.cs for rules.
//
// Why the overrides are patched instead of the abstract slot:
//
//   Need.NeedInterval is abstract, so there is no body to time. Patching each declaration
//   (DeclaringType == type) covers Need_Seeker once for all of its subclasses (RoomSize, Comfort,
//   Outdoors, Indoors share that body) and covers modded needs without a per-type table, the same
//   rule Probe_PreceptTickMethods follows. Need_Mood calls base Need_Seeker.NeedInterval with a
//   non-virtual call, so that inner frame is patched too; the probe's depth guard lets only the
//   outermost frame own the row, and the nested frame becomes the Mood "seeker" stage.
//
// Why IsFrozen getters are patched as declarations too:
//
//   Need.IsFrozen is virtual and Need_Food overrides it to call base. Patching every declared
//   getter with a depth guard times the effective check once; BeginNeed suppresses the getter
//   while it takes its own frozen/live pre-read so the probe's read never enters the stage row.
//
// Why nothing here is conditional on the options:
//
//   The need chain has no YaOpt fast path of its own today. The options printed in CONFIG belong to
//   code that this chain calls into (beauty scan, thought dedup, stat interval cache, sleep hediff
//   cache), and they stay installed, so A/B is done by toggling them in the settings and reading
//   two windows, not by rebuilding.

using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>Opens and closes the 600-tick measurement window.</summary>
	/// <remarks>
	/// Runs on the same method as the AI, precept and tick-list probe windows. They keep independent
	/// state and do not change the tick, so stacking them is safe.
	/// </remarks>
	[HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
	internal static class Probe_NeedWindow
	{
		static void Prefix(out long __state)
		{
			__state = Stopwatch.GetTimestamp();
			NeedTickProbe.EnterTick();
		}

		static void Postfix(long __state)
		{
			if (__state == 0)
				return;
			var frameTicks = Stopwatch.GetTimestamp() - __state;
			NeedTickProbe.ExitTick();
			NeedTickProbe.Tick(frameTicks);
		}
	}

	/// <summary>Brackets one interval tick: the hash gate, the need loop and its delta.</summary>
	/// <remarks>
	/// Both the vanilla call site (Pawn.TickInterval) and a mod that drives needs itself end up here,
	/// because this is the only entry point that exists. A call off the pawn's cadence shows up as a
	/// delta histogram entry the probe's gate identity cannot predict, not as a silent skew.
	/// </remarks>
	[HarmonyPatch(typeof(Pawn_NeedsTracker), nameof(Pawn_NeedsTracker.NeedsTrackerTickInterval))]
	internal static class Probe_NeedTrackerInterval
	{
		static void Prefix(Pawn_NeedsTracker __instance, int delta,
			out NeedTickProbe.IntervalState __state)
		{
			NeedTickProbe.EnterInterval(__instance, delta, out __state);
		}

		static void Postfix(NeedTickProbe.IntervalState __state)
		{
			NeedTickProbe.LeaveInterval(__state);
		}
	}

	/// <summary>Times every declared <c>Need.NeedInterval</c> override and charges it to its def.</summary>
	/// <remarks>
	/// IsFrozen is read in the prefix before the start stamp, so it is never inside the measured
	/// span. That read is what makes the frozen/live split of the def table possible; a need class
	/// added by a mod is covered automatically as long as it overrides the method.
	/// </remarks>
	[HarmonyPatch]
	internal static class Probe_NeedIntervalMethods
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			foreach (var type in typeof(Need).AllSubclasses())
			{
				var method = AccessTools.DeclaredMethod(type, nameof(Need.NeedInterval));
				if (method != null && method.DeclaringType == type && !method.IsAbstract)
					yield return method;
			}
		}

		static void Prefix(Need __instance, out NeedTickProbe.NeedCallState __state)
		{
			NeedTickProbe.BeginNeed(__instance, out __state);
		}

		static void Postfix(NeedTickProbe.NeedCallState __state, Need __instance)
		{
			NeedTickProbe.EndNeed(__state, __instance);
		}
	}

	// ---------------------------------------------------------------------------------------------
	// Sub-stage anchors. Each prefix arms only while NeedTickProbe's active owner kind matches, so
	// the same method called from UI, think tree or another need is not charged to a need body.
	// ---------------------------------------------------------------------------------------------

	/// <summary>Effective IsFrozen getter, one frame per check across the base and every override.</summary>
	[HarmonyPatch]
	internal static class Probe_NeedIsFrozen
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			var baseGetter = DeclaredGetter(typeof(Need), "IsFrozen");
			if (baseGetter != null)
				yield return baseGetter;
			foreach (var type in typeof(Need).AllSubclasses())
			{
				var getter = DeclaredGetter(type, "IsFrozen");
				if (getter != null && !getter.IsAbstract)
					yield return getter;
			}
		}

		static MethodBase DeclaredGetter(System.Type type, string name)
		{
			var property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public |
				BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
			return property != null ? property.GetGetMethod(true) : null;
		}

		static void Prefix(out NeedTickProbe.FrozenState __state)
		{
			NeedTickProbe.BeginFrozen(out __state);
		}

		static void Postfix(NeedTickProbe.FrozenState __state)
		{
			NeedTickProbe.EndFrozen(__state);
		}
	}

	// --- Food ------------------------------------------------------------------------------------

	/// <summary>FoodFallPerTickAssumingCategory: bed, hediff hunger factor, traits, lactation, genes.</summary>
	[HarmonyPatch(typeof(Need_Food), nameof(Need_Food.FoodFallPerTickAssumingCategory))]
	internal static class Probe_NeedFoodFall
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Food, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.FoodFall);
		}
	}

	/// <summary>MaxLevel getter: the MaxNutrition stat query behind CurCategory, clamp and Starving.</summary>
	[HarmonyPatch(typeof(Need_Food), nameof(Need_Food.MaxLevel), MethodType.Getter)]
	internal static class Probe_NeedFoodMaxLevel
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Food, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.FoodMaxLevel);
		}
	}

	/// <summary>Malnutrition severity adjustment, armed only inside a Need_Food body.</summary>
	[HarmonyPatch(typeof(HealthUtility), nameof(HealthUtility.AdjustSeverity))]
	internal static class Probe_NeedFoodMalnutrition
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Food, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.FoodMalnutrition);
		}
	}

	// --- Rest ------------------------------------------------------------------------------------

	/// <summary>RestRateMultiplier and RestFallRateFactor stat queries inside Need_Rest.</summary>
	[HarmonyPatch(typeof(StatExtension), nameof(StatExtension.GetStatValue))]
	internal static class Probe_NeedRestStat
	{
		static void Prefix(StatDef stat, out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStatStage(stat, out __state);
		}

		static void Postfix(StatDef stat, NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStatStage(__state, stat);
		}
	}

	/// <summary>RestFallPerTick getter: category switch and RestFallFactor hediff scan.</summary>
	[HarmonyPatch(typeof(Need_Rest), nameof(Need_Rest.RestFallPerTick), MethodType.Getter)]
	internal static class Probe_NeedRestFallRate
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Rest, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.RestFallRate);
		}
	}

	/// <summary>CanInvoluntarilySleep gate: job state, CanFallAsleep and life-stage checks.</summary>
	[HarmonyPatch(typeof(Need_Rest), "CanInvoluntarilySleep")]
	internal static class Probe_NeedRestCanSleep
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Rest, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.RestCanSleep);
		}
	}

	/// <summary>ShouldInvoluntarySleepFromMTB: ticksAtZero curve and the MTB roll.</summary>
	[HarmonyPatch(typeof(Need_Rest), "ShouldInvoluntarySleepFromMTB")]
	internal static class Probe_NeedRestMtb
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Rest, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.RestMtb);
		}
	}

	// --- Mood ------------------------------------------------------------------------------------

	/// <summary>Need_Mood.CurInstantLevel getter: per-tick cache check and clamp.</summary>
	[HarmonyPatch(typeof(Need_Mood), nameof(Need_Mood.CurInstantLevel), MethodType.Getter)]
	internal static class Probe_MoodCurInstantLevel
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.MoodInstantLevel);
		}
	}

	/// <summary>ThoughtHandler.TotalMoodOffset: the instant mood recomputation.</summary>
	[HarmonyPatch(typeof(ThoughtHandler), nameof(ThoughtHandler.TotalMoodOffset))]
	internal static class Probe_MoodTotalOffset
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.MoodTotalOffset);
		}
	}

	/// <summary>ThoughtHandler.GetAllMoodThoughts: memory scan plus situational append.</summary>
	[HarmonyPatch(typeof(ThoughtHandler), nameof(ThoughtHandler.GetAllMoodThoughts))]
	internal static class Probe_MoodCollect
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.MoodCollect);
		}
	}

	/// <summary>SituationalThoughtHandler.AppendMoodThoughts(List): situational append/dirty refresh.</summary>
	[HarmonyPatch]
	internal static class Probe_MoodAppendSituational
	{
		static MethodBase TargetMethod()
		{
			return AccessTools.DeclaredMethod(typeof(SituationalThoughtHandler),
				nameof(SituationalThoughtHandler.AppendMoodThoughts), new[] { typeof(List<Thought>) });
		}

		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.MoodAppendSituational);
		}
	}

	/// <summary>ThoughtHandler.GetDistinctMoodThoughtGroups: the O(n^2) grouping pass.</summary>
	[HarmonyPatch(typeof(ThoughtHandler), nameof(ThoughtHandler.GetDistinctMoodThoughtGroups))]
	internal static class Probe_MoodDistinctGroups
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.MoodDistinctGroups);
		}
	}

	/// <summary>ThoughtHandler.MoodOffsetOfGroup: per-group offset summation.</summary>
	[HarmonyPatch(typeof(ThoughtHandler), nameof(ThoughtHandler.MoodOffsetOfGroup))]
	internal static class Probe_MoodGroupOffset
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.MoodGroupOffset);
		}
	}

	/// <summary>PawnRecentMemory.RecentMemoryInterval: glow and outdoor room reads.</summary>
	[HarmonyPatch(typeof(PawnRecentMemory), nameof(PawnRecentMemory.RecentMemoryInterval))]
	internal static class Probe_MoodRecentMemory
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.MoodRecentMemory);
		}
	}

	/// <summary>ThoughtHandler.ThoughtInterval: situational plus memories.</summary>
	[HarmonyPatch(typeof(ThoughtHandler), nameof(ThoughtHandler.ThoughtInterval))]
	internal static class Probe_MoodThoughts
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.MoodThoughts);
		}
	}

	/// <summary>SituationalThoughtHandler.SituationalThoughtInterval: rebuild plus cache cleanup.</summary>
	[HarmonyPatch(typeof(SituationalThoughtHandler), nameof(SituationalThoughtHandler.SituationalThoughtInterval))]
	internal static class Probe_MoodSituational
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.MoodSituational);
		}
	}

	/// <summary>UpdateAllMoodThoughts: recalculating and creating every situational mood thought.</summary>
	[HarmonyPatch(typeof(SituationalThoughtHandler), "UpdateAllMoodThoughts")]
	internal static class Probe_MoodUpdateAll
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.BeginUpdateAll(out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EndUpdateAll(__state);
		}
	}

	/// <summary>Thought_Situational.RecalculateState: split cached recalc from creation recalc.</summary>
	[HarmonyPatch(typeof(Thought_Situational), nameof(Thought_Situational.RecalculateState))]
	internal static class Probe_MoodRecalcState
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.BeginUpdateRecalc(out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EndUpdateRecalc(__state);
		}
	}

	/// <summary>SituationalThoughtHandler.TryCreateThought: missing-def creation inside UpdateAll.</summary>
	[HarmonyPatch(typeof(SituationalThoughtHandler), "TryCreateThought")]
	internal static class Probe_MoodTryCreate
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.BeginTryCreate(out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EndTryCreate(__state);
		}
	}

	/// <summary>ThoughtUtility.CanGetThought: calls made inside TryCreateThought.</summary>
	[HarmonyPatch(typeof(ThoughtUtility), nameof(ThoughtUtility.CanGetThought))]
	internal static class Probe_MoodCreateCanGet
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.BeginCreateCanGet(out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EndCreateCanGet(__state);
		}
	}

	/// <summary>ThoughtWorker.CurrentState: worker evaluations made inside TryCreateThought.</summary>
	[HarmonyPatch(typeof(ThoughtWorker), nameof(ThoughtWorker.CurrentState))]
	internal static class Probe_MoodCreateState
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.BeginCreateState(out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EndCreateState(__state);
		}
	}

	/// <summary>RemoveExpiredThoughtsFromCache: expired social-thought cache cleanup.</summary>
	[HarmonyPatch(typeof(SituationalThoughtHandler), "RemoveExpiredThoughtsFromCache")]
	internal static class Probe_MoodRemoveExpiredThoughts
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.MoodRemoveExpiredThoughts);
		}
	}

	/// <summary>MemoryThoughtHandler.MemoryThoughtInterval: memory age loop plus expiry sweep.</summary>
	[HarmonyPatch(typeof(MemoryThoughtHandler), nameof(MemoryThoughtHandler.MemoryThoughtInterval))]
	internal static class Probe_MoodMemories
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.MoodMemories);
		}
	}

	/// <summary>Thought_Memory.ThoughtInterval: base memory age advance (subclass extras not split).</summary>
	[HarmonyPatch(typeof(Thought_Memory), nameof(Thought_Memory.ThoughtInterval))]
	internal static class Probe_MoodMemoryTick
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.MoodMemoryTick);
		}
	}

	/// <summary>MemoryThoughtHandler.RemoveExpiredMemories: discard sweep and follow-up memories.</summary>
	[HarmonyPatch(typeof(MemoryThoughtHandler), "RemoveExpiredMemories")]
	internal static class Probe_MoodRemoveExpiredMemories
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.MoodRemoveExpiredMemories);
		}
	}

	/// <summary>PawnObserver.ObserverInterval: the countdown and the occasional observe call.</summary>
	[HarmonyPatch(typeof(PawnObserver), nameof(PawnObserver.ObserverInterval))]
	internal static class Probe_MoodObserver
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.MoodObserver);
		}
	}

	/// <summary>PawnObserver.ObserveSurroundingThings: the radius-5 BFS and thought creation.</summary>
	[HarmonyPatch(typeof(PawnObserver), "ObserveSurroundingThings")]
	internal static class Probe_MoodObserveScan
	{
		static void Prefix(out NeedTickProbe.StageState __state)
		{
			NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out __state);
		}

		static void Postfix(NeedTickProbe.StageState __state)
		{
			NeedTickProbe.LeaveStage(__state, NeedTickProbe.NeedStage.MoodObserveScan);
		}
	}
}
#endif
