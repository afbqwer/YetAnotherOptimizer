using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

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
	/// <seealso cref="RimWorld_StatWorker_GetValue_MoveSpeedFastPath"/>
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
		/// One second window for the work-speed stats. They change only with skills, capacities,
		/// traits, genes, gear, ideology state and ground glow, and every consumer of them is a
		/// per-tick work increment, so a change can take up to one second to affect the work rate.
		/// </summary>
		/// <remarks>
		/// The window is not longer than this because <c>StatPart_Glow</c> rides on
		/// <see cref="RimWorld.StatDefOf.WorkSpeedGlobal"/>: walking into shade or turning a lamp on
		/// is a step change, and one second is the point where a player can still read the work rate
		/// moving as the light changes.
		/// </remarks>
		private const int WorkSpeedInterval = 60;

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

		/// <summary>
		/// MaxNutrition, PainShockThreshold and EnergyShieldEnergyMax. None of them is cacheable in
		/// vanilla; the matching XML patch turns that on, and without it these intervals are ignored.
		/// </summary>
		/// <remarks>
		/// All three are read on a schedule a player can only perceive through a bar or a downed
		/// state, and all three move only with race, genes, traits, hediffs, or the apparel carrying
		/// them. Two seconds is well under the time any of those takes to matter: a growing animal's
		/// stomach bar, a gene that renegotiates the pain-shock threshold, or a shield belt whose
		/// energy is clamped against its maximum on every comp tick.
		/// </remarks>
		private const int PawnStatInterval = 120;

		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null)
				return false;

			return settings.OptImmunityStatCache.Enabled ||
				   settings.OptLearningStatCache.Enabled ||
				   settings.OptMentalBreakThresholdStatCache.Enabled ||
				   settings.OptWorkSpeedStatCache.Enabled ||
				   settings.OptStatCache.Enabled;
		}

		/// <remarks>
		/// <para>
		/// This prefix only fills in an interval the caller left unset; it never skips the original
		/// body.
		/// </para>
		/// <para>
		/// It runs at <see cref="Priority.First"/> so the interval acts as a default: a foreign prefix
		/// that deliberately overwrites the argument still runs after it and wins. Running last would
		/// silently override another mod's choice.
		/// </para>
		/// </remarks>
		[HarmonyPriority(Priority.First)]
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
					!settings.OptMentalBreakThresholdStatCache._applied)
					return;
				if (!IsSpawnedPawn(thing))
					return;

				cacheStaleAfterTicks = MentalBreakInterval;
				return;
			}

			// MaxNutrition is asked for with an explicit interval by both of its callers (15 from
			// Need_Food.MaxLevel, 0 from Pawn_NeedsTracker.SetInitialLevels), so it has to be caught
			// before the "caller passed none" test below. The need clears its own entry in
			// SetInitialLevel, which is the only point where the value can jump.
			if (___stat == StatDefOf.MaxNutrition)
			{
				if (!settings.OptStatCache._applied || !IsSpawnedPawn(thing))
					return;

				cacheStaleAfterTicks = PawnStatInterval;
				return;
			}

			// EnergyShieldEnergyMax is asked for by the apparel that carries the shield, not by a
			// pawn, so it cannot use the spawned-pawn gate. CompShield.CompTick clamps the shield
			// energy against it every tick, and the value only moves with the item's quality.
			if (___stat == StatDefOf.EnergyShieldEnergyMax)
			{
				if (!settings.OptStatCache._applied || thing == null)
					return;

				cacheStaleAfterTicks = PawnStatInterval;
				return;
			}

			// Every other case only fills in an interval the caller left unset.
			if (cacheStaleAfterTicks != -1 || !IsSpawnedPawn(thing))
				return;

			if (___stat == StatDefOf.PainShockThreshold)
			{
				if (settings.OptStatCache._applied)
					cacheStaleAfterTicks = PawnStatInterval;
				return;
			}

			// MoveSpeed is not handled here any more. Vanilla's temporary cache stores the finalized
			// value, so any interval long enough to hit would also freeze StatPart_Glow; the stat is
			// served by RimWorld_StatWorker_GetValue_MoveSpeedFastPath instead, which caches only the
			// position-independent accumulator and re-runs the parts every call.

			if (___stat == StatDefOf.ImmunityGainSpeed)
			{
				if (settings.OptImmunityStatCache._applied)
					cacheStaleAfterTicks = ImmunityInterval;
				return;
			}

			if (___stat == StatDefOf.GlobalLearningFactor && settings.OptLearningStatCache._applied)
				cacheStaleAfterTicks = LearningInterval;

			// Read once: both work-speed branches test the same option, and the second branch used to pay
			// a second full Enabled evaluation.
			var workSpeedCached = settings.OptWorkSpeedStatCache._applied;

			// Research, plant work and bills evaluate these stats on every interval tick. Global
			// work speed also appears as a factor inside the recipe-specific speed stats, so caching
			// it removes that nested evaluation without touching the outer recipe stat.
			if (workSpeedCached &&
				(___stat == StatDefOf.ResearchSpeed ||
				 ___stat == StatDefOf.PlantWorkSpeed ||
				 ___stat == StatDefOf.WorkSpeedGlobal))
			{
				cacheStaleAfterTicks = WorkSpeedInterval;
			}

			// Everything else that is work-speed by shape rather than by name: the rest of the
			// PawnWork category (ConstructionSpeed, MiningSpeed, GeneralLaborSpeed, ...), the
			// recipe-specific stats that factor in WorkSpeedGlobal, and any stat a mod adds to
			// either group. The three names above stay hard-coded so a classifier miss cannot
			// regress the original three, and EnsureCacheable is what makes the interval take
			// effect at all — vanilla marks none of these cacheable.
			if (workSpeedCached &&
				WorkSpeedStatClassifier.IsWorkSpeedStat(___stat))
			{
				WorkSpeedStatClassifier.EnsureCacheable(___stat);
				cacheStaleAfterTicks = WorkSpeedInterval;
			}
		}

		private static bool IsSpawnedPawn(Thing thing)
		{
			return thing is Pawn pawn && pawn.Spawned;
		}
	}
}
