using System.Collections.Generic;
using HarmonyLib;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches.Early
{
	/// <summary>
	/// Fills the private per-project cache from the index on first access. Vanilla's getter checks
	/// the cache first, so returning true leaves its own logic in charge of the (cheap) return.
	/// </summary>
	/// <seealso cref="YaOptSettings.OptDefLookupCache" />
	[HarmonyPatch(typeof(ResearchProjectDef), nameof(ResearchProjectDef.UnlockedDefs), MethodType.Getter)]
	[HarmonyPriority(Priority.Last)]
	[EarlyPatch]
	internal static class Verse_ResearchProjectDef_UnlockedDefs
	{
		private static bool Prepare()
		{
			return true;
		}

		private static bool Prefix(ResearchProjectDef __instance)
		{
			if (!DefLookupCacheHelper.CanUse(YaOptGlobal.Settings.OptDefLookupCache))
				return true;

			var index = DefLookupIndex.DefsByProject;
			if (index == null)
				return true;

			if (!DefLookupIndex.IsCurrent)
			{
				// A def was added or removed after the index was built, so a list we filled from it
				// may be missing the newer entries. Drop it and let vanilla compute; the rebuild at
				// the end of the constructor pass publishes a current index again.
				__instance.cachedUnlockedDefs = null;
				return true;
			}

			if (__instance.cachedUnlockedDefs != null)
				return true;

			if (!index.TryGetValue(__instance, out var defs))
			{
				// Unknown project (not in the database when the index was built): vanilla behaviour.
				return true;
			}

			// A fresh list per project, like vanilla: callers that mutate the cached list must not
			// affect the index.
			__instance.cachedUnlockedDefs = new List<Def>(defs);
			return true;
		}
	}
}