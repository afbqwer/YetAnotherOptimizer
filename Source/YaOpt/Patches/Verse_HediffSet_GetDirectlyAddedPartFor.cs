using HarmonyLib;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Returns the first directly added part for a body part from the per-part index.
	/// </summary>
	/// <remarks>
	/// <c>TryGetDirectlyAddedPartFor</c> delegates to this method, so both queries are covered. A set
	/// with no added part at all answers null for every part; a null part or an unnumbered or foreign
	/// part falls back to the vanilla scan, because the index cannot represent an added part whose own
	/// Part is null.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMissingPartsIndex"/>
	[HarmonyPatch(typeof(HediffSet), nameof(HediffSet.GetDirectlyAddedPartFor))]
	internal static class Verse_HediffSet_GetDirectlyAddedPartFor
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			return settings.OptMissingPartsIndex.Enabled &&
				PrepatcherState.MissingPartsActive;
		}

		[HarmonyPriority(Priority.Low)]
		static bool Prefix(HediffSet __instance, BodyPartRecord part, ref Hediff __result)
		{
			ref var state = ref __instance.MissingPartState();
			if (!MissingPartsIndex.IsUsable(__instance, ref state))
				return true;

			// Vanilla matches a directly added part whose Part is null; the index cannot hold one, so a
			// null part keeps the vanilla scan whatever the set contains.
			if (part == null)
				return true;

			if (state.AddedParts == null)
			{
				__result = null;
				return false;
			}

			if (!MissingPartsIndex.TryGetPartIndex(ref state, part, out var index))
				return true;

			__result = state.AddedParts[index];
			return false;
		}
	}
}
