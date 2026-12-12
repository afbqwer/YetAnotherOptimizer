using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;
using UnlockedHeader = RimWorld.ResearchPrerequisitesUtility.UnlockedHeader;

namespace YaOpt.Patches.Early
{
	/// <summary>
	/// Serves the grouped "Unlocks" panel entries from the precomputed index.
	/// </summary>
	/// <seealso cref="YaOptSettings.OptDefLookupCache" />
	[HarmonyPatch(typeof(ResearchPrerequisitesUtility),
		nameof(ResearchPrerequisitesUtility.UnlockedDefsGroupedByPrerequisites))]
	[EarlyPatch]
	internal static class Verse_ResearchPrerequisitesUtility_UnlockedDefsGroupedByPrerequisites
	{
		private static bool Prepare()
		{
			return true;
		}

		private static bool Prefix(ResearchProjectDef rd,
			ref List<Pair<UnlockedHeader, List<Def>>> __result)
		{
			if (YaOptGlobal.Settings.OptDefLookupCache.Applied != true ||
				DefLookupIndex.GroupsPatched)
			{
				return true;
			}

			var index = DefLookupIndex.UnlockedGroupsByProject;
			if (index == null || !DefLookupIndex.ResearchIndexCurrent)
				return true;

			if (!index.TryGetValue(rd, out var groups))
			{
				// Unknown project: vanilla recomputes it (and falls back consistently through the
				// def-level patch if that project is not part of the index).
				return true;
			}

			__result = Copy(groups);
			return false;
		}

		/// <summary>
		/// Hands out a fresh header per entry, so a caller that writes into <c>unlockedBy</c> cannot reach
		/// the shared instances the index builds (one per distinct set, reused across defs).
		/// </summary>
		/// <remarks>
		/// Vanilla rebuilds both the headers and their lists on every call, and the research window only
		/// reads them, so this costs one small list per group on the first visit of a project.
		/// </remarks>
		private static List<Pair<UnlockedHeader, List<Def>>> Copy(
			List<Pair<UnlockedHeader, List<Def>>> groups)
		{
			var copy = new List<Pair<UnlockedHeader, List<Def>>>(groups.Count);
			for (var i = 0; i < groups.Count; i++)
			{
				var pair = groups[i];
				copy.Add(new Pair<UnlockedHeader, List<Def>>(
					new UnlockedHeader(new List<ResearchProjectDef>(pair.First.unlockedBy)), pair.Second));
			}

			return copy;
		}
	}
}