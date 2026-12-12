using HarmonyLib;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Answers <c>HasDirectlyAddedPartFor</c> from the per-part added-part index.
	/// </summary>
	/// <remarks>
	/// Vanilla scans the hediff list for a <c>Hediff_AddedPart</c> on the part. The index stores the
	/// first such hediff per part, so both the boolean answer and the identity query are one read. When
	/// the set has no added part at all the answer is false for every part; a null part keeps the
	/// vanilla scan, because the index cannot represent an added part whose own Part is null.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMissingPartsIndex"/>
	[HarmonyPatch(typeof(HediffSet), nameof(HediffSet.HasDirectlyAddedPartFor))]
	internal static class Verse_HediffSet_HasDirectlyAddedPartFor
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

			// Vanilla matches a directly added part whose Part is null; the index cannot hold one, so a
			// null part keeps the vanilla scan whatever the set contains.
			if (part == null)
				return true;

			if (state.AddedParts == null)
			{
				__result = false;
				return false;
			}

			if (!MissingPartsIndex.TryGetPartIndex(ref state, part, out var index))
				return true;

			__result = state.AddedParts[index] != null;
			return false;
		}
	}
}
