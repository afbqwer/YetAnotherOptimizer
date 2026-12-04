#if YAOPT_PRECEPT_PROBE
// Harmony entry points for PreceptTickProbe. See that file for the accounting rules.
//
// The window patch is the only one that runs outside a measured call: it opens and closes the
// simulation tick so the probe knows when to dump. It deliberately does not patch Ideo.IdeoTick,
// whose body is replaced at load time by PrepatcherMethods.IdeoTick and whose foreign-prefix
// check is part of PreceptTickCache's conflict detection.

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
	/// Runs on the same method as the AI probe's window patch when both probes are enabled. The two
	/// patches keep independent state and do not change the tick, so stacking them is safe.
	/// </remarks>
	[HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
	internal static class Probe_PreceptTickWindow
	{
		static void Prefix(out long __state)
		{
			__state = Stopwatch.GetTimestamp();
			PreceptTickProbe.EnterTick();
		}

		static void Postfix(long __state)
		{
			if (__state == 0)
				return;
			var frameTicks = Stopwatch.GetTimestamp() - __state;
			PreceptTickProbe.ExitTick();
			PreceptTickProbe.Tick(frameTicks);
		}
	}

	/// <summary>Times every declared <c>Precept.Tick</c> override and charges it to its def.</summary>
	/// <remarks>
	/// Patching each declaration, instead of patching the empty base slot, covers both the vanilla
	/// loop and the PreceptTickCache fast path: both dispatch through the same virtual slot to the
	/// same override. It also covers modded precepts that declare their own Tick without being seen
	/// by PreceptTickCache.FindConflict, which only inspects the base method.
	/// </remarks>
	[HarmonyPatch]
	internal static class Probe_PreceptTickMethods
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			foreach (var type in typeof(Precept).AllSubclasses())
			{
				var method = AccessTools.DeclaredMethod(type, nameof(Precept.Tick));
				if (method != null && method.DeclaringType == type && !method.IsAbstract)
					yield return method;
			}
		}

		static void Prefix(out long __state)
		{
			PreceptTickProbe.Begin(out __state);
		}

		static void Postfix(long __state, Precept __instance)
		{
			PreceptTickProbe.End(__state, __instance);
		}
	}
}
#endif
