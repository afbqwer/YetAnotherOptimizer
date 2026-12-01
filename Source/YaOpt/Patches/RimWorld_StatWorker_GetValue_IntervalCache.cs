using HarmonyLib;
using RimWorld;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Supplies the temporary-stat-cache interval for the four stats whose vanilla call sites pass an
	/// interval that is too short (or no interval at all).
	/// </summary>
	/// <remarks>
	/// <para>
	/// These used to be four separate patch classes on the same method, so every
	/// <see cref="StatWorker.GetValue"/> call paid four Harmony wrappers and four option lookups.
	/// The dispatch below is a handful of reference comparisons, and the stat references are mutually
	/// exclusive, so one prefix does exactly the same work as the four did.
	/// </para>
	/// <para>
	/// Each option is still checked per call: the patch installs when any of the four is on, and the
	/// options can be toggled without a restart.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMoveSpeedStatCache"/>
	/// <seealso cref="YaOptSettings.OptImmunityStatCache"/>
	/// <seealso cref="YaOptSettings.OptLearningStatCache"/>
	/// <seealso cref="YaOptSettings.OptMentalBreakThresholdStatCache"/>
	/// <seealso cref="Xml.PatchOperationSettingGate"/>
	[HarmonyPatch(typeof(StatWorker))]
	[HarmonyPatch(nameof(StatWorker.GetValue), typeof(Thing), typeof(bool), typeof(int))]
	internal static class RimWorld_StatWorker_GetValue_IntervalCache
	{
		/// <summary>
		/// Short enough that a mid-walk leg break (Moving capacity drop) shows up within a third of a
		/// second, and the same window is used for immunity and learning, whose inputs (food, rest,
		/// bed, age) change on a similar scale.
		/// </summary>
		private const int DefaultInterval = 20;

		/// <summary>
		/// The colonist bar reads the mental-breaker thresholds every frame while the stat rarely
		/// changes; two seconds of staleness is invisible in that UI.
		/// </summary>
		private const int MentalBreakInterval = 120;

		/// <summary>
		/// The interval vanilla itself passes for <see cref="StatDefOf.MentalBreakThreshold"/>.
		/// </summary>
		private const int VanillaMentalBreakInterval = 5;

		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null)
				return false;

			return settings.OptMoveSpeedStatCache.Enabled ||
				   settings.OptImmunityStatCache.Enabled ||
				   settings.OptLearningStatCache.Enabled ||
				   settings.OptMentalBreakThresholdStatCache.Enabled;
		}

		static void Prefix(StatDef ___stat, Thing thing, ref int cacheStaleAfterTicks)
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || ___stat == null)
				return;

			// Mental break threshold is cacheable in vanilla already; only the interval moves, so its
			// guard is the vanilla 5 rather than the "caller passed none" sentinel.
			if (___stat == StatDefOf.MentalBreakThreshold)
			{
				if (cacheStaleAfterTicks != VanillaMentalBreakInterval ||
					!settings.OptMentalBreakThresholdStatCache.Enabled)
					return;
				if (!IsSpawnedPawn(thing))
					return;

				cacheStaleAfterTicks = MentalBreakInterval;
				return;
			}

			// Every other case only fills in an interval the caller left unset.
			if (cacheStaleAfterTicks != -1 || !IsSpawnedPawn(thing))
				return;

			if (___stat == StatDefOf.MoveSpeed)
			{
				if (!settings.OptMoveSpeedStatCache.Enabled)
					return;

				// StatPart_RevenantSpeed derives its factor from TicksGame - lastBecameVisibleTick, so a
				// cached value would lag the visibility curve.
				var pawn = (Pawn)thing;
				if (ModsConfig.AnomalyActive && pawn.kindDef == PawnKindDefOf.Revenant)
					return;

				cacheStaleAfterTicks = DefaultInterval;
				return;
			}

			if (___stat == StatDefOf.ImmunityGainSpeed)
			{
				if (settings.OptImmunityStatCache.Enabled)
					cacheStaleAfterTicks = DefaultInterval;
				return;
			}

			if (___stat == StatDefOf.GlobalLearningFactor && settings.OptLearningStatCache.Enabled)
				cacheStaleAfterTicks = DefaultInterval;
		}

		private static bool IsSpawnedPawn(Thing thing)
		{
			return thing is Pawn pawn && pawn.Spawned;
		}
	}
}
