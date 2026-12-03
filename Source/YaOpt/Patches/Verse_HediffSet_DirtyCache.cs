using HarmonyLib;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Drops the cached sleep-related hediff answers after any hediff change.
	/// </summary>
	/// <remarks>
	/// Vanilla runs <c>DirtyCache</c> from <c>Notify_HediffAdded</c>, <c>Notify_HediffRemoved</c> and
	/// <c>Notify_HediffChanged</c>; the last one covers a severity change that moves a hediff into a
	/// new stage.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptSleepHediffCache"/>
	/// <seealso cref="SleepWakeCache"/>
	[HarmonyPatch(typeof(HediffSet), nameof(HediffSet.DirtyCache))]
	internal static class Verse_HediffSet_DirtyCache
	{
		static bool Prepare()
		{
			return PrepatcherState.SleepWakeActive;
		}

		static void Postfix(HediffSet __instance)
		{
			SleepWakeCache.Invalidate(__instance);
		}
	}
}
