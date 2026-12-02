using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Throttles the sowing scan. The sow giver overrides <c>ExtraRequirements</c>, so it needs its own
	/// patch on top of the base one.
	/// </summary>
	/// <seealso cref="GrowerScanThrottle"/>
	/// <seealso cref="YaOptSettings.OptGrowerScanThrottle"/>
	[HarmonyPatch(typeof(WorkGiver_GrowerSow), "ExtraRequirements")]
	internal static class RimWorld_WorkGiver_GrowerSow_ExtraRequirements
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptGrowerScanThrottle.Enabled == true;
		}

		static bool Prefix(WorkGiver_GrowerSow __instance, IPlantToGrowSettable settable, ref bool __result)
		{
			return GrowerScanThrottle.TrySkipScan(__instance, settable, ref __result);
		}

		static void Postfix(WorkGiver_GrowerSow __instance, IPlantToGrowSettable settable, Pawn pawn,
			bool __result)
		{
			GrowerScanThrottle.NoteScanStarted(__instance, settable, pawn, __result);
		}
	}
}
