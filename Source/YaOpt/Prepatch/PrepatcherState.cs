using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using Waylith.Injection;

namespace YaOpt.Prepatch
{
	/// <summary>
	/// Runtime gates for IL rewritten by the built-in Prepatcher.
	/// </summary>
	/// <remarks>
	/// Free patches run before mod settings are loaded, so the rewritten methods always check
	/// these flags. Refresh runs after settings are available and only enables a path when both
	/// its free patch and its injected field accessors were installed successfully.
	/// </remarks>
	internal static class PrepatcherState
	{
		internal static bool ListerPatched;
		internal static bool ImmunityPatched;
		internal static bool RefuelPatched;

		/// <summary>Set when the social opinion entry guards were prepended at load time.</summary>
		internal static bool SocialOpinionPatched;

		/// <summary>Set when <c>ThoughtHandler.TotalMoodOffset</c> was replaced at load time.</summary>
		internal static bool MoodTotalOffsetPatched;

		/// <summary>
		/// Set when the lover thought getter and its worker state method were replaced at load time.
		/// </summary>
		internal static bool LoverOpinionPatched;

		/// <summary>Set when the four ThingWithComps tick walks were replaced at load time.</summary>
		internal static bool ThingCompTickPatched;

		/// <summary>Set when both HediffWithComps post-tick walks were replaced at load time.</summary>
		internal static bool HediffCompTickPatched;

		/// <summary>
		/// Set when the <c>HealthTick</c> replacement and the <c>HealthTickInterval</c> inserted branch
		/// were installed at load time.
		/// </summary>
		internal static bool HealthTickFastPatched;

		/// <summary>Set when <c>Ideo.IdeoTick</c> was replaced at load time.</summary>
		internal static bool IdeoTickPatched;

		/// <summary>Set when <c>IdeoManager.IdeoManagerTick</c> was replaced at load time.</summary>
		internal static bool IdeoManagerTickPatched;

		/// <summary>
		/// True when the <c>IdeoManagerTick</c> replacement may skip ideoligions with no pawn spawned on
		/// any map. Fixed after startup; the replacement reads it on every world tick.
		/// </summary>
		internal static bool IdeoLocalHolderActive;

		/// <summary>Set when the two <c>WorldObject</c> tick walks were replaced at load time.</summary>
		internal static bool WorldObjectCompTickPatched;

		/// <summary>Set when the <c>WorldObject.UpdateRateTicks</c> getter was replaced at load time.</summary>
		internal static bool WorldObjectPeriodPatched;

		/// <summary>
		/// True when the precept tick stamp is injected and the publicized precept list works. The tick
		/// helper checks this on every call, because a failed injection would throw in the accessor.
		/// </summary>
		internal static bool IdeoTickUsable;

		/// <summary>
		/// True when a foreign patch or a changed vanilla body prevents the precept fast path. Fixed after
		/// startup, but tracked separately from the option so re-enabling it cannot bypass the conflict.
		/// </summary>
		internal static bool IdeoTickConflict;

		/// <summary>
		/// True when the per-ritual plan field is injected and its trigger-list version accessor works.
		/// The ritual skip probes this once because an uninjected accessor would throw in the tick loop.
		/// </summary>
		internal static bool PreceptRitualSkipUsable;

		/// <summary>
		/// True when a provably inert <c>Precept_Ritual.Tick</c> may be skipped. Fixed after startup; the
		/// player's switch is still read on every tick through <see cref="PreceptTickCache.CanRun"/>, as
		/// the <c>Applied</c> field rather than the <c>Enabled</c> property.
		/// </summary>
		internal static bool PreceptRitualSkipActive;

		/// <summary>
		/// True when a foreign patch touches <c>Precept_Ritual.Tick</c>, so the whole-body skip is
		/// disabled while the base precept skip stays active.
		/// </summary>
		internal static bool PreceptRitualTickPatched;

		/// <summary>
		/// True when a foreign patch touches the empty <c>RitualObligationTrigger.Tick</c>. Triggers that
		/// do not declare their own override are then treated as tickable.
		/// </summary>
		internal static bool BaseTriggerTickPatched;

		/// <summary>
		/// True when a foreign patch touches <c>RitualObligationTrigger_Date.Tick</c>. Date triggers are
		/// then treated as tickable because the patch may do more than add an obligation.
		/// </summary>
		internal static bool DateTriggerTickPatched;

		/// <summary>
		/// True when <c>Precept.Tick</c> is no longer an unpatched empty body. <c>Precept_Ritual.Tick</c>
		/// calls it first, so the ritual skip is disabled independently of the base-precept filter.
		/// </summary>
		internal static bool BasePreceptTickPatched;

		/// <summary>
		/// True when the world-object comp skip may run. Mirrors
		/// <see cref="WorldObjectCompTickGate.Active"/> for warnings; the replacement reads the gate directly.
		/// </summary>
		internal static bool WorldObjectCompTickActive;

		/// <summary>
		/// True when the phase-bucket world-object loop may run. Mirrors
		/// <see cref="WorldObjectTickScheduler.Active"/>, which the holder prefix reads.
		/// </summary>
		internal static bool WorldObjectTickBucketActive;

		/// <summary>
		/// Set when <c>RegionAndRoomQuery.RegionAt</c> and <c>RegionGrid.GetValidRegionAt</c> were
		/// replaced at load time. One flag covers both because they are one option: the fast path in
		/// <c>RegionAt</c> reads the grid directly and no longer calls <c>GetValidRegionAt</c>.
		/// </summary>
		internal static bool RegionQueryPatched;

		internal static bool ListerBuildingsActive;
		internal static bool ImmunityActive;
		internal static bool RefuelCandidatesActive;

		/// <summary>
		/// True when both social opinion guards (<c>TotalOpinionOffset</c> and
		/// <c>TryCreateSocialThought</c>) may take the fast path. They share one flag because they are
		/// one option: the first removes the duplicate group scan, the second the duplicate state query.
		/// </summary>
		internal static bool SocialOpinionActive;

		/// <summary>
		/// True when the mood total-offset one-pass path may run. The replacement body is permanent;
		/// this gate only chooses between the fast path and the vanilla-equivalent fallback.
		/// </summary>
		internal static bool MoodTotalOffsetActive;

		/// <summary>
		/// True when the lover-opinion reuse path may run. The replacement body is permanent; this gate
		/// only chooses between the reuse path and the vanilla-equivalent fallback.
		/// </summary>
		internal static bool LoverOpinionActive;

		/// <summary>
		/// True when the packed invisibility field is injected and the vanilla members the cache
		/// depends on were resolved. Every invisibility patch checks this in <c>Prepare</c>, because
		/// calling an uninjected <c>extern</c> accessor would throw at runtime.
		/// </summary>
		internal static bool InvisibilityActive;

		internal static bool ShamblerActive;

		/// <summary>
		/// Set when the <c>Pawn.IsShambler</c> getter body was replaced at load time. The replacement
		/// keeps the vanilla hediff scan as its fallback, so only the flag and the injected field decide
		/// whether the cached answer is used.
		/// </summary>
		internal static bool ShamblerPatched;

		/// <summary>
		/// Set when both <c>WorkGiverDef.Worker</c> and <c>IncidentDef.Worker</c> bodies were replaced at
		/// load time. There is no setting for this tolerance shim, so the flag is the whole gate.
		/// </summary>
		internal static bool DefWorkerValidationPatched;

		/// <summary>
		/// True when the <c>PawnRenderNodeProperties.Worker</c> getter body was replaced at load time AND
		/// the option is enabled. The replacement body falls back to the vanilla <c>GenWorker.Get</c> call
		/// when this is false, which also covers the case where the load-time replacement did not run.
		/// </summary>
		internal static bool PawnRenderNodeWorkerActive;

		/// <summary>
		/// Set when the <c>PawnRenderNodeProperties.Worker</c> getter body was replaced at load time with
		/// the cached <c>workerInt</c> field lookup.
		/// </summary>
		internal static bool PawnRenderNodeWorkerPatched;

		/// <summary>Set when the audit-plus-scan guard was prepended to <c>VerbTracker.VerbsTick</c> at load time.</summary>
		internal static bool VerbTickSkipPatched;

		/// <summary>Set when the <c>Thing.Spawned</c> getter body was replaced at load time.</summary>
		internal static bool ThingSpawnedPatched;

		/// <summary>
		/// Set when the <c>JobDriver.CurToil</c> and <c>JobDriver.HaveCurToil</c> getter bodies were
		/// replaced at load time.
		/// </summary>
		internal static bool JobDriverCurToilPatched;

		/// <summary>Set when the <c>GenTicks.IsTickInterval</c> body was replaced at load time.</summary>
		internal static bool TickIntervalPatched;

		/// <summary>
		/// Set when the counter chain was pointed at <see cref="TickCache"/> at load time: the
		/// <c>Current.set_Game</c> replacement, the <c>TickManager.ExposeData</c> publish appended to its
		/// returns, the three non-thing <c>Gen.HashOffsetTicks</c> overloads and the single-argument
		/// <c>GenTicks.IsTickInterval</c>. The thing overload is covered by
		/// <see cref="ThingPhasePatched"/> but reads the same cache, so without this flag every one of those
		/// bodies falls back to <c>GenTicks.TicksGame</c> inside the cache: correct, just not faster.
		/// </summary>
		/// <remarks>
		/// The flag records that this assembly built the replaces and reached the marker; it cannot see the stage
		/// after that, where PrepatcherCompat rebuilds each body and may still refuse one on its own while
		/// keeping its siblings. A body dropped there is reported here as installed, and only shows up in
		/// Player.log as a <c>[PrepatcherCompat] ... Not applied</c> line naming the method and its owner. That
		/// gap is why <see cref="TickCache"/> revalidates itself once per tick instead of trusting the flag.
		/// </remarks>
		internal static bool TickCachePatched;

