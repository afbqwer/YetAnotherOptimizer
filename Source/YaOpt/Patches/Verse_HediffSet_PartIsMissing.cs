using HarmonyLib;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Answers <c>PartIsMissing</c> from the per-part missing bitmap instead of scanning the hediff list.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The method compares the part of every hediff against the argument, so a pawn carrying a dozen
	/// injuries pays a dozen comparisons per body part. It is also the inner loop of
	/// <c>GetNotMissingParts</c> for callers that pass a filter.
	/// </para>
	/// <para>
	/// <see cref="MissingPartsIndex"/> rebuilds the bitmap from <c>DirtyCache</c> only; a stale entry,
	/// an unnumbered part, or a part from another body makes this prefix fall back to the vanilla scan
	/// instead of rebuilding on the read path.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMissingPartsIndex"/>
	[HarmonyPatch(typeof(HediffSet), nameof(HediffSet.PartIsMissing))]
	internal static class Verse_HediffSet_PartIsMissing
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
			if (!MissingPartsIndex.IsUsable(__instance, ref state) ||
				!MissingPartsIndex.TryGetPartIndex(__instance, ref state, part, out var index))
				return true;

			__result = MissingPartsIndex.HasBit(state.MissingBits, index);
			return false;
		}
	}
}
