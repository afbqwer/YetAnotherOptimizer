#if YAOPT_TICKLIST_PROBE
// Harmony entry points for TickListProbe. See that file for the accounting rules.
//
// The target is shared with Verse_TickList_Tick, the OptFastListerRemove transpiler. The two are
// independent: that one rewrites List.Remove inside the deregister loop, this one rewrites the
// two loop calls and inserts the phase stamps. With the option on, the deregister phase measures
// the patched remove, which is the A/B this probe exists for.

using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>Times one TickList.Tick frame and rewrites its loop calls.</summary>
	[HarmonyPatch(typeof(TickList), nameof(TickList.Tick))]
	internal static class Probe_TickListTick
	{
		static void Prefix(TickList __instance)
		{
			TickListProbe.EnterFrame(__instance);
		}

		static void Postfix()
		{
			TickListProbe.LeaveFrame();
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			return TickListProbe.Transpile(instructions);
		}
	}

	/// <summary>Opens and closes the 600-tick measurement window.</summary>
	/// <remarks>
	/// Runs on the same method as the AI and precept probe windows. The three patches keep
	/// independent state and do not change the tick, so they stack safely.
	/// </remarks>
	[HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
	internal static class Probe_TickListWindow
	{
		static void Prefix(out long __state)
		{
			__state = Stopwatch.GetTimestamp();
		}

		static void Postfix(long __state)
		{
			if (__state == 0)
				return;
			TickListProbe.Tick(Stopwatch.GetTimestamp() - __state);
		}
	}
}
#endif