		/// <summary>
		/// Set when both thing-phase extension bodies were replaced at load time. It says nothing about the
		/// <c>Thing.DoTick</c> countdown, which is an ordinary Harmony transpiler over a different target and
		/// has its own flag in <see cref="ThingTickDueApplied"/>.
		/// </summary>
		internal static bool ThingPhasePatched;

		/// <summary>
		/// Set by the <c>Thing.DoTick</c> transpiler for the pass that actually rewrote the condition; cleared
		/// at the start of every pass. The load-time replacements can be in place while this is false, so the
		/// audit reports the half that is missing instead of calling the option active.
		/// </summary>
		internal static bool ThingTickDueApplied;

		/// <summary>Set when the world-pawn shortcuts were prepended at load time.</summary>
		internal static bool WorldPawnFastPatched;

		/// <summary>Set when both <c>Pawn_GeneTracker</c> tick gates were prepended at load time.</summary>
		internal static bool GeneTickPatched;

		/// <summary>
		/// True when the prepended <c>IsWorldPawn</c> and <c>Pawn.Suspended</c> shortcuts are armed. Mirrored
		/// into <see cref="WorldPawnFast.Active"/> because Assembly-CSharp reads that field directly.
		/// </summary>
		internal static bool WorldPawnFastActive;

		/// <summary>
		/// True when the injected gene plan stamp and <c>List._version</c> access are usable. The public
		/// per-phase gates on <see cref="GeneTickSkip"/> are derived from this and the conflict check.
		/// </summary>
		internal static bool GeneTickActive;

		/// <summary>True when the prepended <c>VerbTracker.VerbsTick</c> guard can take the audit-plus-scan path.</summary>
		internal static bool VerbTickSkipActive;

		/// <summary>
		/// True when a tracker whose verbs are all vanilla melee drops the walk instead of scanning it.
		/// Requires <see cref="VerbTickSkipActive"/>, since the walk it skips only exists once the guard
		/// is prepended. <see cref="AllMeleeVerbGate"/> reads this once.
		/// </summary>
		internal static bool AllMeleeVerbSkipActive;

		/// <summary>
		/// True when the worker getters answer from the replacement bodies. Off means the replacements
		/// run the vanilla path, which is what a missing patch has to do as well.
		/// </summary>
		internal static bool DefWorkerValidationActive;

		/// <summary>
		/// True when the per-driver toil guard field is injected. The guard patch checks this in
		/// <c>Prepare</c>, because calling an uninjected <c>extern</c> accessor would throw.
		/// </summary>
		internal static bool ToilGuardActive;

		/// <summary>
		/// True when the per-hediff-set sleep cache field is injected and the option is enabled. The
		/// sleep patches check this in <c>Prepare</c>, because calling an uninjected <c>extern</c>
		/// accessor would throw.
		/// </summary>
		internal static bool SleepWakeActive;

		/// <summary>
		/// True when the per-hediff-set missing-part index field is injected and the option is enabled.
		/// The body-part patches check this in <c>Prepare</c>, because calling an uninjected
		/// <c>extern</c> accessor would throw.
		/// </summary>
		internal static bool MissingPartsActive;

		/// <summary>
		/// True when the per-<see cref="HediffDef"/> stage table was injected and the binary-search option is
		/// enabled. The table is built after defs load; until then every read falls back to the vanilla scan.
		/// </summary>
		internal static bool StageSeverityActive;

		/// <summary>
		/// True when the per-driver condition cadence field is injected and the option is enabled. The
		/// cadence patches check this in <c>Prepare</c>, because calling an uninjected <c>extern</c>
		/// accessor would throw.
		/// </summary>
		internal static bool DriverConditionCadenceActive;

		/// <summary>
		/// True when the per-bed rest effectiveness field is injected and the option is enabled. The
		/// bed effects patch checks this in <c>Prepare</c>, because calling an uninjected
		/// <c>extern</c> accessor would throw.
		/// </summary>
		internal static bool BedRestStatActive;

		/// <summary>
		/// True when the per-node material preparation stamp was injected. The render patches check
		/// this in <c>Prepare</c> because calling an uninjected <c>extern</c> accessor would throw.
		/// </summary>
		internal static bool PreparedMaterialActive;

		/// <summary>
		/// True when the per-tree corpse render cache field was injected.
		/// </summary>
		internal static bool CorpseRenderActive;

		/// <summary>
		/// True when the per-thing plan stamp is injected and the raw comp list accessors work. Every tick
		/// prefix checks this, because calling an uninjected <c>extern</c> accessor would throw.
		/// </summary>
		internal static bool ThingCompTickActive;

		/// <summary>
		/// True when the per-hediff plan stamp is injected and <c>List._version</c> access works. Every
		/// hediff post-tick prefix checks this, because calling an uninjected <c>extern</c> accessor would
		/// throw.
		/// </summary>
		internal static bool HediffCompTickActive;

		/// <summary>
		/// True when both region lookup bodies were replaced and the option is enabled. The
		/// replacement is permanent, so this only opens the fast path; otherwise it runs the vanilla
		/// logic.
		/// </summary>
		internal static bool RegionQueryFastActive;

		/// <summary>
		/// Set when the region grid receives its maintained clean hint: the dirty writers and the
		/// rebuild-exit recompute were installed. The hint field itself is checked separately, because
		/// an uninjected accessor throws.
		/// </summary>
		internal static bool RegionCleanHintPatched;

		private static bool _warnedToilGuardInactive;

		private static bool _warnedSleepWakeInactive;

		private static bool _warnedMissingPartsInactive;

		private static bool _warnedStageSeverityInactive;

		private static bool _warnedDriverConditionCadenceInactive;
		private static bool _loggedDriverConditionCadence;

		private static bool _warnedBedRestStatInactive;

		private static bool _warnedPreparedMaterialInactive;

		private static bool _warnedCorpseRenderInactive;

		private static bool _warnedPawnRenderNodeWorkerInactive;

		private static string _preparedMaterialSkipNote;

		private static string _pawnRenderNodeWorkerSkipNote;

		private static bool _warnedShamblerInactive;

		private static bool _warnedThingCompTickInactive;

		private static bool _warnedHediffCompTickInactive;

		private static bool _warnedVerbTickSkipInactive;

		private static bool _warnedAllMeleeVerbSkipInactive;

		private static bool _warnedThingSpawnedInactive;

		private static bool _warnedCurToilInactive;

		private static bool _warnedTickIntervalInactive;

		private static bool _warnedThingPhaseInactive;

		private static bool _warnedThingTickDueInactive;

		private static bool _warnedTickCacheInactive;

		private static bool _warnedRegionQueryInactive;

		private static bool _warnedWorldPawnFastInactive;

		private static bool _warnedGeneTickInactive;

		private static bool _warnedIdeoTickInactive;

		private static string _lastRitualSkipReason = string.Empty;

		private static string _lastIdeoTickPeers = string.Empty;

		private static bool _warnedIdeoLocalHolderInactive;

		private static bool _warnedWorldObjectTickInactive;

		private static bool _warnedWorldObjectTickBucketInactive;

		private static bool _warnedMoodTotalOffsetInactive;

		private static bool _warnedLoverOpinionInactive;

		private static bool _warnedSocialOpinionInactive;

		private static bool _warnedSocialOpinionUnresolved;

		private static MethodInfo _detectedMoodRimTalkPostfix;

		internal static void MarkListerPatched()
		{
			ListerPatched = true;
		}

		internal static void MarkImmunityPatched()
		{
			ImmunityPatched = true;
		}

		internal static void MarkRefuelPatched()
		{
			RefuelPatched = true;
		}

		internal static void MarkSocialOpinionPatched()
		{
			SocialOpinionPatched = true;
		}

		internal static void MarkMoodTotalOffsetPatched()
		{
			MoodTotalOffsetPatched = true;
		}

		internal static void MarkLoverOpinionPatched()
		{
			LoverOpinionPatched = true;
		}

		internal static void MarkThingCompTickPatched()
		{
			ThingCompTickPatched = true;
		}

		internal static void MarkHediffCompTickPatched()
		{
			HediffCompTickPatched = true;
		}

		internal static void MarkHealthTickFastPatched()
		{
			HealthTickFastPatched = true;
		}

		/// <summary>
		/// Members referenced by the <c>HealthTickInterval</c> hediff loop and sweep that the fast path
		/// jumps over, recorded at load time as <c>Type::Member</c> keys. A foreign transpiler that does
		/// not reference any of them edits only code the fast path still runs after <c>DoneContinue</c>,
		/// so it is not a conflict.
		/// </summary>
		private static HashSet<string> _healthIntervalSkippedMembers;

		internal static void SetHealthIntervalSkippedMembers(HashSet<string> members)
		{
			_healthIntervalSkippedMembers = members;
		}

		internal static HashSet<string> HealthIntervalSkippedMembers => _healthIntervalSkippedMembers;

		internal static void MarkRegionQueryPatched()
		{
			RegionQueryPatched = true;
		}

		internal static void MarkRegionCleanHintPatched()
		{
			RegionCleanHintPatched = true;
		}

		internal static void MarkShamblerPatched()
		{
			ShamblerPatched = true;
		}

		internal static void MarkDefWorkerValidationPatched()
		{
			DefWorkerValidationPatched = true;
		}

		internal static void MarkPawnRenderNodeWorkerPatched()
		{
			PawnRenderNodeWorkerPatched = true;
		}

		internal static void MarkVerbTickSkipPatched()
		{
			VerbTickSkipPatched = true;
		}

		internal static void MarkThingSpawnedPatched()
		{
			ThingSpawnedPatched = true;
		}

		internal static void MarkJobDriverCurToilPatched()
		{
			JobDriverCurToilPatched = true;
		}

		internal static void MarkTickIntervalPatched()
		{
			TickIntervalPatched = true;
		}

		internal static void MarkTickCachePatched()
		{
			TickCachePatched = true;
		}

		internal static void MarkThingPhasePatched()
		{
			ThingPhasePatched = true;
		}

