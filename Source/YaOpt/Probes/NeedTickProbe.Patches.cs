#if YAOPT_NEED_PROBE
// Harmony entry points for NeedTickProbe. See that file for the accounting rules.
//
// Three anchors, one per level of the chain, and nothing else:
//
//   TickManager.DoSingleTick        the 600-tick window and the frame denominator.
//   Pawn_NeedsTracker.NeedsTrackerTickInterval
//                                   the interval span and its delta. This is the only producer of
//                                   NeedInterval in vanilla, so bracketing it also brackets every
//                                   body the def table attributes.
//   every declared NeedInterval     the body itself, charged to its NeedDef.
//
// Why the overrides are patched instead of the abstract slot:
//
//   Need.NeedInterval is abstract, so there is no body to time. Patching each declaration
//   (DeclaringType == type) covers Need_Seeker once for all of its subclasses (RoomSize, Comfort,
//   Outdoors, Indoors share that body) and covers modded needs without a per-type table, the same
//   rule Probe_PreceptTickMethods follows. Need_Mood calls base Need_Seeker.NeedInterval with a
//   non-virtual call, so that inner frame is patched too; the probe's depth guard lets only the
//   outermost frame own the row.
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
}
#endif
