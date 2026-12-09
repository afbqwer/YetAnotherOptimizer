using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Skips the per-hediff stage loop in <c>CalculatePartEfficiency</c> when no hedge on the part carries a
	/// stage effect.
	/// </summary>
	/// <remarks>
	/// <para>
	/// After the part index, the remaining n-sized cost in this method is the scan that sums
	/// <c>CurStage.partEfficiencyOffset</c> and ORs <c>partIgnoreMissingHP</c> for every hediff on the
	/// part. Both values are stage-level structural facts: a stage index changes through
	/// <c>Notify_HediffChanged</c> into <c>DirtyCache</c>, so the per-part aggregate built there is
	/// current.
	/// </para>
	/// <para>
	/// The fast path is taken only when the aggregate for this part is exactly neutral, no two added
	/// parts share one part, and no part hediff overrides <c>CurStage</c>/<c>CurStageIndex</c> at runtime.
	/// It also requires a null <c>impactors</c> list, because the vanilla loop records specific hediffs
	/// there; the health panel keeps the vanilla body.
	/// </para>
	/// <para>
	/// The ancestor chain reads the index rather than <c>GetFirstHediffMatchingPart&lt;Hediff_AddedPart&gt;</c>.
	/// That generic's instantiations share one native body, so a prefix added for the missing-part caller
	/// would also answer here - and answer null, because a part that carries an added part is not missing.
	/// The rebuild stores the same instance the call would return, so reading it costs a bounds-checked
	/// array index and keeps the generic unpatched for every other caller.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptPartEfficiencyFastPath"/>
	/// <seealso cref="MissingPartsIndex"/>
	[HarmonyPatch(typeof(PawnCapacityUtility), nameof(PawnCapacityUtility.CalculatePartEfficiency))]
	internal static class Verse_PawnCapacityUtility_CalculatePartEfficiency
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			return settings.OptPartEfficiencyFastPath.Enabled &&
				PrepatcherState.MissingPartsActive;
		}

		[HarmonyPriority(Priority.Low)]
		static bool Prefix(HediffSet diffSet, BodyPartRecord part, bool ignoreAddedParts,
			List<PawnCapacityUtility.CapacityImpactor> impactors, ref float __result)
		{
			if (impactors != null || part == null)
				return true;

			ref var state = ref diffSet.MissingPartState();
			if (!MissingPartsIndex.IsUsable(diffSet, ref state))
				return true;
			if (state.DuplicateAddedPart || state.DynamicPartStage)
				return true;
			if (!MissingPartsIndex.TryGetPartIndex(diffSet, ref state, part, out var index))
				return true;

			if (state.PartEfficiencyOffset != null && state.PartEfficiencyOffset[index] != 0f)
				return true;
			if (state.PartIgnoreMissingHP != null && state.PartIgnoreMissingHP[index])
				return true;

			// Vanilla asks the hediff list for the first added part on each ancestor and returns its part
			// efficiency. The rebuild already kept exactly that instance per part - it stores the first one
			// and the DuplicateAddedPart gate above proves there is no second - so read it instead of
			// calling the shared generic, which cannot be patched per instantiation.
			var addedParts = state.AddedParts;
			for (var parent = part.parent; parent != null; parent = parent.parent)
			{
				// An unnumbered or foreign part cannot be answered from the index; hand the whole call
				// back to vanilla rather than guess.
				if (!MissingPartsIndex.TryGetPartIndex(diffSet, ref state, parent, out var parentIndex))
					return true;

				var addedPart = addedParts != null ? addedParts[parentIndex] : null;
				if (addedPart == null)
					continue;

				__result = addedPart.def.addedPartProps.partEfficiency;
				return false;
			}

			if (part.parent != null && diffSet.PartIsMissing(part.parent))
			{
				__result = 0f;
				return false;
			}

			var num = 1f;
			if (!ignoreAddedParts && state.AddedParts != null)
			{
				var added = state.AddedParts[index];
				if (added != null)
					num *= added.def.addedPartProps.partEfficiency;
			}

			// The stage loop contributes nothing here: num2 stays 0 and flag stays false, which leaves the
			// vanilla tail as a plain clamp to zero.
			var health = diffSet.GetPartHealth(part) / part.def.GetMaxHealth(diffSet.pawn);
			if (health != 1f)
			{
				if (DamageWorker_AddInjury.ShouldReduceDamageToPreservePart(part))
					health = Mathf.InverseLerp(0.1f, 1f, health);
				num *= health;
			}

			__result = Mathf.Max(num, 0f);
			return false;
		}
	}
}
