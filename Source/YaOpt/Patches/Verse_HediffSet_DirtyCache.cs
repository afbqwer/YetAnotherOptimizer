using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Rebuilds the missing-parts index before the vanilla body runs, then drops the cached sleep-related
	/// hediff answers, the cached move-speed accumulator and the cached pawn stats after any hediff change.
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
	/// <para>
	/// <c>PainShockThreshold</c>, <c>MaxNutrition</c> and the two comfortable-temperature stats are
	/// served from <c>StatWorker</c>'s temporary cache, which nothing invalidates by itself. A hediff
	/// stage is what moves all four behind the player's back - pain-shock offsets, body-size growth and
	/// temperature offsets - so they are dropped here rather than waiting out the interval.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptSleepHediffCache"/>
	/// <seealso cref="YaOptSettings.OptMissingPartsIndex"/>
	/// <seealso cref="YaOptSettings.OptMoveSpeedStatCache"/>
	/// <seealso cref="YaOptSettings.OptStatCache"/>
	/// <seealso cref="SleepWakeCache"/>
	/// <seealso cref="MissingPartsIndex"/>
	/// <seealso cref="MoveSpeedFastPath"/>
	[HarmonyPatch(typeof(HediffSet), nameof(HediffSet.DirtyCache))]
	internal static class Verse_HediffSet_DirtyCache
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			return PrepatcherState.SleepWakeActive || PrepatcherState.MissingPartsActive ||
				settings.OptMoveSpeedStatCache.Enabled || settings.OptStatCache.Enabled;
		}

		/// <summary>
		/// Rebuilds the missing-parts index before the vanilla body runs.
		/// </summary>
		/// <remarks>
		/// The prefix, not the postfix, is what makes the index useful: <c>DirtyCache</c> calls
		/// <c>CacheMissingPartsCommonAncestors</c> itself, and that walk reads the index once per body part.
		/// Rebuilding after the body returned would leave every one of those reads stamped with the previous
		/// hediff count - the list has already changed by then - so they would all fall back to the vanilla
		/// scan and the rewrite would buy nothing. Priority.First keeps the rebuild ahead of any foreign
		/// prefix that could skip the body.
		/// </remarks>
		[HarmonyPriority(Priority.First)]
		static void Prefix(HediffSet __instance)
		{
			if (PrepatcherState.MissingPartsActive)
				MissingPartsIndex.Rebuild(__instance);
		}

		static void Postfix(HediffSet __instance)
		{
			if (PrepatcherState.SleepWakeActive)
				SleepWakeCache.Invalidate(__instance);

			var pawn = __instance.pawn;
			if (pawn == null)
				return;

			var settings = YaOptGlobal.Settings;

			if (settings.OptMoveSpeedStatCache.Applied == true)
			{
				MoveSpeedFastPath.Invalidate(pawn);

				// The glow part's gate scans the hediff list for the shambler hediff and asks for the
				// sight capacity, so a hediff change is what can flip it.
				MoveSpeedGlowGate.Invalidate(pawn);
			}

			if (settings.OptStatCache.Applied == true)
			{
				StatDefOf.PainShockThreshold.Worker.ClearCacheForThing(pawn);
				StatDefOf.MaxNutrition.Worker.ClearCacheForThing(pawn);
				StatDefOf.ComfyTemperatureMin.Worker.ClearCacheForThing(pawn);
				StatDefOf.ComfyTemperatureMax.Worker.ClearCacheForThing(pawn);
			}
		}
	}
}
