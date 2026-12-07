using HarmonyLib;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Drops the cached sleep-related hediff answers and the cached move-speed accumulator after any
	/// hediff change.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla runs <c>DirtyCache</c> from <c>Notify_HediffAdded</c>, <c>Notify_HediffRemoved</c> and
	/// <c>Notify_HediffChanged</c>; the last one covers a severity change that moves a hediff into a
	/// new stage.
	/// </para>
	/// <para>
	/// That set is exactly the hint the move-speed accumulator needs. <c>Hediff.Severity</c> only
	/// raises the notification when the stage index changes, when the hediff turns lethal, or when an
	/// injury crosses an integer boundary, so ordinary bleed-out drift inside one stage does not
	/// invalidate anything - the accumulator's own interval covers that instead.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptSleepHediffCache"/>
	/// <seealso cref="YaOptSettings.OptMoveSpeedStatCache"/>
	/// <seealso cref="SleepWakeCache"/>
	/// <seealso cref="MoveSpeedFastPath"/>
	[HarmonyPatch(typeof(HediffSet), nameof(HediffSet.DirtyCache))]
	internal static class Verse_HediffSet_DirtyCache
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			return PrepatcherState.SleepWakeActive ||
				(settings != null && settings.OptMoveSpeedStatCache.Enabled);
		}

		static void Postfix(HediffSet __instance)
		{
			if (PrepatcherState.SleepWakeActive)
				SleepWakeCache.Invalidate(__instance);

			if (YaOptGlobal.Settings?.OptMoveSpeedStatCache.Enabled == true)
				MoveSpeedFastPath.Invalidate(__instance.pawn);
		}
	}
}
