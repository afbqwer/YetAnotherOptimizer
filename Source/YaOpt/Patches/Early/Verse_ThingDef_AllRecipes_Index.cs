using System;
using HarmonyLib;
using Verse;

namespace YaOpt.Patches.Early
{
	/// <summary>
	/// Fills the private per-def cache from the index on first access while the static-constructor
	/// pass is running. Vanilla's getter is left untouched: it checks the cache first and returns it
	/// when non-null.
	/// </summary>
	/// <remarks>
	/// First access is the same moment vanilla would fill the cache, so a constructor that changes a
	/// def's <c>recipes</c> or a recipe's <c>recipeUsers</c> before reading the getter still gets the
	/// live lists. <see cref="DefLookupCacheHelper.RebuildAfterConstructors" /> removes this prefix
	/// after <see cref="Helpers.DefLookupIndex.PrefillAllRecipes" /> filled the remaining caches, so
	/// the runtime getter stays a plain one-field method that Harmony does not intercept.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptDefLookupCache" />
	[HarmonyPatch(typeof(ThingDef), nameof(ThingDef.AllRecipes), MethodType.Getter)]
	[HarmonyPriority(Priority.Last)]
	[EarlyPatch]
	internal static class Verse_ThingDef_AllRecipes_Index
	{
		private static bool Prepare()
		{
			return true;
		}

		private static bool Prefix(ThingDef __instance)
		{
			if (YaOptGlobal.Settings.OptDefLookupCache.Applied != true)
				return true;

			if (DefLookupIndex.ByDef == null || !DefLookupIndex.RecipeIndexCurrent)
				return true;

			if (__instance.allRecipesCached != null)
				return true;

			var recipes = DefLookupIndex.BuildRecipes(__instance);
			if (recipes == null)
				return true;

			DefLookupIndex.AssignInitialRecipes(__instance, recipes);
			DefLookupIndex.NoteServed();
#if YAOPT_DEF_LOOKUP_PROBE
			DefLookupProbe.NoteIndexServed();
#endif
			return true;
		}

		/// <summary>
		/// Removes this prefix from the getter once the constructor pass is over and the remaining
		/// caches have been filled. Safe to call when the prefix is already gone.
		/// </summary>
		internal static void Uninstall()
		{
			try
			{
				var getter = AccessTools.PropertyGetter(typeof(ThingDef), nameof(ThingDef.AllRecipes));
				var prefix = AccessTools.Method(typeof(Verse_ThingDef_AllRecipes_Index), nameof(Prefix));
				if (getter == null || prefix == null)
					return;

				YaOptMod.Instance?.EarlyHarmony?.Unpatch(getter, prefix);
			}
			catch (Exception exception)
			{
				YaOptMod.Debug("Could not remove the startup AllRecipes prefix:\n" + exception);
			}
		}
	}
}