		internal static void MarkWorldPawnFastPatched()
		{
			WorldPawnFastPatched = true;
		}

		internal static void MarkGeneTickPatched()
		{
			GeneTickPatched = true;
		}

		internal static void MarkIdeoTickPatched()
		{
			IdeoTickPatched = true;
		}

		internal static void MarkIdeoManagerTickPatched()
		{
			IdeoManagerTickPatched = true;
		}

		internal static void MarkWorldObjectCompTickPatched()
		{
			WorldObjectCompTickPatched = true;
		}

		internal static void MarkWorldObjectPeriodPatched()
		{
			WorldObjectPeriodPatched = true;
		}

		internal static void Refresh()
		{
			// Not a setting: the tolerance shim is either installed at load time or it is not.
			DefWorkerValidationActive = DefWorkerValidationPatched;

			var settings = YaOptMod.Instance?.Settings;
			if (settings == null)
			{
				PawnRenderNodeWorkerActive = false;
				ListerBuildingsActive = false;
				ImmunityActive = false;
				RefuelCandidatesActive = false;
				SocialOpinionActive = false;
				MoodTotalOffsetActive = false;
				LoverOpinionActive = false;
				InvisibilityActive = false;
				ShamblerActive = false;
				ToilGuardActive = false;
				SleepWakeActive = false;
				MissingPartsActive = false;
				StageSeverityActive = false;
				DriverConditionCadenceActive = false;
				BedRestStatActive = false;
				PreparedMaterialActive = false;
				CorpseRenderActive = false;
				ThingCompTickActive = false;
				HediffCompTickActive = false;
				RegionQueryFastActive = false;
				RegionQueryFast.HintActive = false;
				VerbTickSkipActive = false;
				AllMeleeVerbSkipActive = false;
				WorldPawnFastActive = false;
				WorldPawnFast.Active = false;
				GeneTickActive = false;
				IdeoTickUsable = false;
				IdeoTickConflict = false;
				IdeoLocalHolderActive = false;
				PreceptRitualSkipUsable = false;
				PreceptRitualSkipActive = false;
				PreceptRitualTickPatched = false;
				BaseTriggerTickPatched = false;
				DateTriggerTickPatched = false;
				BasePreceptTickPatched = false;
				WorldObjectCompTickActive = false;
				WorldObjectTickBucketActive = false;
				WorldObjectTickScheduler.Active = false;
				WorldObjectTickScheduler.Forget();
				WorldObjectTickScheduler.RefreshInterval();
				return;
			}

			// The replaced UpdateRateTicks getter reads the scheduler's field rather than the settings, so the
			// period has to be settled here as well as on every rebuild: the slow-tick option changes the phase
			// whether or not the ring is the thing running it.
			WorldObjectTickScheduler.RefreshInterval();

			PawnRenderNodeWorkerActive = PawnRenderNodeWorkerPatched && settings.OptPRNRWorker.Enabled;
			if (settings.OptPRNRWorker.Enabled && !PawnRenderNodeWorkerPatched && !_warnedPawnRenderNodeWorkerInactive)
			{
				_warnedPawnRenderNodeWorkerInactive = true;
				YaOptMod.Warning("The PawnRenderNodeProperties.Worker cache is enabled but its load-time body replacement was not installed; vanilla behavior stays in place.");
			}
			RuntimeSkipNote.Apply(settings.OptPRNRWorker, PawnRenderNodeWorkerActive,
				ref _pawnRenderNodeWorkerSkipNote,
				"The PawnRenderNodeProperties.Worker getter body replacement could not be installed; vanilla behavior kept this session.");

			ListerBuildingsActive = ListerPatched &&
				HasInjectedAccessorField(nameof(PrepatcherFields.Lister), typeof(ListerBuildings)) &&
				HasInjectedField(typeof(ListerBuildings), typeof(ListerBuildingsCache.State)) &&
				settings.OptListerBuildingsCache.Enabled;
			ImmunityActive = ImmunityPatched &&
				HasInjectedAccessorField(nameof(PrepatcherFields.Immunity), typeof(ImmunityHandler)) &&
				HasInjectedField(typeof(ImmunityHandler), typeof(ImmunityCache.State)) &&
				settings.OptImmunityCache.Enabled &&
				CollectionVersion.ResolveList();
			RefuelCandidatesActive = RefuelPatched &&
				HasInjectedAccessorField(nameof(PrepatcherFields.RefuelCandidates), typeof(Map)) &&
				HasInjectedField(typeof(Map), typeof(RefuelWorkCandidates.State)) &&
				settings.OptRefuelSearchCache.Enabled;

			// The social opinion fast path bypasses the social grouping/worker methods listed below, so a
			// foreign prefix, postfix or transpiler on one of them would be skipped entirely. On the two
			// entry methods only a transpiler is incompatible: foreign prefixes and postfixes still wrap
			// the prepended guard and the original body.
			var opinionEntryMethod = AccessTools.Method(typeof(ThoughtHandler),
				nameof(ThoughtHandler.TotalOpinionOffset), new[] { typeof(Pawn) });
			var socialEntryMethod = AccessTools.Method(typeof(SituationalThoughtHandler),
				"TryCreateSocialThought", new[] { typeof(ThoughtDef), typeof(Pawn) });
			var socialConflicts = new List<string>(6);
			PatchConflictGuard.CollectForeignTranspilers(opinionEntryMethod, socialConflicts);
			PatchConflictGuard.CollectForeignTranspilers(socialEntryMethod, socialConflicts);
			CollectBypassedSocialOpinionConflicts(socialConflicts, out var socialUnresolvedReason);
			if (socialConflicts.Count != 0)
			{
				CompatibilityDefines.PatchConflict(
					nameof(YaOptSettings.OptSocialOpinionFastPath), socialConflicts);
			}
			else
			{
				// No foreign patch on the entry point or a bypassed grouping/worker method any more. A
				// marker recorded by an earlier pass no longer describes what is installed now, so drop it.
				CompatibilityDefines.ClearPatchConflict(
					nameof(YaOptSettings.OptSocialOpinionFastPath));
			}

			SocialOpinionActive = SocialOpinionPatched &&
				settings.OptSocialOpinionFastPath.Enabled &&
				socialConflicts.Count == 0 &&
				string.IsNullOrEmpty(socialUnresolvedReason);

			// Recomputed on every refresh so the row clears once the path recovers. A ban placed by the
			// compatibility detector keeps its own reason; when the player has switched the option off
			// there is nothing to report.
			string socialBanReason;
			CompatibilityDefines.CachedBannedBy.TryGetValue(
				nameof(YaOptSettings.OptSocialOpinionFastPath), out socialBanReason);
			var socialOption = settings.OptSocialOpinionFastPath;
			var socialReason = !string.IsNullOrEmpty(socialBanReason)
				? socialBanReason
				: !socialOption.Enabled || SocialOpinionActive
					? string.Empty
					: DescribeSocialOpinionInactive(socialUnresolvedReason);
			if (socialOption.RuntimeSkipReason != socialReason)
			{
				socialOption.RuntimeSkipReason = socialReason;
				YaOptGlobal.InvalidateMarkers();
			}
			if (socialOption.Enabled && !SocialOpinionActive &&
				!_warnedSocialOpinionInactive)
			{
				_warnedSocialOpinionInactive = true;
				YaOptMod.Warning("Social opinion fast path is inactive: " + socialReason +
					"; the vanilla thought pipeline stays in place.");
			}

			// The mood fast path bypasses GetDistinctMoodThoughtGroups, GetMoodThoughts and
			// MoodOffsetOfGroup, so a foreign prefix, postfix or transpiler on those grouping methods
			// would be skipped entirely. On TotalMoodOffset itself only a transpiler is incompatible:
			// foreign prefixes and postfixes still wrap the replacement body the way they wrapped the
			// original.
			var moodTotalMethod = AccessTools.Method(typeof(ThoughtHandler),
				nameof(ThoughtHandler.TotalMoodOffset));
			var moodConflicts = new List<string>(4);
			_detectedMoodRimTalkPostfix = null;
			PatchConflictGuard.CollectForeignTranspilers(moodTotalMethod, moodConflicts);
			CollectBypassedMoodConflicts(moodConflicts);
			if (_detectedMoodRimTalkPostfix != null)
			{
				if (!MoodTotalOffsetHelper.SetRimTalkPostfix(_detectedMoodRimTalkPostfix))
				{
					moodConflicts.Add("cj.rimtalk: PatchThoughtHandlerGetDistinctMoodThoughtGroups.Postfix " +
						"(postfix) → ThoughtHandler.GetDistinctMoodThoughtGroups (replay hook could not be bound)");
				}
			}
			else
			{
				MoodTotalOffsetHelper.SetRimTalkPostfix(null);
			}
			if (moodConflicts.Count != 0)
			{
				CompatibilityDefines.PatchConflict(
					nameof(YaOptSettings.OptMoodTotalOffsetFastPath), moodConflicts);
			}
			else
			{
				// No foreign patch on the entry point or a bypassed grouping method any more. A marker
				// recorded by an earlier pass no longer describes what is installed now, so drop it.
				CompatibilityDefines.ClearPatchConflict(
					nameof(YaOptSettings.OptMoodTotalOffsetFastPath));
			}

			MoodTotalOffsetActive = MoodTotalOffsetPatched &&
				settings.OptMoodTotalOffsetFastPath.Enabled &&
				moodConflicts.Count == 0;

			// Recomputed on every refresh so the row clears once the path recovers. A ban placed by the
			// compatibility detector keeps its own reason; when the player has switched the option off
			// there is nothing to report.
			string moodTotalBanReason;
			CompatibilityDefines.CachedBannedBy.TryGetValue(
				nameof(YaOptSettings.OptMoodTotalOffsetFastPath), out moodTotalBanReason);
			var moodTotalOption = settings.OptMoodTotalOffsetFastPath;
			var moodTotalReason = !string.IsNullOrEmpty(moodTotalBanReason)
				? moodTotalBanReason
				: !moodTotalOption.Enabled || MoodTotalOffsetActive
					? string.Empty
					: DescribeMoodTotalOffsetInactive();
			if (moodTotalOption.RuntimeSkipReason != moodTotalReason)
			{
				moodTotalOption.RuntimeSkipReason = moodTotalReason;
				YaOptGlobal.InvalidateMarkers();
			}
			if (moodTotalOption.Enabled && !MoodTotalOffsetActive &&
				!_warnedMoodTotalOffsetInactive)
			{
				_warnedMoodTotalOffsetInactive = true;
				YaOptMod.Warning("Mood total offset fast path is inactive: " + moodTotalReason +
					"; the vanilla thought grouping chain stays in place.");
			}

			// The lover reuse path inlines the ExistingMostLikedLovePartnerRel selection, so a foreign
			// prefix, postfix or transpiler on that utility is bypassed. On the two entry methods only
			// a transpiler is incompatible: foreign prefixes and postfixes still wrap the replacement
			// body the way they wrapped the original.
			var loverGetterMethod = AccessTools.Method(typeof(Thought_OpinionOfMyLover), "get_BaseMoodOffset");
			var loverWorkerMethod = AccessTools.Method(typeof(ThoughtWorker_OpinionOfMyLover),
				"CurrentStateInternal", new[] { typeof(Pawn) });
			var loverSelectionMethod = AccessTools.Method(typeof(LovePartnerRelationUtility),
				nameof(LovePartnerRelationUtility.ExistingMostLikedLovePartnerRel),
				new[] { typeof(Pawn), typeof(bool) });
			var loverConflicts = new List<string>(4);
			PatchConflictGuard.CollectForeignTranspilers(loverGetterMethod, loverConflicts);
			PatchConflictGuard.CollectForeignTranspilers(loverWorkerMethod, loverConflicts);
			PatchConflictGuard.CollectForeignConflicts(loverSelectionMethod, includeAll: true, loverConflicts);
			if (loverConflicts.Count != 0)
			{
				CompatibilityDefines.PatchConflict(
					nameof(YaOptSettings.OptLoverOpinionReuse), loverConflicts);
			}
			else
			{
				CompatibilityDefines.ClearPatchConflict(
					nameof(YaOptSettings.OptLoverOpinionReuse));
			}

			LoverOpinionActive = LoverOpinionPatched &&
				settings.OptLoverOpinionReuse.Enabled &&
				loverConflicts.Count == 0;

			string loverBanReason;
			CompatibilityDefines.CachedBannedBy.TryGetValue(
				nameof(YaOptSettings.OptLoverOpinionReuse), out loverBanReason);
			var loverOption = settings.OptLoverOpinionReuse;
			var loverReason = !string.IsNullOrEmpty(loverBanReason)
				? loverBanReason
				: !loverOption.Enabled || LoverOpinionActive
					? string.Empty
					: DescribeLoverOpinionInactive();
			if (loverOption.RuntimeSkipReason != loverReason)
			{
				loverOption.RuntimeSkipReason = loverReason;
				YaOptGlobal.InvalidateMarkers();
			}
			if (loverOption.Enabled && !LoverOpinionActive &&
				!_warnedLoverOpinionInactive)
			{
				_warnedLoverOpinionInactive = true;
				YaOptMod.Warning("Lover opinion reuse is inactive: " + loverReason +
					"; the vanilla lover thought chain stays in place.");
			}

			// The clean hint is a maintained field: each lookup reads one bool instead of walking
			// map -> dirtyer -> HashSet.Count and then entering the rebuild sweep. Both halves have to
			// be in place — the writers keep it honest within a frame, the rebuild exit recomputes it
			// from the real predicate — so a missing half simply leaves the fast path closed.
			RegionQueryFast.HintActive = RegionCleanHintPatched &&
				HasInjectedAccessorField(nameof(PrepatcherFields.RegionState), typeof(RegionGrid));
			RegionQueryFastActive = RegionQueryPatched &&
				RegionQueryFast.HintActive &&
				settings.OptRegionQueryFast.Enabled;
			if (settings.OptRegionQueryFast.Enabled && !RegionQueryFastActive &&
				!_warnedRegionQueryInactive)
			{
				_warnedRegionQueryInactive = true;
				YaOptMod.Warning("The region query fast path is enabled but stayed inactive: " +
					(RegionQueryPatched
						? "the maintained clean hint (per-grid field or its writers) was not installed."
						: "its load-time body replacements could not be installed."));
			}

			// The prepended IL stays installed; that gate only chooses between the short path and the
			// vanilla-equivalent fallback, so it can be flipped without a reload. WorldPawnFast.Active is
			// public because Assembly-CSharp reads it directly. The fast Spawned and CurToil gates are
			// latched once by their gate classes after conflict detection, so they have no refreshable
			// flag here.
			WorldPawnFastActive = WorldPawnFastPatched && settings.OptFastWorldPawn.Enabled;
			WorldPawnFast.Active = WorldPawnFastActive;
			if (settings.OptFastSpawned.Enabled && !ThingSpawnedPatched && !_warnedThingSpawnedInactive)
			{
				_warnedThingSpawnedInactive = true;
				YaOptMod.Warning(
					"The fast spawned check is enabled but stayed inactive: its load-time body replacement could not be installed.");
			}
			if (settings.OptFastCurToil.Enabled && !JobDriverCurToilPatched && !_warnedCurToilInactive)
			{
				_warnedCurToilInactive = true;
				YaOptMod.Warning(
					"The fast CurToil checks are enabled but stayed inactive: their load-time body replacements could not be installed.");
			}
			if (settings.OptFastTickInterval.Enabled && !TickIntervalPatched &&
				!_warnedTickIntervalInactive)
			{
				_warnedTickIntervalInactive = true;
				YaOptMod.Warning(
					"The fast tick interval is enabled but stayed inactive: its load-time body replacement could not be installed.");
			}
			// No setting to check: this one is always on. The readers still answer correctly through the
			// cache's own vanilla fallback, but every hash-interval check pays the property hops again. A chain
			// that lost only its publishers is still repaired once per tick by TickCache.Revalidate, so what a
			// declined install costs here is the speedup, not the phase.
			if (!TickCachePatched && !_warnedTickCacheInactive)
			{
				_warnedTickCacheInactive = true;
				YaOptMod.Warning(
					"The tick manager could not be published: Current.set_Game, the TickManager.ExposeData " +
					"anchor, a hash-offset body or the interval body was not found or no longer matches its " +
					"expected shape, so hash-interval checks keep reading the counter through its properties.");
			}
			if (settings.OptFastWorldPawn.Enabled && !WorldPawnFastActive && !_warnedWorldPawnFastInactive)
			{
				_warnedWorldPawnFastInactive = true;
				YaOptMod.Warning(
					"The fast world-pawn checks are enabled but stayed inactive: their load-time IL prepend could not be installed.");
			}
			if (settings.OptFastThingPhase.Enabled && !ThingPhasePatched && !_warnedThingPhaseInactive)
			{
				_warnedThingPhaseInactive = true;
				YaOptMod.Warning(
					"The cached thing tick phase is enabled but stayed inactive: its load-time body replacements could not be installed.");
			}

			// A separate half: the countdown is installed by an ordinary transpiler, so it can decline on its
			// own while both Gen bodies are in place. Only audited once the startup patch pass has run, because
			// Refresh is also called before the first pass, where the flag is legitimately false.
			if (YaOptGlobal.CompatibilitySettled && settings.OptFastThingPhase.Enabled &&
				ThingPhasePatched && !ThingTickDueApplied && !_warnedThingTickDueInactive)
			{
				_warnedThingTickDueInactive = true;
				YaOptMod.Warning(
					"The cached thing tick phase is enabled, but its countdown half declined: the interval " +
					"condition in Thing.DoTick did not match the expected shape. The tick phase cache is still " +
					"active; Thing.DoTick keeps the vanilla condition.");
			}

			// The audit lives in the injected plan field, so both the accessor and the raw field paths behind
			// it have to work before the option can be reported as active.
			VerbTickSkipActive = ComputeVerbTickSkipActive(settings);
			var verbTickOption = settings.OptVerbTickSkip;
			string verbTickBanReason;
			CompatibilityDefines.CachedBannedBy.TryGetValue(
				nameof(YaOptSettings.OptVerbTickSkip), out verbTickBanReason);
			var verbTickReason = !string.IsNullOrEmpty(verbTickBanReason)
				? verbTickBanReason
				: !verbTickOption.Enabled || VerbTickSkipActive
					? string.Empty
					: DescribeVerbTickSkipInactive();
			if (verbTickOption.RuntimeSkipReason != verbTickReason)
			{
				verbTickOption.RuntimeSkipReason = verbTickReason;
				YaOptGlobal.InvalidateMarkers();
			}
			if (verbTickOption.Enabled && !VerbTickSkipActive && !_warnedVerbTickSkipInactive)
			{
				_warnedVerbTickSkipInactive = true;
				YaOptMod.Warning("Verb tick skipping is enabled but stayed inactive: " +
					verbTickReason + ".");
			}

			// Nested inside the option above: it only removes a walk that the guard owns.
			AllMeleeVerbSkipActive = ComputeAllMeleeVerbSkipActive(settings);
			var allMeleeOption = settings.OptSkipAllMeleeVerbTick;
			string allMeleeBanReason;
			CompatibilityDefines.CachedBannedBy.TryGetValue(
				nameof(YaOptSettings.OptSkipAllMeleeVerbTick), out allMeleeBanReason);
			var allMeleeReason = !string.IsNullOrEmpty(allMeleeBanReason)
				? allMeleeBanReason
				: !allMeleeOption.Enabled || AllMeleeVerbSkipActive
					? string.Empty
					: DescribeAllMeleeVerbSkipInactive(settings);
			if (allMeleeOption.RuntimeSkipReason != allMeleeReason)
			{
				allMeleeOption.RuntimeSkipReason = allMeleeReason;
				YaOptGlobal.InvalidateMarkers();
			}
			if (allMeleeOption.Enabled && !AllMeleeVerbSkipActive &&
				!_warnedAllMeleeVerbSkipInactive)
			{
				_warnedAllMeleeVerbSkipInactive = true;
				YaOptMod.Warning("All-melee verb tick skipping is enabled but stayed inactive: " +
					allMeleeReason + ".");
			}

			ToilGuardActive = settings.OptToilRecursionGuard.Enabled &&
				HasInjectedAccessorField(nameof(PrepatcherFields.ToilGuard), typeof(JobDriver)) &&
				HasInjectedField(typeof(JobDriver), typeof(ToilRecursionGuard.State));
			if (settings.OptToilRecursionGuard.Enabled && !ToilGuardActive && !_warnedToilGuardInactive)
			{
				_warnedToilGuardInactive = true;
				YaOptMod.Warning("The toil recursion guard is enabled but its per-driver field was not injected; the guard stays inactive.");
			}

			SleepWakeActive = settings.OptSleepHediffCache.Enabled &&
				HasInjectedAccessorField(nameof(PrepatcherFields.SleepWakeState), typeof(HediffSet)) &&
				HasInjectedField(typeof(HediffSet), typeof(SleepWakeCache.State));
			if (settings.OptSleepHediffCache.Enabled && !SleepWakeActive && !_warnedSleepWakeInactive)
			{
				_warnedSleepWakeInactive = true;
				YaOptMod.Warning("The sleep hediff cache is enabled but stayed inactive: its per-hediff-set field was not injected.");
			}

			MissingPartsActive = settings.OptMissingPartsIndex.Enabled &&
				HasInjectedAccessorField(nameof(PrepatcherFields.MissingPartState), typeof(HediffSet)) &&
				HasInjectedField(typeof(HediffSet), typeof(MissingPartsIndex.State)) &&
				HasInjectedAccessorField(nameof(PrepatcherFields.PartIndex), typeof(BodyPartRecord));
			if (settings.OptMissingPartsIndex.Enabled && !MissingPartsActive && !_warnedMissingPartsInactive)
			{
				_warnedMissingPartsInactive = true;
				YaOptMod.Warning("The missing-part index is enabled but stayed inactive: its per-hediff-set field or the per-part index field was not injected.");
			}

			StageSeverityActive = settings.OptStageAtSeverityBinary.Enabled &&
				HasInjectedAccessorField(nameof(PrepatcherFields.StageSeverityTable), typeof(HediffDef));
			if (settings.OptStageAtSeverityBinary.Enabled && !StageSeverityActive &&
				!_warnedStageSeverityInactive)
			{
				_warnedStageSeverityInactive = true;
				YaOptMod.Warning("The stage-lookup binary search is enabled but stayed inactive: its per-def field was not injected.");
			}

			DriverConditionCadenceActive = settings.OptDriverConditionCadence.Enabled &&
				HasInjectedAccessorField(nameof(PrepatcherFields.DriverCondCadence), typeof(JobDriver)) &&
				HasInjectedField(typeof(JobDriver), typeof(DriverConditionCadence.State));
			if (settings.OptDriverConditionCadence.Enabled && !DriverConditionCadenceActive &&
				!_warnedDriverConditionCadenceInactive)
			{
				_warnedDriverConditionCadenceInactive = true;
				YaOptMod.Warning("The driver condition cadence is enabled but stayed inactive: its per-driver field was not injected.");
			}
			if (DriverConditionCadenceActive && !_loggedDriverConditionCadence)
			{
				// One line that answers "is it on, and how aggressive is it" without having to
				// wait for an error recovery to demote a def. K is a fixed table (active toil 4,
				// idle toil 8, non-core 2); it no longer follows the camera update rate.
				_loggedDriverConditionCadence = true;
				YaOptMod.Log("Driver condition cadence active: end checks sampled at K = 1..8 " +
					"(idle toil 8, active toil 4, non-core 2, LayDown/Research 4, DoBill/HaulToCell 2, " +
					"drafted/mental/combat/Ingest 1); demoted defs so far: " +
					DriverConditionCadence.DemotedCount + ".");
			}

			BedRestStatActive = settings.OptBedRestStatCache.Enabled &&
				HasInjectedAccessorField(nameof(PrepatcherFields.BedRestStat), typeof(Building_Bed)) &&
				HasInjectedField(typeof(Building_Bed), typeof(BedRestStatCache.State));
			if (settings.OptBedRestStatCache.Enabled && !BedRestStatActive && !_warnedBedRestStatInactive)
			{
				_warnedBedRestStatInactive = true;
				YaOptMod.Warning("The bed rest effectiveness cache is enabled but stayed inactive: its per-bed field was not injected.");
			}

			PreparedMaterialActive = settings.OptParallelMaterialUpdate.Enabled &&
				HasInjectedAccessorField(nameof(PrepatcherFields.PreparedMaterial), typeof(PawnRenderNode)) &&
				HasInjectedField(typeof(PawnRenderNode), typeof(MaterialPrepareState));
			if (settings.OptParallelMaterialUpdate.Enabled && !PreparedMaterialActive &&
				!_warnedPreparedMaterialInactive)
			{
				_warnedPreparedMaterialInactive = true;
				YaOptMod.Warning("Parallel material updates are enabled but the per-node prepared-material field was not injected; the optimization stays inactive.");
			}
			RuntimeSkipNote.Apply(settings.OptParallelMaterialUpdate, PreparedMaterialActive,
				ref _preparedMaterialSkipNote,
				"The per-node prepared-material field was not injected; parallel material updates stay inactive this session.");

			CorpseRenderActive = settings.OptReuseCorpseRender.Enabled &&
				HasInjectedAccessorField(nameof(PrepatcherFields.CorpseRender), typeof(PawnRenderTree)) &&
				HasInjectedField(typeof(PawnRenderTree), typeof(CorpseRenderState));
			if (settings.OptReuseCorpseRender.Enabled && !CorpseRenderActive &&
				!_warnedCorpseRenderInactive)
			{
				_warnedCorpseRenderInactive = true;
				YaOptMod.Warning("Corpse render reuse is enabled but its per-tree field was not injected; the optimization stays inactive.");
			}

			// A field-name match is the reliable gate here: Pawn already has other long fields,
			// so a type match would false-positive, and the rewritten accessor's IL body is not
			// observable through GetMethodBody (Waylith rewrites at the JIT layer).
			InvisibilityActive = settings.OptInvisibilityCache.Enabled &&
				HasInjectedAccessorField(nameof(PrepatcherFields.Invisibility), typeof(Pawn)) &&
				PawnInvisibilityCache.Resolve();
			if (settings.OptInvisibilityCache.Enabled && !InvisibilityActive)
				WarnInvisibilityInactive();

			ShamblerActive = ShamblerPatched && settings.OptShamblerStateCache.Enabled &&
				HasInjectedAccessorField(nameof(PrepatcherFields.ShamblerState), typeof(Pawn));
			if (settings.OptShamblerStateCache.Enabled && !ShamblerActive && !_warnedShamblerInactive)
			{
				_warnedShamblerInactive = true;
				YaOptMod.Warning(
					"The shambler state cache is enabled but stayed inactive: " +
					(ShamblerPatched
						? "the per-pawn field was not injected."
						: "the IsShambler body replacement could not be installed."));
			}

			// The plan stamp is a struct injected into ThingWithComps, so a type match alone could also be
			// satisfied by a comp list field; the accessor name is the exact signal, and Resolve proves the
			// raw field paths behind it actually read and write.
			ThingCompTickActive = ComputeThingCompTickActive(settings);
			if (settings.OptSkipEmptyCompTick.Enabled && !ThingCompTickActive &&
				!_warnedThingCompTickInactive)
			{
				_warnedThingCompTickInactive = true;
				YaOptMod.Warning("Empty comp tick skipping is inactive: " + DescribeClosedGate(
					ThingCompTickPatched,
					HasInjectedAccessorField(nameof(PrepatcherFields.CompTickCache), typeof(ThingWithComps)),
					ThingCompTickCache.Resolve(),
					"its load-time replacement is not installed",
					"the per-thing stamp field was not injected",
					"the raw comp list access could not be verified") +
					"; the optimization stays inactive.");
			}

			// The same stamp pattern is used for hediffs: the accessor name is the exact signal, and
			// Resolve proves the raw field paths behind it actually read and write.
			HediffCompTickActive = ComputeHediffCompTickActive(settings);

			// Recomputed on every refresh so the row clears once the path recovers. A ban placed by the
			// compatibility detector keeps its own reason. When the player has switched the option off
			// there is nothing to report; a stage failure is only written while the option is enabled.
			string hediffBanReason;
			CompatibilityDefines.CachedBannedBy.TryGetValue(
				nameof(YaOptSettings.OptSkipEmptyHediffCompTick), out hediffBanReason);
			var hediffOption = settings.OptSkipEmptyHediffCompTick;
			var hediffReason = !string.IsNullOrEmpty(hediffBanReason)
				? hediffBanReason
				: !hediffOption.Enabled || HediffCompTickActive
					? string.Empty
					: DescribeHediffFastInactive();
			if (hediffOption.RuntimeSkipReason != hediffReason)
			{
				hediffOption.RuntimeSkipReason = hediffReason;
				YaOptGlobal.InvalidateMarkers();
			}

			if (hediffOption.Enabled && !HediffCompTickActive &&
				!_warnedHediffCompTickInactive)
			{
				_warnedHediffCompTickInactive = true;
				YaOptMod.Warning("Hediff tick fast path is inactive: " + hediffReason +
					"; the optimization stays inactive.");
			}

			// The injected stamp is the exact signal; the raw List version path behind it is proved by
			// Resolve. Evaluate is deliberately not cached, because the first refresh can run before other
			// mods have applied their Harmony patches.
			GeneTickActive = ComputeGeneTickActive(settings);
			if (GeneTickActive)
				GeneTickSkip.Evaluate();
			if (settings.OptSkipEmptyGeneTick.Enabled && !GeneTickActive && !_warnedGeneTickInactive)
			{
				_warnedGeneTickInactive = true;
				YaOptMod.Warning("Empty gene tick skipping is inactive: " + DescribeClosedGate(
					GeneTickPatched,
					HasInjectedAccessorField(nameof(PrepatcherFields.GeneTick), typeof(Pawn_GeneTracker)),
					GeneTickSkip.Resolve(),
					"its load-time prepend is not installed",
					"the per-tracker stamp field was not injected",
					"the List version access could not be verified") +
					"; the optimization stays inactive.");
			}

			// The precept skip shares OptIdeoCheck with the MemberWillingToDo cache, so the conflict is
			// tracked separately from the option: re-enabling the option cannot reopen a skipping path that
			// would lose a foreign patch. The tick helper reads IdeoTickUsable/IdeoTickConflict and the
			// setting directly so it can be toggled without a restart.
			IdeoTickUsable = IdeoTickPatched &&
				HasInjectedAccessorField(nameof(PrepatcherFields.PreceptTick), typeof(Ideo)) &&
				PreceptTickCache.Resolve();
			var ideoTickConflicts = PreceptTickCache.FindConflict();
			IdeoTickConflict = ideoTickConflicts != null;
			if (ideoTickConflicts != null && ideoTickConflicts.Count != 0)
			{
				// Keep the settings marker authoritative even if the separate compatibility pass
				// was skipped; PatchConflict deduplicates reasons and only logs new ones.
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptIdeoCheck), ideoTickConflicts);
			}
			if (settings.OptIdeoCheck.Enabled && (!IdeoTickUsable || IdeoTickConflict) &&
				!_warnedIdeoTickInactive)
			{
				_warnedIdeoTickInactive = true;
				// IdeoTickUsable is part of the test above, so a usable body leaves the reason list as the
				// whole cause. The list names the mod or the missing vanilla shape, whichever it is, so it
				// is joined here instead of being left to the separate PatchConflict line.
				YaOptMod.Warning(IdeoTickUsable
					? "Precept tick skipping is inactive: " + string.Join("; ", ideoTickConflicts) +
						"; the vanilla loop stays in place."
					: "Precept tick skipping is inactive: its load-time replacement, per-ideo stamp field or publicized precept list is unavailable.");
			}

