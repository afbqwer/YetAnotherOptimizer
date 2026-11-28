using System.Collections.Generic;
using HarmonyLib;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches.Early
{
	/// <summary>
	/// Fills the private per-def cache from the index on first access. Vanilla's getter is left
	/// untouched: it checks the cache first and returns it when non-null.
	/// </summary>
	/// <seealso cref="YaOptSettings.OptDefLookupCache" />
	[HarmonyPatch(typeof(ThingDef), nameof(ThingDef.AllRecipes), MethodType.Getter)]
	[HarmonyPriority(Priority.Last)]
	[EarlyPatch]
	internal static class Verse_ThingDef_AllRecipes
	{
		private static bool Prepare()
		{
			return true;
		}

		private static bool Prefix(ThingDef __instance)
		{
			if (!DefLookupCacheHelper.CanUse(YaOptGlobal.Settings.OptDefLookupCache))
				return true;

			var index = DefLookupIndex.ByDef;
			if (index == null || !DefLookupIndex.IsCurrent)
				return true;

			if (__instance.allRecipesCached != null)
				return true;

			if (!index.TryGetValue(__instance, out var recipes))
			{
				// The index holds every def that owns a recipe or is listed in one, so a miss means
				// this def has none. Publishing the empty list keeps vanilla's full-database scan
				// (every RecipeDef, each with a list Contains) out of the picture; without it most
				// defs would never be served from the index at all.
				__instance.allRecipesCached = new List<RecipeDef>();
				return true;
			}

			// A fresh list per def, like vanilla: callers that mutate the cached list must not affect the
			// index or other defs.
			__instance.allRecipesCached = new List<RecipeDef>(recipes);
			return true;
		}
	}
}