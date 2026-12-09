using HarmonyLib;
using UnityEngine;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Answers <c>GetPartHealth</c> directly when the part is missing or carries no injury.
	/// </summary>
	/// <remarks>
	/// The vanilla loop returns zero for a missing part and otherwise only subtracts injury severities.
	/// With no injury on the part the final value is the max health, clamped by
	/// <c>destroyableByDamage</c>, so the loop adds nothing. A part with an injury keeps the vanilla
	/// loop, which is where the per-injury clamping lives.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMissingPartsIndex"/>
	[HarmonyPatch(typeof(HediffSet), nameof(HediffSet.GetPartHealth))]
	internal static class Verse_HediffSet_GetPartHealth
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			return settings.OptMissingPartsIndex.Enabled &&
				PrepatcherState.MissingPartsActive;
		}

		[HarmonyPriority(Priority.Low)]
		static bool Prefix(HediffSet __instance, BodyPartRecord part, ref float __result)
		{
			if (part == null)
				return true;

			ref var state = ref __instance.MissingPartState();
			if (!MissingPartsIndex.IsUsable(__instance, ref state) ||
				!MissingPartsIndex.TryGetPartIndex(__instance, ref state, part, out var index))
				return true;

			if (MissingPartsIndex.HasBit(state.MissingBits, index))
			{
				__result = 0f;
				return false;
			}

			if (MissingPartsIndex.HasBit(state.InjuryBits, index))
				return true;

			var num = part.def.GetMaxHealth(__instance.pawn);
			num = Mathf.Max(num, 0f);
			if (!part.def.destroyableByDamage)
				num = Mathf.Max(num, 1f);
			__result = Mathf.RoundToInt(num);
			return false;
		}
	}
}