			// A prefix or postfix on Ideo.IdeoTick is compatible with the body replacement: it runs around
			// the replacement exactly as it ran around the original. Name it once so the player does not
			// have to guess whether the other mod was dropped or is silently tolerated.
			if (settings.OptIdeoCheck.Enabled)
			{
				var ideoTickPeers = PreceptTickCache.DescribeIdeoTickPeers();
				if (ideoTickPeers.Length != 0 && ideoTickPeers != _lastIdeoTickPeers)
				{
					_lastIdeoTickPeers = ideoTickPeers;
					YaOptMod.Log("OptIdeoCheck: kept compatible foreign patch(es) on Ideo.IdeoTick " +
						"(they run around the body replacement, not a conflict): " + ideoTickPeers);
				}
			}

			// The ritual skip is an independent sub-gate: a foreign patch on Precept_Ritual.Tick only
			// disables this shortcut, never the base precept skip. Patches on the empty base trigger tick
			// or on the date tick are classified per trigger instead of disabling the whole skip.
			BasePreceptTickPatched = PreceptTickCache.HasBasePreceptTickConflict();
			BaseTriggerTickPatched = PreceptTickCache.HasBaseTriggerTickConflict();
			DateTriggerTickPatched = PreceptTickCache.HasDateTriggerTickConflict();
			PreceptRitualTickPatched = PreceptTickCache.HasPreceptRitualTickConflict();
			// Deliberately independent of IdeoTickUsable/IdeoTickConflict: a foreign patch on
			// Ideo.IdeoTick closes the base-precept filter, not the ritual-only skip, which is also
			// applied in the vanilla fallback loop. A patched base Precept.Tick does close it.
			PreceptRitualSkipUsable = IdeoTickPatched &&
				HasInjectedAccessorField(nameof(PrepatcherFields.PreceptRitualPlan), typeof(Precept_Ritual)) &&
				PreceptTickCache.ResolveRitualSkip() && !BasePreceptTickPatched;
			PreceptRitualSkipActive = PreceptRitualSkipUsable && !PreceptRitualTickPatched;

