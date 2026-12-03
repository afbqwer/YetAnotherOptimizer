using HarmonyLib;
using RimWorld;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Supplies the temporary-stat-cache interval for the stats whose vanilla call sites pass an
	/// interval that is too short (or no interval at all).
	/// </summary>
	/// <remarks>
	/// <para>
	/// These used to be separate patch classes on the same method, so every
	/// <see cref="StatWorker.GetValue"/> call paid one Harmony wrapper and one option lookup per
	/// stat. The dispatch below is a handful of reference comparisons, and the stat references are
	/// mutually exclusive, so one prefix does exactly the same work as the separate classes did.
	/// </para>
	/// <para>
	/// Each option is still checked per call: the patch installs when any option is on, and the
	/// options can be toggled without a restart.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMoveSpeedStatCache"/>
	/// <seealso cref="YaOptSettings.OptImmunityStatCache"/>
	/// <seealso cref="YaOptSettings.OptLearningStatCache"/>
	/// <seealso cref="YaOptSettings.OptMentalBreakThresholdStatCache"/>
	/// <seealso cref="YaOptSettings.OptWorkSpeedStatCache"/>
	/// <seealso cref="Xml.PatchOperationSettingGate"/>
	[HarmonyPatch(typeof(StatWorker))]
	[HarmonyPatch(nameof(StatWorker.GetValue), typeof(Thing), typeof(bool), typeof(int))]
	internal static class RimWorld_StatWorker_GetValue_IntervalCache
	{
		/// <summary>
		/// Short enough that a mid-walk leg break (Moving capacity drop) shows up within a third of a
		/// second. MoveSpeed is the only stat that uses this window.
		/// </summary>
		private const int MoveSpeedInterval = 20;

		/// <summary>
		/// One half-second window for the work-speed stats. They change only with skills,
		/// capacities, traits, genes, gear and ideology state, so a skill level-up or equipment
		/// change takes at most 30 ticks to affect the work rate.
		/// </summary>
		private const int WorkSpeedInterval = 30;

		/// <summary>
		/// ImmunityGainSpeed depends on food, rest, bed, resting and age; one second of staleness
		/// keeps the health-interval scan cheap without noticeably delaying immunity gain.
		/// </summary>
		private const int ImmunityInterval = 60;

		/// <summary>
		/// GlobalLearningFactor only changes with genes, hediffs, traits, apparel, equipment or ideo
		/// state. The colonist bar reads mental-break thresholds every frame while both stats change
		/// rarely, so two seconds of staleness is invisible in that UI.
		/// </summary>
		private const int LearningInterval = 120;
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
				   settings.OptMentalBreakThresholdStatCache.Enabled ||
				   settings.OptWorkSpeedStatCache.Enabled;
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

				cacheStaleAfterTicks = MoveSpeedInterval;
				return;
			}

			if (___stat == StatDefOf.ImmunityGainSpeed)
			{
				if (settings.OptImmunityStatCache.Enabled)
					cacheStaleAfterTicks = ImmunityInterval;
				return;
			}

			if (___stat == StatDefOf.GlobalLearningFactor && settings.OptLearningStatCache.Enabled)
				cacheStaleAfterTicks = LearningInterval;

			// Research, plant work and bills evaluate these stats on every interval tick. Global
			// work speed also appears as a factor inside the recipe-specific speed stats, so caching
			// it removes that nested evaluation without touching the outer recipe stat.
			if (settings.OptWorkSpeedStatCache.Enabled &&
				(___stat == StatDefOf.ResearchSpeed ||
				 ___stat == StatDefOf.PlantWorkSpeed ||
				 ___stat == StatDefOf.WorkSpeedGlobal))
			{
				cacheStaleAfterTicks = WorkSpeedInterval;
			}
		}

		private static bool IsSpawnedPawn(Thing thing)
		{
			return thing is Pawn pawn && pawn.Spawned;
		}
	}
}
