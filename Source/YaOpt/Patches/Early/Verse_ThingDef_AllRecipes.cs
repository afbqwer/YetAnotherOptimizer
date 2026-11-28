using HarmonyLib;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches.Early
{
	/// <summary>
	/// Fills the private per-def cache from the index on first access. Vanilla's getter is left
	/// untouched: it checks the cache first and returns it when non-null.
	/// </summary>
	/// <remarks>
	/// Only the "recipes that name this def" half comes from the index. The def's own
	/// <c>recipes</c> are read live, because a mod may append a generated recipe to them at any
	/// time and a snapshot of that list would go stale with no way to notice.
	/// </remarks>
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

			if (DefLookupIndex.ByDef == null || !DefLookupIndex.RecipeIndexCurrent)
				return true;

			if (__instance.allRecipesCached != null)
				return true;

			// A fresh list per def, like vanilla: callers that mutate the cached list must not affect
			// the index or other defs. Vanilla's own scan is skipped for every def, including the ones
			// no recipe names.
			var recipes = DefLookupIndex.BuildRecipes(__instance);
			if (recipes == null)
				return true;

			__instance.allRecipesCached = recipes;
			return true;
		}
	}
}
