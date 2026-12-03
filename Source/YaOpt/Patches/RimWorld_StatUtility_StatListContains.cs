using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Serves the bed-rest stat-list membership check from a per-list cache.
	/// </summary>
	/// <remarks>
	/// Only <see cref="StatDefOf.BedRestEffectiveness"/> is cached, because that is the query the
	/// sleeping tick repeats for every pawn. Other stats keep the vanilla linear scan.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptBedStatListCache"/>
	/// <seealso cref="BedStatListCache"/>
	[HarmonyPatch(typeof(StatUtility), nameof(StatUtility.StatListContains))]
	internal static class RimWorld_StatUtility_StatListContains
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptBedStatListCache.Enabled == true;
		}

		static bool Prefix(List<StatModifier> modList, StatDef stat, ref bool __result)
		{
			if (stat != StatDefOf.BedRestEffectiveness || modList == null || Current.Game == null)
				return true;
			if (!BedStatListCache.TryGet(modList, out __result))
				return true;
			return false;
		}

		static void Postfix(List<StatModifier> modList, StatDef stat, bool __result, bool __runOriginal)
		{
			if (!__runOriginal || stat != StatDefOf.BedRestEffectiveness || modList == null || Current.Game == null)
				return;
			BedStatListCache.Store(modList, __result);
		}
	}
}
