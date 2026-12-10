#if YAOPT_WORLDOBJECTS_PROBE
// Harmony entry points for WorldObjectsHolderTickProbe. See that file for the accounting rules.
//
// Nothing else in the mod patches WorldObjectsHolderTick or WorldObject.DoTick: the world-object
// optimisation (OptSkipEmptyWorldObjectTick) replaces the two comp-walk bodies inside WorldObject
// at load time, one level below the method this probe wraps, so the two cannot collide.

using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld.Planet;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>Times one WorldObjectsHolderTick frame and rewrites its DoTick call.</summary>
	[HarmonyPatch(typeof(WorldObjectsHolder), nameof(WorldObjectsHolder.WorldObjectsHolderTick))]
	internal static class Probe_WorldObjectsHolderTick
	{
		static void Prefix(WorldObjectsHolder __instance)
		{
			WorldObjectsHolderTickProbe.EnterFrame(__instance);
		}

		static void Postfix()
		{
			WorldObjectsHolderTickProbe.LeaveFrame();
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			return WorldObjectsHolderTickProbe.Transpile(instructions);
		}
	}

	/// <summary>Opens and closes the 600-tick measurement window.</summary>
	/// <remarks>
	/// Runs on the same method as the AI, precept, need and tick-list probe windows. They keep
	/// independent state and do not change the tick, so they stack safely.
	/// </remarks>
	[HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
	internal static class Probe_WorldObjectsHolderWindow
	{
		static void Prefix(out long __state)
		{
			__state = Stopwatch.GetTimestamp();
		}

		static void Postfix(long __state)
		{
			if (__state == 0)
				return;
			WorldObjectsHolderTickProbe.Tick(Stopwatch.GetTimestamp() - __state);
		}
	}
}
#endif
