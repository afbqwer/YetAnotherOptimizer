using System.Reflection;
using HarmonyLib;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Returns the first <c>Hediff_MissingPart</c> for a part, using the missing bitmap to answer null
	/// without scanning.
	/// </summary>
	/// <remarks>
	/// <c>HediffSet.CacheMissingPartsCommonAncestors</c> calls this for every part it visits, so most
	/// calls are for present parts and can be answered from the bitmap. A hit falls back to one scan for
	/// the instance, which only happens on the few missing parts themselves.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMissingPartsIndex"/>
	[HarmonyPatch]
	internal static class Verse_HediffSet_GetFirstHediffMatchingPart_MissingPart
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
				return open.MakeGenericMethod(typeof(Hediff_MissingPart));
			}
			catch
			{
				return null;
			}
		}

		[HarmonyPriority(Priority.Low)]
		static bool Prefix(HediffSet __instance, BodyPartRecord part, ref Hediff_MissingPart __result)
		{
			ref var state = ref __instance.MissingPartState();
			if (!MissingPartsIndex.IsUsable(__instance, ref state))
				return true;
			if (state.MissingBits == null)
			{
				__result = null;
				return false;
			}

			if (!MissingPartsIndex.TryGetPartIndex(__instance, ref state, part, out var index))
				return true;

			if (!MissingPartsIndex.HasBit(state.MissingBits, index))
			{
				__result = null;
				return false;
			}

			// The bitmap says a missing part exists on this part; locate the instance it stands for.
			var hediffs = __instance.hediffs;
			for (var i = 0; i < hediffs.Count; i++)
			{
				if (hediffs[i] is Hediff_MissingPart missingPart && missingPart.Part == part)
				{
					__result = missingPart;
					return false;
				}
			}

			__result = null;
			return false;
		}
	}
}
