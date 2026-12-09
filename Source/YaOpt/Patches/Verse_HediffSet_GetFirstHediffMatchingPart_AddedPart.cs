using System.Reflection;
using HarmonyLib;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Returns the first <c>Hediff_AddedPart</c> for a part from the per-part index.
	/// </summary>
	/// <remarks>
	/// This is the closed generic instance that <c>PawnCapacityUtility.CalculatePartEfficiency</c> uses
	/// while walking ancestors. Patching a closed instance is required: Harmony cannot patch the open
	/// generic definition reliably.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMissingPartsIndex"/>
	[HarmonyPatch]
	internal static class Verse_HediffSet_GetFirstHediffMatchingPart_AddedPart
	{
		private static MethodBase _target;

		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			if (!settings.OptMissingPartsIndex.Enabled || !PrepatcherState.MissingPartsActive)
				return false;
			_target = ResolveTarget();
			return _target != null;
		}

		static MethodBase TargetMethod()
		{
			return _target;
		}

		private static MethodBase ResolveTarget()
		{
			var open = AccessTools.Method(typeof(HediffSet),
				nameof(HediffSet.GetFirstHediffMatchingPart));
			if (open == null || !open.IsGenericMethodDefinition)
				return null;
			try
			{
				return open.MakeGenericMethod(typeof(Hediff_AddedPart));
			}
			catch
			{
				return null;
			}
		}

		[HarmonyPriority(Priority.Low)]
		static bool Prefix(HediffSet __instance, BodyPartRecord part, ref Hediff_AddedPart __result)
		{
			ref var state = ref __instance.MissingPartState();
			if (!MissingPartsIndex.IsUsable(__instance, ref state))
				return true;
			if (state.AddedParts == null)
			{
				__result = null;
				return false;
			}

			if (!MissingPartsIndex.TryGetPartIndex(__instance, ref state, part, out var index))
				return true;

			__result = state.AddedParts[index];
			return false;
		}
	}
}