			var ritualSkipReason = PreceptRitualSkipActive ? string.Empty : DescribeRitualSkipInactive();
			if (settings.OptIdeoCheck.RuntimeSkipReason != ritualSkipReason)
			{
				settings.OptIdeoCheck.RuntimeSkipReason = ritualSkipReason;
				YaOptGlobal.InvalidateMarkers();
			}
			if (settings.OptIdeoCheck.Enabled && ritualSkipReason.Length != 0 &&
				ritualSkipReason != _lastRitualSkipReason)
			{
				_lastRitualSkipReason = ritualSkipReason;
				YaOptMod.Warning("Conflict: OptIdeoCheck: no-op ritual tick skip inactive: " +
					ritualSkipReason);
			}

			// Skipping a whole ideoligion runs in IdeoManagerTick, above both the vanilla loop and any
			// foreign prefix that replaces the Ideo.IdeoTick loop, so it needs its own gate. A foreign
			// transpiler on IdeoManagerTick is the only incompatible patch kind: prefixes and postfixes
			// still wrap the replacement body.
			var managerTick = AccessTools.Method(typeof(IdeoManager), nameof(IdeoManager.IdeoManagerTick));
			var managerTickConflicts = new List<string>(1);
			PatchConflictGuard.CollectForeignTranspilers(managerTick, managerTickConflicts);
			IdeoLocalHolderActive = IdeoManagerTickPatched &&
				settings.OptSkipIdleIdeoTick.Enabled && managerTickConflicts.Count == 0;

