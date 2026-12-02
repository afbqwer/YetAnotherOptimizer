using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Clears the growing throttle for the target settable when the player takes a prioritized job from
	/// the right-click menu, so the next automatic scan reacts immediately.
	/// </summary>
	/// <seealso cref="GrowerScanThrottle.Invalidate"/>
	[HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.TryTakeOrderedJobPrioritizedWork))]
	internal static class Verse_Pawn_JobTracker_TryTakeOrderedJobPrioritizedWork
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptGrowerScanThrottle.Enabled == true;
		}

		static void Postfix(Pawn_JobTracker __instance, WorkGiver giver, IntVec3 cell, bool __result)
		{
			if (!__result || !GrowerScanThrottle.IsGrowerGiver(giver))
				return;
			var map = __instance.pawn?.Map;
			if (map == null)
				return;
			GrowerScanThrottle.Invalidate(cell.GetPlantToGrowSettable(map));
		}
	}
}
