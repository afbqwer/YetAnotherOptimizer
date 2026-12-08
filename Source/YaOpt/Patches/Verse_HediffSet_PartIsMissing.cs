using HarmonyLib;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Answers <c>PartIsMissing</c> from the per-hediff-set missing-part count instead of scanning the
	/// hediff list.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The method compares the part of every hediff against the argument, so a pawn carrying a dozen
	/// injuries pays a dozen comparisons per body part. It is also the inner loop of
	/// <c>GetNotMissingParts</c> for callers that pass a filter.
	/// </para>
	/// <para>
	/// When no hediff is a <c>Hediff_MissingPart</c> the scan cannot return true for any argument,
	/// including null, so answering false is exact. <see cref="MissingPartsIndex"/> keeps the count and
	/// is refreshed here as well: the same call can reach this method before anything else has touched
	/// the set.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMissingPartsIndex"/>
	[HarmonyPatch(typeof(HediffSet), nameof(HediffSet.PartIsMissing))]
	internal static class Verse_HediffSet_PartIsMissing
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			return settings != null && settings.OptMissingPartsIndex.Enabled &&
				PrepatcherState.MissingPartsActive;
		}

		[HarmonyPriority(Priority.Low)]
		static bool Prefix(HediffSet __instance, ref bool __result)
		{
			if (MissingPartsIndex.HasMissingPart(__instance))
				return true;

			__result = false;
			return false;
		}
	}
}
