using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Clears the growing throttle for the target settable when a prioritized (player-forced) job is
	/// issued, so the next automatic scan reacts immediately.
	/// </summary>
	/// <remarks>
	/// Forced work already bypasses the throttle because this path checks the target cell directly
	/// instead of enumerating <c>PotentialWorkCellsGlobal</c>; the reset is only about the follow-up
	/// automatic scans. The preceding <c>HasJobOnCell</c>/<c>JobOnCell</c> calls pass the default
	/// <c>forced:false</c>, so the result is the only reliable signal here.
	/// </remarks>
	/// <seealso cref="GrowerScanThrottle.Invalidate"/>
	[HarmonyPatch(typeof(JobGiver_Work), "GiverTryGiveJobPrioritized")]
	internal static class RimWorld_JobGiver_Work_GiverTryGiveJobPrioritized
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptGrowerScanThrottle.Enabled == true;
		}

		static void Postfix(Pawn pawn, WorkGiver giver, IntVec3 cell, Job __result)
		{
			if (__result == null || !GrowerScanThrottle.IsGrowerGiver(giver) || pawn?.Map == null)
				return;
			GrowerScanThrottle.Invalidate(cell.GetPlantToGrowSettable(pawn.Map));
		}
	}
}
