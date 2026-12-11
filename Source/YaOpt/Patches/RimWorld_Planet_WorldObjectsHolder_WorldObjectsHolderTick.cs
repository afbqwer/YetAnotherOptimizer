using HarmonyLib;
using RimWorld.Planet;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Hands the world-object loop to <see cref="WorldObjectTickScheduler"/>'s phase buckets.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla's method is five lines: copy the list, then call <c>DoTick</c> on every element, and let each
	/// element decide whether its interval phase is due. The decision is a constant per object, so the loop
	/// can walk one fifteenth of the list per tick instead of all of it and still reach exactly the objects
	/// vanilla would have reached. See <see cref="WorldObjectTickScheduler"/> for the schedule and the
	/// eligibility rules.
	/// </para>
	/// <para>
	/// A prefix rather than a transpiler because the whole body is the loop and there is nothing worth
	/// preserving inside it. Everything that the scheduler cannot serve returns true, which runs the vanilla
	/// method untouched, including its defensive copy: a drawn world map is exactly that case, since every
	/// object then runs its interval phase on every call by design.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptWorldObjectTickBuckets"/>
	[HarmonyPatch(typeof(WorldObjectsHolder), nameof(WorldObjectsHolder.WorldObjectsHolderTick))]
	internal static class RimWorld_Planet_WorldObjectsHolder_WorldObjectsHolderTick
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptWorldObjectTickBuckets.Enabled;
		}

		static bool Prefix(WorldObjectsHolder __instance)
		{
			// Active is settled once compatibility has been checked; WorldSelected means the holder has to run
			// every object every tick, which is the vanilla path with its own copy.
			if (!WorldObjectTickScheduler.Active || WorldRendererUtility.WorldSelected)
				return true;

			return !WorldObjectTickScheduler.Tick(__instance.AllWorldObjects);
		}
	}
}