			var localHolderReason = string.Empty;
			if (settings.OptSkipIdleIdeoTick.Enabled && !IdeoLocalHolderActive)
			{
				if (!IdeoManagerTickPatched)
					localHolderReason = "IdeoManagerTick body replacement unavailable";
				else if (managerTickConflicts.Count != 0)
					localHolderReason = "IdeoManagerTick is patched: " +
						string.Join("; ", managerTickConflicts);
			}
			if (settings.OptSkipIdleIdeoTick.RuntimeSkipReason != localHolderReason)
			{
				settings.OptSkipIdleIdeoTick.RuntimeSkipReason = localHolderReason;
				YaOptGlobal.InvalidateMarkers();
			}
			if (localHolderReason.Length != 0 && !_warnedIdeoLocalHolderInactive)
			{
				_warnedIdeoLocalHolderInactive = true;
				YaOptMod.Warning("Conflict: OptSkipIdleIdeoTick: local-holder ideo tick skip inactive: " +
					localHolderReason);
			}

			// The world-object bodies are replaced permanently, so this only decides whether they take the
			// filtered walk. A detected conflict has already hard-banned the option, which closes this gate.
			WorldObjectCompTickActive = ComputeWorldObjectCompTickActive(settings);
			if (settings.OptSkipEmptyWorldObjectTick.Enabled && !WorldObjectCompTickActive &&
				!_warnedWorldObjectTickInactive)
			{
				_warnedWorldObjectTickInactive = true;
				YaOptMod.Warning("Empty world-object comp tick skipping is inactive: " + DescribeClosedGate(
					WorldObjectCompTickPatched,
					HasInjectedAccessorField(nameof(PrepatcherFields.WorldObjectCompTick), typeof(WorldObject)),
					WorldObjectCompTickCache.Resolve(),
					"its load-time replacements are not installed",
					"the per-object stamp field was not injected",
					"the raw tick access or the empty base comp bodies could not be verified") +
					"; the optimization stays inactive.");
			}

			// The holder prefix is the only part of this that is an ordinary Harmony patch, so its gate is
			// recomputed on every refresh rather than settled at load time. It shares the comp cache's probe:
			// without a trustworthy "this object's comp phase is empty" answer a skipped tick is not provably
			// a tick that would have done nothing.
			WorldObjectTickBucketActive = ComputeWorldObjectTickBucketActive(settings, out var bucketReason);
			WorldObjectTickScheduler.Active = WorldObjectTickBucketActive;

			// The settings row marks an option whose replacement is not in charge; without this the ring
			// would go quiet on a conflict with nothing on screen to say so.
			var bucketSkipReason = bucketReason ?? string.Empty;
			if (settings.OptWorldObjectTickBuckets.RuntimeSkipReason != bucketSkipReason)
			{
				settings.OptWorldObjectTickBuckets.RuntimeSkipReason = bucketSkipReason;
				YaOptGlobal.InvalidateMarkers();
			}

			// The ring holds strong references to the objects it bucketed, so it must not keep them while it
			// is not the one ticking: a conflict or a settings change would otherwise pin a closed save.
			if (!WorldObjectTickBucketActive)
				WorldObjectTickScheduler.Forget();

