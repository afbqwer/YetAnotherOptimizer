using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Records that the harvest giver asked about a cell, and whether that cell produced a job, so a
	/// settable is only throttled after a scan that really covered it.
	/// </summary>
	/// <seealso cref="GrowerScanThrottle"/>
	[HarmonyPatch(typeof(WorkGiver_GrowerHarvest), nameof(WorkGiver_GrowerHarvest.HasJobOnCell))]
	internal static class RimWorld_WorkGiver_GrowerHarvest_HasJobOnCell
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptGrowerScanThrottle.Enabled == true;
		}

		static void Prefix(Pawn pawn, IntVec3 c)
		{
			GrowerScanThrottle.NoteCellAsked(pawn, c);
		}

		static void Postfix(WorkGiver_GrowerHarvest __instance, Pawn pawn, IntVec3 c, bool __result)
		{
			if (__result)
				GrowerScanThrottle.NoteFound(__instance, pawn, c);
		}
	}
}
