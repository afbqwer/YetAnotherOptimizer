using HarmonyLib;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Serves <c>HasHediffBlocksSleeping</c> from the cached answer until the hediff set changes.
	/// </summary>
	/// <seealso cref="YaOptSettings.OptSleepHediffCache"/>
	/// <seealso cref="SleepWakeCache"/>
	[HarmonyPatch(typeof(HediffSet), nameof(HediffSet.HasHediffBlocksSleeping))]
	internal static class Verse_HediffSet_HasHediffBlocksSleeping
	{
		static bool Prepare()
		{
			return PrepatcherState.SleepWakeActive;
		}

		static bool Prefix(HediffSet __instance, ref bool __result)
		{
			return !SleepWakeCache.TryGetBlocksSleeping(__instance, out __result);
		}

		static void Postfix(HediffSet __instance, bool __result, bool __runOriginal)
		{
			if (__runOriginal)
				SleepWakeCache.StoreBlocksSleeping(__instance, __result);
		}
	}
}
