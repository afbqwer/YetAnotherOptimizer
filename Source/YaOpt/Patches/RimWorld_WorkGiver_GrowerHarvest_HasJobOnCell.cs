using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Records that a harvest cell produced a job during this tick's scan so the settable is not
	/// throttled while it still has harvestable plants.
	/// </summary>
	/// <seealso cref="GrowerScanThrottle"/>
	[HarmonyPatch(typeof(WorkGiver_GrowerHarvest), nameof(WorkGiver_GrowerHarvest.HasJobOnCell))]
	internal static class RimWorld_WorkGiver_GrowerHarvest_HasJobOnCell
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptGrowerScanThrottle.Enabled == true;
		}

		static void Postfix(WorkGiver_GrowerHarvest __instance, Pawn pawn, IntVec3 c, bool __result)
		{
			if (__result)
				GrowerScanThrottle.NoteFound(__instance, pawn, c);
		}
	}
}
