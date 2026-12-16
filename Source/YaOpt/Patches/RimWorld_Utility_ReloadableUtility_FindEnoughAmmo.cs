using System.Collections.Generic;
using HarmonyLib;
using RimWorld.Utility;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Replaces the whole-haulable scan of <see cref="ReloadableUtility.FindEnoughAmmo"/> with an
	/// ammo-def indexed region search.
	/// </summary>
	/// <seealso cref="YaOptSettings.OptReloadAmmoSearch"/>
	/// <seealso cref="ReloadAmmoSearch"/>
	[HarmonyPatch(typeof(ReloadableUtility), nameof(ReloadableUtility.FindEnoughAmmo))]
	internal static class RimWorld_Utility_ReloadableUtility_FindEnoughAmmo
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptReloadAmmoSearch.Enabled;
		}

		static bool Prefix(Pawn pawn, IntVec3 rootCell, IReloadableComp reloadable, bool forceReload,
			ref List<Thing> __result)
		{
			return !ReloadAmmoSearch.TryFind(pawn, rootCell, reloadable, forceReload, out __result);
		}
	}
}