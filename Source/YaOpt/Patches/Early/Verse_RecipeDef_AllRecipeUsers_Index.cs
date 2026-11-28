using System.Collections.Generic;
using HarmonyLib;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches.Early
{
	/// <summary>
	/// Serves <see cref="RecipeDef.AllRecipeUsers" /> from the index. Vanilla has no cache there:
	/// every access allocates an iterator and scans the whole ThingDef database.
	/// </summary>
	/// <remarks>
	/// The composition still reads <c>recipeUsers</c> live, so only the database scan is cached. The
	/// early prefix runs before the lazy cache in <see cref="Patches.Verse_RecipeDef_AllRecipeUsers" />,
	/// so when this option is active the index wins and that patch is skipped.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptDefLookupCache" />
	[HarmonyPatch(typeof(RecipeDef), nameof(RecipeDef.AllRecipeUsers), MethodType.Getter)]
	[HarmonyPriority(Priority.Last)]
	[EarlyPatch]
	internal static class Verse_RecipeDef_AllRecipeUsers_Index
	{
		private static bool Prepare()
		{
			return true;
		}

		private static bool Prefix(RecipeDef __instance, ref IEnumerable<ThingDef> __result)
		{
			if (!DefLookupCacheHelper.CanUse(YaOptGlobal.Settings.OptDefLookupCache))
				return true;

			if (DefLookupIndex.UsersByRecipe == null || !DefLookupIndex.RecipeIndexCurrent)
				return true;

			var users = DefLookupIndex.BuildRecipeUsers(__instance);
			if (users == null)
				return true;

			__result = users;
			return false;
		}
	}
}
