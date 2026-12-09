using HarmonyLib;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Answers <c>Hediff_MissingPart.ParentIsMissing</c> from the missing bitmap.
	/// </summary>
	/// <remarks>
	/// Vanilla scans the whole hediff list for a missing part on <c>Part.parent</c>. This getter is reached
	/// from <c>BleedRate</c>, <c>PainOffset</c>, <c>TendableNow</c> and <c>IsFreshNonSolidExtremity</c>,
	/// the last of which the health panel, the wound drawer and the tendable-hediff scan call repeatedly.
	/// The answer is exactly <c>PartIsMissing(Part.parent)</c>.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMissingPartsIndex"/>
	[HarmonyPatch(typeof(Hediff_MissingPart), "ParentIsMissing", MethodType.Getter)]
	internal static class Verse_Hediff_MissingPart_ParentIsMissing
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			return settings.OptMissingPartsIndex.Enabled &&
				PrepatcherState.MissingPartsActive;
		}

		[HarmonyPriority(Priority.Low)]
		static bool Prefix(Hediff_MissingPart __instance, ref bool __result)
		{
			var part = __instance.Part;
			// Vanilla dereferences Part.parent without a null check; keep its exception point.
			if (part == null)
				return true;

			var parent = part.parent;
			if (parent == null)
			{
				__result = false;
				return false;
			}

			var set = __instance.pawn?.health?.hediffSet;
			if (set == null)
				return true;

			ref var state = ref set.MissingPartState();
			if (!MissingPartsIndex.IsUsable(set, ref state) ||
				!MissingPartsIndex.TryGetPartIndex(set, ref state, parent, out var index))
				return true;

			__result = MissingPartsIndex.HasBit(state.MissingBits, index);
			return false;
		}
	}
}
