using HarmonyLib;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Walks the ancestor chain against the per-part added-part index instead of scanning the hediff list
	/// once per ancestor.
	/// </summary>
	/// <remarks>
	/// Vanilla calls <c>HasDirectlyAddedPartFor</c> for the part and every ancestor, and each call scans
	/// the whole hediff list. The index makes the whole walk one lookup per ancestor. A set with no added
	/// part at all answers false immediately for a real part; a null part or an unnumbered part in the
	/// chain falls back to vanilla.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMissingPartsIndex"/>
	[HarmonyPatch(typeof(HediffSet), nameof(HediffSet.PartOrAnyAncestorHasDirectlyAddedParts))]
	internal static class Verse_HediffSet_PartOrAnyAncestorHasDirectlyAddedParts
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			return settings.OptMissingPartsIndex.Enabled &&
				PrepatcherState.MissingPartsActive;
		}

		[HarmonyPriority(Priority.Low)]
		static bool Prefix(HediffSet __instance, BodyPartRecord part, ref bool __result)
		{
			ref var state = ref __instance.MissingPartState();
			if (!MissingPartsIndex.IsUsable(__instance, ref state))
				return true;

			// Vanilla would match a directly added part with a null Part; keep its scan for that case.
			if (part == null)
				return true;

			if (state.AddedParts == null)
			{
				__result = false;
				return false;
			}

			for (var current = part; current != null; current = current.parent)
			{
				if (!MissingPartsIndex.TryGetPartIndex(ref state, current, out var index))
					return true;
				if (state.AddedParts[index] != null)
				{
					__result = true;
					return false;
				}
			}

			__result = false;
			return false;
		}
	}
}
