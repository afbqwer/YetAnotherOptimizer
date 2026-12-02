using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Throttles the growing scan for every giver that uses the base <c>ExtraRequirements</c>: the
	/// harvest giver and any non-sowing grower subclass.
	/// </summary>
	/// <remarks>
	/// Returning false from the prefix skips the settable for this scan, which also skips the vanilla
	/// <c>CanReach</c> and every per-cell <c>HasJobOnCell</c> call for that settable. Only AI work-giver
	/// scans are throttled; the float-menu probe that calls <c>PotentialWorkCellsGlobal</c> runs outside
	/// <see cref="GrowerScanThrottle.InScan"/> and is left untouched.
	/// </remarks>
	/// <seealso cref="GrowerScanThrottle"/>
	/// <seealso cref="YaOptSettings.OptGrowerScanThrottle"/>
	[HarmonyPatch(typeof(WorkGiver_Grower), "ExtraRequirements")]
	internal static class RimWorld_WorkGiver_Grower_ExtraRequirements
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptGrowerScanThrottle.Enabled == true;
		}

		static bool Prefix(WorkGiver_Grower __instance, IPlantToGrowSettable settable, ref bool __result)
		{
			return GrowerScanThrottle.TrySkipScan(__instance, settable, ref __result);
		}

		static void Postfix(WorkGiver_Grower __instance, IPlantToGrowSettable settable, Pawn pawn,
			bool __result)
		{
			GrowerScanThrottle.NoteScanStarted(__instance, settable, pawn, __result);
		}
	}
}
