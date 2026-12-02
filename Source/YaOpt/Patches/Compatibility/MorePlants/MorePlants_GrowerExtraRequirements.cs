using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches.Compatibility.MorePlants
{
	/// <summary>
	/// Applies the grower scan throttle to Vanilla Plants Expanded - More Plants' growing settables.
	/// </summary>
	/// <remarks>
	/// The mod's sandy, aquatic and flower-garden givers derive from <c>WorkGiver_Scanner</c>, not from
	/// <c>WorkGiver_Grower</c>, so the base patches never see them. Each class declares its own
	/// <c>ExtraRequirements</c>; harvesting classes inherit the one on the base giver while the sow
	/// classes override it, so all six declarations are patched.
	/// </remarks>
	/// <seealso cref="GrowerScanThrottle"/>
	[HarmonyPatch]
	internal static class MorePlants_GrowerExtraRequirements
	{
		private static readonly string[] TypeNames =
		{
			"VanillaPlantsExpandedMorePlants.WorkGiver_GrowerSandy",
			"VanillaPlantsExpandedMorePlants.WorkGiver_GrowerAquatic",
			"VanillaPlantsExpandedMorePlants.WorkGiver_GrowerFlowerGarden",
			"VanillaPlantsExpandedMorePlants.WorkGiver_GrowerSowSandy",
			"VanillaPlantsExpandedMorePlants.WorkGiver_GrowerSowAquatic",
			"VanillaPlantsExpandedMorePlants.WorkGiver_GrowerSowFlowerGarden",
		};

		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptGrowerScanThrottle.Enabled == true && CountTargets() > 0;
		}

		static IEnumerable<MethodBase> TargetMethods()
		{
			for (var i = 0; i < TypeNames.Length; i++)
			{
				var method = Resolve(TypeNames[i]);
				if (method != null)
					yield return method;
			}
		}

		static bool Prefix(WorkGiver __instance, IPlantToGrowSettable settable, ref bool __result)
		{
			return GrowerScanThrottle.TrySkipScan(__instance, settable, ref __result);
		}

		static void Postfix(WorkGiver __instance, IPlantToGrowSettable settable, Pawn pawn, bool __result)
		{
			GrowerScanThrottle.NoteScanStarted(__instance, settable, pawn, __result);
		}

		private static MethodBase Resolve(string typeName)
		{
			var type = TypeLookup.Get(typeName);
			return type == null ? null : AccessTools.DeclaredMethod(type, "ExtraRequirements");
		}

		private static int CountTargets()
		{
			var count = 0;
			for (var i = 0; i < TypeNames.Length; i++)
			{
				if (Resolve(TypeNames[i]) != null)
					count++;
			}
			return count;
		}
	}
}