			if (settings.OptWorldObjectTickBuckets.Enabled && !WorldObjectTickBucketActive &&
				!_warnedWorldObjectTickBucketInactive)
			{
				_warnedWorldObjectTickBucketInactive = true;
				// Not "the vanilla loop runs unchanged": when the reason is a patch on the holder method,
				// the foreign loop is what runs, and saying otherwise sends the reader looking for a
				// whitelist that would not help.
				YaOptMod.Warning("Conflict: OptWorldObjectTickBuckets: world-object tick buckets inactive: " +
					bucketReason + "; whatever loop that leaves in place is the one that runs.");
			}
		}

		/// <summary>
		/// Names the first closed term of a stamp-cache gate.
		/// </summary>
		/// <remarks>
		/// Each gate is the same chain: setting on, body replaced, field injected, raw access proved. A
		/// message that lists all of them leaves the reader to guess which one it was, which is the whole
		/// reason this exists. The last term is the setting itself, because the callers print the line
		/// only for an enabled option, so all three earlier terms passing means the setting flipped off
		/// between the gate read and this description.
		/// </remarks>
		private static string DescribeClosedGate(bool patched, bool fieldInjected, bool resolved,
			string replacement, string field, string access)
		{
			if (!patched)
				return replacement;
			if (!fieldInjected)
				return field;
			if (!resolved)
				return access;
			return "the option is off";
		}

		/// <summary>
		/// Concise cause for the no-op ritual tick skip being unavailable. Used for the settings row
		/// marker and the log line, so the player can see which specific gate closed.
		/// </summary>
		private static string DescribeRitualSkipInactive()
		{
			if (!IdeoTickPatched)
				return "Ideo.IdeoTick body replacement unavailable";
			if (BasePreceptTickPatched)
				return "Precept.Tick is patched or no longer empty";
			if (PreceptRitualTickPatched)
				return "Precept_Ritual.Tick is patched";
			if (!CollectionVersion.ResolveList())
				return "the List version access could not be verified";
			return "per-ritual plan field or empty base trigger tick unavailable";
		}

		/// <summary>
		/// Collects every foreign patch on the grouping methods the mood fast path does not call. Any
		/// such patch would be bypassed rather than wrapped, so even a postfix counts here.
		/// </summary>
		private static void CollectBypassedMoodConflicts(List<string> results)
		{
			var bypassed = new[]
			{
				AccessTools.Method(typeof(ThoughtHandler), nameof(ThoughtHandler.GetDistinctMoodThoughtGroups),
					new[] { typeof(List<Thought>) }),
				AccessTools.Method(typeof(ThoughtHandler), nameof(ThoughtHandler.MoodOffsetOfGroup),
					new[] { typeof(Thought) }),
				AccessTools.Method(typeof(ThoughtHandler), nameof(ThoughtHandler.GetMoodThoughts),
					new[] { typeof(Thought), typeof(List<Thought>) }),
			};
			for (var i = 0; i < bypassed.Length; i++)
				PatchConflictGuard.CollectForeignConflicts(bypassed[i], includeAll: true, results,
					IsReplayableBypassedMoodPatch);
		}

		/// <summary>
		/// Collects every foreign patch on the social grouping/worker methods the social opinion fast
		/// path does not call. Any such patch would be bypassed rather than wrapped, so even a postfix
		/// or finalizer counts here; the private worker methods are still Harmony-patchable. A method
		/// that cannot be resolved is reported instead of being skipped as if it had no patches.
		/// </summary>
		private static void CollectBypassedSocialOpinionConflicts(List<string> results,
			out string unresolvedReason)
		{
			var names = new[]
			{
				"ThoughtHandler.GetDistinctSocialThoughtGroups",
				"ThoughtHandler.OpinionOffsetOfGroup",
				"ThoughtHandler.GetSocialThoughts",
				"ThoughtWorker.CurrentSocialState",
				"ThoughtWorker.FailState",
				"ThoughtWorker.PostProcessedState",
			};
			var bypassed = new[]
			{
				AccessTools.Method(typeof(ThoughtHandler), nameof(ThoughtHandler.GetDistinctSocialThoughtGroups),
					new[] { typeof(Pawn), typeof(List<ISocialThought>) }),
				AccessTools.Method(typeof(ThoughtHandler), nameof(ThoughtHandler.OpinionOffsetOfGroup),
					new[] { typeof(ISocialThought), typeof(Pawn) }),
				AccessTools.Method(typeof(ThoughtHandler), nameof(ThoughtHandler.GetSocialThoughts),
					new[] { typeof(Pawn), typeof(ISocialThought), typeof(List<ISocialThought>) }),
				AccessTools.Method(typeof(ThoughtWorker), nameof(ThoughtWorker.CurrentSocialState),
					new[] { typeof(Pawn), typeof(Pawn) }),
				AccessTools.Method(typeof(ThoughtWorker), "FailState", new[] { typeof(Pawn) }),
				AccessTools.Method(typeof(ThoughtWorker), "PostProcessedState",
					new[] { typeof(ThoughtState) }),
			};
			unresolvedReason = string.Empty;
			List<string> unresolved = null;
			for (var i = 0; i < bypassed.Length; i++)
			{
				var method = bypassed[i];
				if (method == null)
				{
					if (unresolved == null)
						unresolved = new List<string>(2);
					unresolved.Add(names[i]);
					continue;
				}

				PatchConflictGuard.CollectForeignConflicts(method, includeAll: true, results);
				PatchConflictGuard.CollectForeignFinalizers(method, results);
			}

			if (unresolved == null)
				return;

			unresolvedReason = "bypassed social opinion methods could not be resolved: " +
				string.Join(", ", unresolved);
			if (!_warnedSocialOpinionUnresolved)
			{
				_warnedSocialOpinionUnresolved = true;
				YaOptMod.Warning(nameof(YaOptSettings.OptSocialOpinionFastPath) + ": " +
					unresolvedReason + "; the fast path stays inactive.");
			}
		}

		/// <summary>
		/// RimTalk's postfix on GetDistinctMoodThoughtGroups only observes the distinct list to mark
		/// newly appeared situational thoughts as processed. The fast path builds an identical list, so
		/// this one patch can be replayed from the helper instead of disabling the whole option.
		/// </summary>
		private static bool IsReplayableBypassedMoodPatch(MethodBase target, Patch patch)
		{
			if (target == null || target.DeclaringType != typeof(ThoughtHandler) ||
				target.Name != nameof(ThoughtHandler.GetDistinctMoodThoughtGroups))
			{
				return false;
			}

			if (patch == null || patch.owner != "cj.rimtalk" ||
				!MoodTotalOffsetHelper.IsReplayableRimTalkPostfix(patch.PatchMethod))
			{
				return false;
			}

			if (_detectedMoodRimTalkPostfix != null &&
				!ReferenceEquals(_detectedMoodRimTalkPostfix, patch.PatchMethod))
			{
				return false;
			}

			_detectedMoodRimTalkPostfix = patch.PatchMethod;
			return true;
		}

		/// <summary>Concise cause the mood fast path stayed closed, for the settings row and log line.</summary>
		private static string DescribeMoodTotalOffsetInactive()
		{
			if (!MoodTotalOffsetPatched)
				return "the TotalMoodOffset body replacement could not be installed";
			return "another mod patches a thought grouping method the fast path bypasses";
		}

		/// <summary>Concise cause the lover-opinion reuse path stayed closed, for the settings row and log line.</summary>
		private static string DescribeLoverOpinionInactive()
		{
			if (!LoverOpinionPatched)
				return "the lover thought body replacement could not be installed";
			return "another mod patches the partner-selection method the fast path bypasses";
		}

		/// <summary>Concise cause the social opinion fast path stayed closed, for the settings row and log line.</summary>
		private static string DescribeSocialOpinionInactive(string unresolvedReason)
		{
			if (!SocialOpinionPatched)
				return "the social opinion entry guards could not be installed";
			if (!string.IsNullOrEmpty(unresolvedReason))
				return unresolvedReason;
			return "another mod patches a thought pipeline method the fast path bypasses";
		}

		/// <summary>Concise cause verb tick skipping stayed closed, for the settings row and log line.</summary>
		private static string DescribeVerbTickSkipInactive()
		{
			if (!VerbTickSkipPatched)
				return "the VerbsTick guard prepend could not be installed";
			if (!HasInjectedAccessorField(nameof(PrepatcherFields.VerbPlan), typeof(VerbTracker)))
				return "the per-tracker field was not injected";
			if (!VerbTrackSkip.Resolve())
				return "the List version access could not be verified";
			return "the option is off";
		}

		/// <summary>Concise cause all-melee verb tick skipping stayed closed, for the settings row and log line.</summary>
		private static string DescribeAllMeleeVerbSkipInactive(YaOptSettings settings)
		{
			if (!VerbTickSkipPatched)
				return "the VerbsTick guard prepend could not be installed";
			if (!settings.OptVerbTickSkip.Enabled)
				return "it needs verb tick skipping, which is turned off";
			if (!VerbTickSkipActive)
				return "verb tick skipping itself is inactive";
			if (!HasInjectedAccessorField(nameof(PrepatcherFields.VerbPlan), typeof(VerbTracker)))
				return "the per-tracker field was not injected";
			if (!VerbTrackSkip.Resolve())
				return "the List version access could not be verified";
			return "the option is off";
		}

		/// <summary>
		/// One-time answer for the verb tick gate. Shared by <see cref="Refresh"/> (diagnostics) and
		/// <see cref="VerbTickGate"/>, so the reported state and the latch cannot disagree.
		/// </summary>
		internal static bool ComputeVerbTickSkipActive(YaOptSettings settings)
		{
			return VerbTickSkipPatched &&
				(settings == null || settings.OptVerbTickSkip.Enabled) &&
				HasInjectedAccessorField(nameof(PrepatcherFields.VerbPlan), typeof(VerbTracker)) &&
				VerbTrackSkip.Resolve();
		}

		/// <summary>
		/// One-time answer for the all-melee gate; see <see cref="AllMeleeVerbGate"/>.
		/// </summary>
		/// <remarks>
		/// Unlike <see cref="ComputeVerbTickSkipActive"/> this treats a missing settings object as off,
		/// because the option ships off and an unknown configuration must not switch it on. The parent
		/// option is required as well: without its guard prepend there is no walk to skip.
		/// </remarks>
		internal static bool ComputeAllMeleeVerbSkipActive(YaOptSettings settings)
		{
			return VerbTickSkipPatched &&
				settings != null &&
				settings.OptVerbTickSkip.Enabled &&
				settings.OptSkipAllMeleeVerbTick.Enabled &&
				HasInjectedAccessorField(nameof(PrepatcherFields.VerbPlan), typeof(VerbTracker)) &&
				VerbTrackSkip.Resolve();
		}

		/// <summary>One-time answer for the empty-comp tick gate; see <see cref="VerbTickGate"/>.</summary>
		internal static bool ComputeThingCompTickActive(YaOptSettings settings)
		{
			return ThingCompTickPatched &&
				(settings == null || settings.OptSkipEmptyCompTick.Enabled) &&
				HasInjectedAccessorField(nameof(PrepatcherFields.CompTickCache), typeof(ThingWithComps)) &&
				ThingCompTickCache.Resolve();
		}

		/// <summary>One-time answer for the empty-hediff-comp tick gate.</summary>
		internal static bool ComputeHediffCompTickActive(YaOptSettings settings)
		{
			return HediffCompTickPatched &&
				HealthTickFastPatched &&
				(settings == null || settings.OptSkipEmptyHediffCompTick.Enabled) &&
				HasInjectedAccessorField(nameof(PrepatcherFields.HediffCompTick), typeof(HediffWithComps)) &&
				HasInjectedAccessorField(nameof(PrepatcherFields.HediffTickSnapshot),
					typeof(Pawn_HealthTracker)) &&
				HediffCompTickCache.Resolve();
		}

		/// <summary>
		/// Concise cause the hediff fast path is unavailable, ordered from load-time installation to
		/// the runtime probe. Used for both the one-shot warning and the settings-row skip reason.
		/// </summary>
		private static string DescribeHediffFastInactive()
		{
			if (!HediffCompTickPatched)
				return "HediffWithComps post-tick replacement unavailable";
			if (!HealthTickFastPatched)
				return "HealthTick/HealthTickInterval fast path not installed";
			if (!HasInjectedAccessorField(nameof(PrepatcherFields.HediffCompTick), typeof(HediffWithComps)))
				return "the per-hediff stamp field was not injected";
			if (!HasInjectedAccessorField(nameof(PrepatcherFields.HediffTickSnapshot),
					typeof(Pawn_HealthTracker)))
				return "the per-pawn snapshot field was not injected";
			if (!HediffCompTickCache.Resolve())
				return "the base bodies or List version access could not be verified";
			return "the option is off";
		}

		/// <summary>One-time answer for the empty-gene tick gate.</summary>
		internal static bool ComputeGeneTickActive(YaOptSettings settings)
		{
			return GeneTickPatched &&
				(settings == null || settings.OptSkipEmptyGeneTick.Enabled) &&
				HasInjectedAccessorField(nameof(PrepatcherFields.GeneTick), typeof(Pawn_GeneTracker)) &&
				GeneTickSkip.Resolve();
		}

		/// <summary>One-time answer for the empty world-object comp tick gate.</summary>
		internal static bool ComputeWorldObjectCompTickActive(YaOptSettings settings)
		{
			return WorldObjectCompTickPatched &&
				(settings == null || settings.OptSkipEmptyWorldObjectTick.Enabled) &&
				HasInjectedAccessorField(nameof(PrepatcherFields.WorldObjectCompTick),
					typeof(WorldObject)) &&
				WorldObjectCompTickCache.Resolve();
		}

		/// <summary>
		/// Whether the phase-bucket world-object loop may take over, and why not when it may not.
		/// </summary>
		/// <remarks>
		/// The comp-cache probe is shared rather than repeated: the bucket walk asks
		/// <c>WorldObjectCompTickCache.HasTickComps</c> which objects do per-tick comp work, and that answer is
		/// only meaningful once the empty base bodies and the injected stamp are both verified. A conflict is
		/// answered last so the message names the patch instead of the probe whenever both would apply.
		/// </remarks>
		internal static bool ComputeWorldObjectTickBucketActive(YaOptSettings settings, out string reason)
		{
			reason = null;
			if (settings != null && !settings.OptWorldObjectTickBuckets.Enabled)
				return false;
			if (!WorldObjectCompTickCache.Resolve())
			{
				reason = "the empty world-object comp bodies could not be verified, so a skipped tick is not " +
					"provably a tick that would have run nothing";
				return false;
			}

			// The plan answers "does this object's comp phase reach any code", and that answer stops being
			// trustworthy the moment someone patches the phase methods it treats as empty - including with a
			// postfix, which leaves the original body intact and so passes the emptiness check above. The
			// comp skip already asks this; the ring has to ask it too, because a call diluted to one in
			// fifteen is as lost as a call that never happened.
			var compConflict = WorldObjectCompTickCache.FindConflict();
			if (compConflict != null)
			{
				reason = compConflict;
				return false;
			}

			reason = WorldObjectTickScheduler.DescribeForeignConflict();
			return reason == null;
		}

		/// <summary>
		/// Explains why the invisibility gate stayed closed. The injected field is the reliable
		/// signal; the accessor body is reported only as evidence that <c>GetMethodBody</c> cannot
		/// observe a JIT-layer rewrite.
		/// </summary>
		private static void WarnInvisibilityInactive()
		{
			var field = HasInjectedAccessorField(nameof(PrepatcherFields.Invisibility), typeof(Pawn));
			var sb = new StringBuilder("Invisibility cache is enabled but stayed inactive: ");
			if (field)
				sb.Append("vanilla members could not be resolved. ");
			else
				sb.Append("the per-pawn field was not injected (field injection unavailable?). ");

			sb.Append("[diag] ")
				.Append("fieldInjection=").Append(FieldInjectionSupported()).Append(", ")
				.Append("injectedField=").Append(field).Append(", ")
				.Append("accessorBody=").Append(HasAccessorBody(nameof(PrepatcherFields.Invisibility)))
				.Append(", ")
				.Append("resolve=").Append(DescribeResolve()).Append(", ")
				.Append("fieldPeers=").Append(DescribeFieldPeers()).Append(", ")
				.Append("bodyPeers=").Append(DescribeBodyPeers());
			YaOptMod.Warning(sb.ToString());
		}

		/// <summary>
		/// Reports the runtime field-injection capability the built-in Prepatcher depends on.
		/// </summary>
		private static string FieldInjectionSupported()
		{
			return Injection.IsSupported.ToString();
		}

		/// <summary>
		/// Reports which vanilla members <see cref="PawnInvisibilityCache.Resolve"/> managed to
		/// bind. Safe to call here: Resolve caches its attempt, so a repeat only reads state.
		/// </summary>
		private static string DescribeResolve()
		{
			try
			{
				var resolved = PawnInvisibilityCache.Resolve();
				var curve = PawnInvisibilityCache.RevealCurveAvailable;
				return "resolved=" + resolved + ", revealCurve=" + curve;
			}
			catch (Exception ex)
			{
				return "probe threw " + ex.GetType().Name;
			}
		}

		/// <summary>
		/// Reliable peer state from the injected fields. If all four are present the gate logic
		/// is sound and the local failure is specific to invisibility's vanilla members.
		/// </summary>
		private static string DescribeFieldPeers()
		{
			return "lister=" + HasInjectedAccessorField(nameof(PrepatcherFields.Lister), typeof(ListerBuildings)) +
				", immunity=" + HasInjectedAccessorField(nameof(PrepatcherFields.Immunity), typeof(ImmunityHandler)) +
				", refuel=" + HasInjectedAccessorField(nameof(PrepatcherFields.RefuelCandidates), typeof(Map));
		}

		/// <summary>
		/// Unreliable peer state, kept only to show that GetMethodBody cannot see JIT rewrites.
		/// </summary>
		private static string DescribeBodyPeers()
		{
			return "lister=" + HasAccessorBody(nameof(PrepatcherFields.Lister)) +
				", immunity=" + HasAccessorBody(nameof(PrepatcherFields.Immunity)) +
				", refuel=" + HasAccessorBody(nameof(PrepatcherFields.RefuelCandidates));
		}

		private static bool HasInjectedField(System.Type target, System.Type fieldType)
		{
			try
			{
				var fields = target.GetFields(BindingFlags.Instance | BindingFlags.Public |
											 BindingFlags.NonPublic);
				for (var i = 0; i < fields.Length; i++)
				{
					if (fields[i].FieldType == fieldType ||
						fields[i].FieldType.FullName == fieldType.FullName)
						return true;
				}
			}
			catch
			{
				// Fall through to the accessor check.
			}
			return false;
		}

		/// <summary>
		/// Detects a successful injection by the field it added to the target type. This is
		/// reliable: WaylithClr really inserts the field into the runtime type, so reflection
		/// sees it. Unlike that, the accessor's rewritten IL body lives in the JIT layer and is
		/// not visible through <c>GetMethodBody</c>.
		/// </summary>
		/// <remarks>
		/// The field name is generated by Waylith.Injection as
		/// <c>assemblyName + accessorName + (MetadataToken &amp; 0xFFFFFF)</c>. Reproducing that
		/// formula on the same accessor gives an exact name, so there is no type-collision risk
		/// (which is why the invisibility gate cannot use a long-field type match).
		/// </remarks>
		private static bool HasInjectedAccessorField(string accessorName, Type target)
		{
			try
			{
				var accessor = typeof(PrepatcherFields).GetMethod(accessorName,
					BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
				if (accessor == null)
					return false;

				var expected = accessor.Module.Assembly.GetName().Name + accessor.Name +
					(accessor.MetadataToken & 0xFFFFFF);
				var fields = target.GetFields(BindingFlags.Instance | BindingFlags.Public |
											 BindingFlags.NonPublic);
				for (var i = 0; i < fields.Length; i++)
				{
					if (fields[i].Name == expected)
						return true;
				}
			}
			catch
			{
				// Injection may still be pending; treat as not injected.
			}
			return false;
		}

		private static bool HasAccessorBody(string name)
		{
			try
			{
				var method = typeof(PrepatcherFields).GetMethod(name,
					BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
				var body = method?.GetMethodBody();
				return body != null && body.GetILAsByteArray()?.Length > 0;
			}
			catch
			{
				return false;
			}
		}
	}
}