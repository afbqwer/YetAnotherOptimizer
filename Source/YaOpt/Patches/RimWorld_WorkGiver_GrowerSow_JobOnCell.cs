using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Records that the sow giver asked about a cell, and whether that cell produced a job, so a settable
	/// is only throttled after a scan that really covered it. The base <c>HasJobOnCell</c> calls this
	/// method, so one hook covers both the scan and the target re-check.
	/// </summary>
	/// <seealso cref="GrowerScanThrottle"/>
	[HarmonyPatch(typeof(WorkGiver_GrowerSow), nameof(WorkGiver_GrowerSow.JobOnCell))]
	internal static class RimWorld_WorkGiver_GrowerSow_JobOnCell
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptGrowerScanThrottle.Enabled == true;
		}

		static void Prefix(Pawn pawn, IntVec3 c)
		{
			GrowerScanThrottle.NoteCellAsked(pawn, c);
		}

		static void Postfix(WorkGiver_GrowerSow __instance, Pawn pawn, IntVec3 c, Job __result)
		{
			if (__result != null)
				GrowerScanThrottle.NoteFound(__instance, pawn, c);
		}
	}
}
