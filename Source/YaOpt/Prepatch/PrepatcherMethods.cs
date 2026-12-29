using RimWorld;
using RimWorld.Planet;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Verse;
using Verse.AI;

namespace YaOpt.Prepatch
{
	/// <summary>
	/// Bodies installed into vanilla methods by the built-in Prepatcher.
	/// </summary>
	/// <remarks>
	/// Each method keeps a vanilla fallback so a settings toggle only disables the optimization
	/// without changing the method's observable result.
	/// </remarks>
	public static class PrepatcherMethods
	{
		/// <summary>Log key base for broken <see cref="WorkGiverDef"/>s.</summary>
		private const int LogKeyWorkGiver = 0x5A180000;

		/// <summary>Log key base for broken <see cref="IncidentDef"/>s.</summary>
		private const int LogKeyIncident = 0x5A170000;

		/// <summary>Vanilla key for the invalid map index warning in <c>Thing.Spawned</c>.</summary>
		private const int LogKeyInvalidMapIndex = 64664487;

		/// <summary>
		/// Number of <see cref="WorkGiverDef"/>s turned into no-ops this session. Reported in the
		/// per-def line so a log with several of them can be read as one incident instead of many.
		/// </summary>
		private static int _disabledWorkGiverCount;

		/// <summary>Number of <see cref="IncidentDef"/>s turned into no-ops this session.</summary>
		private static int _disabledIncidentWorkerCount;

		/// <summary>
		/// Answers <c>GenTicks.IsTickInterval</c>: whether <c>TicksGame + offset</c> divides by the period.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The tick comes from <see cref="TickCache"/> rather than the <c>GenTicks</c> property. The value is
		/// the same one that property would return, and the cache falls back to it when it is cold, so this
		/// half changes nothing about the answer.
		/// </para>
		/// <para>
		/// The normal ticker produces exactly two periods - 15 for everything that is not being drawn, and
		/// the current zoom plus one for what is - with 1 falling out as always true. Giving the JIT a
		/// literal divisor turns the divide into a multiply-high, and that is the whole gain; measured on
		/// Zen 4 it is about 15% of one call, so this is a micro-optimization and is written as one.
		/// </para>
		/// <para>
		/// Everything else keeps the vanilla expression, so a mod that overrides
		/// <c>Thing.UpdateRateTicks</c> with some other period, or a caller that passes 90000, is answered
		/// exactly as before, including how a zero or negative period behaves. Do not widen this to a
		/// switch over 1..15: the body stops inlining and the call frame costs more than the divide it
		/// replaces.
		/// </para>
		/// </remarks>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool IsTickInterval(int offset, int period)
		{
			var tick = TickCache.TicksGame + offset;
			if (!TickIntervalGate.Active)
				return tick % period == 0;
			if (period == 15)
				return tick % 15 == 0;
			if (period == 1)
				return true;
			return tick % period == 0;
		}

		/// <summary>
		/// Replacement body for <c>Gen.HashOffset(this Thing)</c>: the ID's hash, read from the cache.
		/// </summary>
		/// <remarks>
		/// Only <c>Thing.UpdateRateTickOffset</c> uses this overload, and the normal ticker no longer asks for
		/// it once <see cref="ThingTickDue"/> is installed, so this is mostly a safety net for mod callers and
		/// for the case where the ticker rewrite declined. Answering from the cache keeps the value identical,
		/// and the fallback combines with the very constant the cache stores so the two cannot drift apart.
		/// </remarks>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static int ThingHashOffset(Thing thing)
		{
			if (!ThingPhaseGate.Active)
				return Gen.HashCombineInt(thing.thingIDNumber, ThingPhaseCache.HashConstant);
			return thing.PhaseCache().Hash;
		}

		/// <summary>
		/// Replacement body for <c>Gen.HashOffsetTicks(this Thing)</c>, which every <c>IsHashIntervalTick</c>
		/// overload on a thing goes through, plus <c>IsNestedHashIntervalTick</c>.
		/// </summary>
		/// <remarks>
		/// Replacing the body instead of the 233 call sites is what makes this worth doing: the callers keep
		/// their own constant divisors, which the JIT already turns into a multiply, and only the hash
		/// disappears. The tick comes from <see cref="TickCache"/>, which is where most of what is left of
		/// this body's cost went: one field load instead of the two property hops vanilla takes.
		/// </remarks>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static int ThingHashOffsetTicks(Thing thing)
		{
			var tick = TickCache.TicksGame;
			if (!ThingPhaseGate.Active)
				return tick + Gen.HashCombineInt(thing.thingIDNumber, ThingPhaseCache.HashConstant);
			return tick + thing.PhaseCache().Hash;
		}

		/// <summary>
		/// Replacement body for <c>Gen.HashOffsetTicks(this Map)</c>, the route both
		/// <c>IsHashIntervalTick(this Map, ...)</c> overloads take.
		/// </summary>
		/// <remarks>
		/// A map has no cached phase, so the only thing shortened is the tick read; the hash stays the vanilla
		/// extension call, which the JIT turns into the same constant combine.
		/// </remarks>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static int MapHashOffsetTicks(Map map)
		{
			return TickCache.TicksGame + map.uniqueID.HashOffset();
		}

		/// <summary>
		/// Replacement body for <c>Gen.HashOffsetTicks(this WorldObject)</c>, shared by both
		/// <c>IsHashIntervalTick</c> overloads on a world object.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static int WorldObjectHashOffsetTicks(WorldObject worldObject)
		{
			return TickCache.TicksGame + worldObject.ID.HashOffset();
		}

		/// <summary>
		/// Replacement body for <c>Gen.HashOffsetTicks(this Faction)</c>.
		/// </summary>
		/// <remarks>
		/// Vanilla keys this overload on <c>randomKey</c> rather than on the faction's load id, so the
		/// replacement has to as well.
		/// </remarks>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static int FactionHashOffsetTicks(Faction faction)
		{
			return TickCache.TicksGame + faction.randomKey.HashOffset();
		}

		/// <summary>
		/// Replacement body for <c>GenTicks.IsTickInterval(int period)</c>, the overload without an offset.
		/// </summary>
		/// <remarks>
		/// Specializes the same two periods the offset overload does, for the same reason: a literal divisor
		/// becomes a multiply-high. Everything else keeps the vanilla expression, including how a zero period
		/// throws.
		/// </remarks>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool IsTickInterval(int period)
		{
			var tick = TickCache.TicksGame;
			if (!TickIntervalGate.Active)
				return tick % period == 0;
			if (period == 15)
				return tick % 15 == 0;
			if (period == 1)
				return true;
			return tick % period == 0;
		}

		/// <summary>
		/// Replacement for the second half of the normal ticker's interval condition.
		/// </summary>
		/// <remarks>
		/// Kept to one branch plus the call into <see cref="ThingPhaseCache.IsDue"/> so it inlines into
		/// <c>Thing.DoTick</c>. The option-off branch costs nothing at run time because the gate is a folded
		/// <c>static readonly</c>; <see cref="ThingTickDueVanilla"/> is inlineable for the same reason, so a
		/// thing ticked while the option is off ends up with the vanilla expression inlined at the call site
		/// rather than behind an extra call.
		/// </remarks>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool ThingTickDue(Thing thing, int num)
		{
			if (!ThingPhaseGate.Active)
				return ThingTickDueVanilla(thing, num);
			return ThingPhaseCache.IsDue(thing, num);
		}

		/// <summary>
		/// Replacement for the second half of the normal ticker's interval condition when a foreign patch
		/// changes a tick-rate getter.
		/// </summary>
		/// <remarks>
		/// Same shape as <see cref="ThingTickDue"/>, but goes through <see cref="ThingPhaseCache.IsDueSafe"/>,
		/// which keeps the vanilla <c>tickDelta &gt;= num</c> half so a rate that shrinks from a large
		/// off-screen value fires on the next call instead of finishing the old countdown.
		/// </remarks>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool ThingTickDueSafe(Thing thing, int num)
		{
			if (!ThingPhaseGate.Active)
				return ThingTickDueVanilla(thing, num);
			return ThingPhaseCache.IsDueSafe(thing, num);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static bool ThingTickDueVanilla(Thing thing, int num)
		{
			return thing.tickDelta >= num || GenTicks.IsTickInterval(thing.UpdateRateTickOffset, num);
		}

		public static List<Building> AllBuildingsColonistOfDef(ListerBuildings lister, ThingDef def)
		{
			if (PrepatcherState.ListerBuildingsActive)
				return ListerBuildingsCache.GetAllBuildingsColonistOfDef(lister, def);

			var result = ListerBuildings.allBuildingsColonistOfDefResult;
			result.Clear();
			if (def == null)
				return result;

			for (var i = 0; i < lister.allBuildingsColonist.Count; i++)
			{
				var building = lister.allBuildingsColonist[i];
				if (building.def == def)
					result.Add(building);
			}
			return result;
		}

		public static bool ColonistsHaveBuilding(ListerBuildings lister, ThingDef def)
		{
			if (PrepatcherState.ListerBuildingsActive)
				return ListerBuildingsCache.ColonistsHaveBuilding(lister, def);

			if (def == null)
				return false;
			for (var i = 0; i < lister.allBuildingsColonist.Count; i++)
			{
				if (lister.allBuildingsColonist[i].def == def)
					return true;
			}
			return false;
		}

		public static bool ColonistsHaveBuildingWithPowerOn(ListerBuildings lister, ThingDef def)
		{
			if (PrepatcherState.ListerBuildingsActive)
				return ListerBuildingsCache.ColonistsHaveBuildingWithPowerOn(lister, def);
			if (def == null)
				return false;

			var buildings = AllBuildingsColonistOfDef(lister, def);
			for (var i = 0; i < buildings.Count; i++)
			{
				var power = buildings[i].TryGetComp<CompPowerTrader>();
				if (power == null || power.PowerOn)
					return true;
			}
			return false;
		}

		public static List<ImmunityHandler.ImmunityInfo> NeededImmunitiesNow(ImmunityHandler handler)
		{
			return ImmunityCache.NeededImmunitiesNow(handler);
		}

		/// <summary>
		/// Guard fast path for <c>ThoughtHandler.TotalOpinionOffset</c>. Returns true when the one-pass
		/// opinion scan handled the call; false leaves the untouched original body to run.
		/// </summary>
		public static bool TryTotalOpinionOffset(ThoughtHandler handler, Pawn otherPawn, out int result)
		{
			if (!PrepatcherState.SocialOpinionActive)
			{
				result = 0;
				return false;
			}
			result = SocialOpinionHelper.TotalOpinionOffset(handler, otherPawn);
			return true;
		}

		/// <summary>
		/// Guard fast path for <c>SituationalThoughtHandler.TryCreateSocialThought</c>. Returns true when
		/// the duplicated state query was skipped; false leaves the untouched original body to run.
		/// </summary>
		public static bool TryCreateSocialThought(SituationalThoughtHandler handler, ThoughtDef def,
			Pawn otherPawn, out Thought_SituationalSocial result)
		{
			if (!PrepatcherState.SocialOpinionActive)
			{
				result = null;
				return false;
			}
			result = SocialOpinionHelper.TryCreateSocialThought(handler, def, otherPawn);
			return true;
		}

		public static float TotalMoodOffset(ThoughtHandler handler)
		{
			return PrepatcherState.MoodTotalOffsetActive
				? MoodTotalOffsetHelper.TotalMoodOffset(handler)
				: MoodTotalOffsetHelper.VanillaTotalMoodOffset(handler);
		}

		public static float LoverBaseMoodOffset(Thought_OpinionOfMyLover thought)
		{
			return PrepatcherState.LoverOpinionActive
				? LoverOpinionReuseHelper.FastBaseMoodOffset(thought)
				: LoverOpinionReuseHelper.VanillaBaseMoodOffset(thought);
		}

		public static ThoughtState LoverCurrentStateInternal(ThoughtWorker_OpinionOfMyLover worker, Pawn p)
		{
			return PrepatcherState.LoverOpinionActive
				? LoverOpinionReuseHelper.FastCurrentStateInternal(worker, p)
				: LoverOpinionReuseHelper.VanillaCurrentStateInternal(worker, p);
		}

		public static IEnumerable<Thing> PotentialWorkThingsGlobal(WorkGiver_Scanner scanner, Pawn pawn)
		{
			if (!PrepatcherState.RefuelCandidatesActive ||
				!(scanner is WorkGiver_Refuel) ||
				pawn == null ||
				pawn.Map == null)
				return null;

			return RefuelWorkCandidates.GetCandidates(pawn.Map, scanner);
		}

		/// <summary>
		/// Replacement body for <c>ThingWithComps.Tick</c>. The cache answers the whole method when it
		/// can skip at least one comp; otherwise the vanilla loop runs unchanged.
		/// </summary>
		// The two vanilla lists are read through the publicized reference directly
		// (tracker.verbs / verb.maintainedEffecters); List<T>._version goes through the shared
		// CollectionVersion UnsafeAccessor. The hot path is written out in TryVerbsTickFastPath below
		// so no helper wrapper is between the guard body and these reads.

		/// <summary>
		/// Guard fast path for <c>VerbTracker.VerbsTick</c>. Returns true when the fast path handled the
		/// tracker and the vanilla loop must be skipped; returns false so the untouched original body runs.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The original body is preserved as the fallback: it walks the same private list with the same call,
		/// so anything the shortcut declines still behaves exactly as before.
		/// </para>
		/// <para>
		/// The whole hot path is written out in this one method on purpose. The guard is emitted as a single
		/// call, and every helper the path needs (list read, plan check, version, effecter count) is inlined
		/// by hand: with one or two idle verbs per tracker a single extra wrapper call is the size of the work
		/// the shortcut saves. The only call left besides busy verbs' <c>VerbTick</c> is <see cref="VerbTrackSkip.Audit"/>,
		/// which runs only when the plan is invalid.
		/// </para>
		/// </remarks>
		public static bool TryVerbsTickFastPath(VerbTracker tracker)
		{
			var verbs = tracker.verbs;
			if (verbs == null)
				return true;

			// Half of all VerbsTick calls in practice are on trackers whose list was never built
			// (native verbs, idle ability/equipment trackers). The null check above is the entire
			// vanilla body for those, so they never reach the plan validation.
			// A static readonly latch: the option requires a restart, so CoreCLR can fold this read
			// into a constant and the branch disappears from the optimized body.
			if (VerbTickGate.Active)
			{
				ref var plan = ref PrepatcherFields.VerbPlan(tracker);
				// A fresh plan has a null Source and verbs is never null here, so the reference check
				// alone triggers the first audit. Reference plus _version is then the complete
				// signature of the list state: Add/Remove/Insert/Clear and indexer writes all bump
				// _version, so a count change cannot hide behind an unchanged version.
				if (!ReferenceEquals(plan.Source, verbs) || plan.Version != CollectionVersion.ListVersion(verbs))
				{
					plan.Source = verbs;
					plan.Version = CollectionVersion.ListVersion(verbs);
					plan.Mode = VerbTrackSkip.Audit(verbs, verbs.Count);
				}

				if (plan.Mode == VerbTrackSkip.ModeAllMelee)
				{
					// Every verb is vanilla melee, so none of them can be bursting or holding an
					// effecter at a tick boundary: the cast runs to completion inside the call that
					// started it. Nothing is read and nothing is called.
					return true;
				}

				if (plan.Mode == VerbTrackSkip.ModeScan)
				{
					// Same order and same visibility as the vanilla loop, including re-reading Count:
					// a verb's tick can end up rebuilding the list, and vanilla stops at whatever
					// count it sees then. IsActive is inlined: the two fields are exactly what the
					// vanilla body tests before it can do any work, so a false means the call would
					// have returned immediately.
					for (var i = 0; i < verbs.Count; i++)
					{
						var verb = verbs[i];
						if (verb.state == VerbState.Bursting || verb.maintainedEffecters.Count > 0)
							verb.VerbTick();
					}
					return true;
				}
			}

			return false;
		}

		/// <summary>
		/// Replacement body for <c>Thing.Spawned</c>. The hot path is deliberately small so the JIT can
		/// inline it at the six or seven reads in <c>Pawn.Tick</c> and at the first line of
		/// <c>MapHeld</c>, <c>PositionHeld</c> and <c>Suspended</c>.
		/// </summary>
		/// <remarks>
		/// The vanilla getter is dominated by a never-taken <c>Log.ErrorOnce</c> branch with an
		/// interpolated string, which pushes the whole method past the inlining budget. Both the warning
		/// branch and the option-off fallback are marked <see cref="MethodImplOptions.NoInlining"/> so the
		/// cold code cannot be pulled back into the hot body. The log text and key match vanilla exactly.
		/// The option gate is a <c>static readonly</c> latch (see <see cref="SpawnedGate"/>) so CoreCLR
		/// folds it into a constant and no per-read branch survives in the inlined body.
		/// </remarks>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool ThingSpawned(Thing thing)
		{
			if (!SpawnedGate.Active)
				return VanillaThingSpawned(thing);

			if (thing.mapIndexOrState < 0)
				return false;

			var maps = Find.Maps;
			if (maps == null)
				return false;

			if (thing.mapIndexOrState < maps.Count)
				return true;

			return InvalidMapIndex(thing);
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool VanillaThingSpawned(Thing thing)
		{
			if (thing.mapIndexOrState < 0 || Find.Maps == null)
				return false;
			if (thing.mapIndexOrState < Find.Maps.Count)
				return true;

			Log.ErrorOnce($"Thing {thing.ThingID} is associated with invalid map index {thing.mapIndexOrState}",
				LogKeyInvalidMapIndex);
			return false;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool InvalidMapIndex(Thing thing)
		{
			Log.ErrorOnce($"Thing {thing.ThingID} is associated with invalid map index {thing.mapIndexOrState}",
				LogKeyInvalidMapIndex);
			return false;
		}

		/// <summary>
		/// Replacement body for <c>JobDriver.CurToil</c>. The hot path is deliberately small so the JIT
		/// can inline it at the many reads inside <c>JobDriver.DriverTick</c> and the other vanilla
		/// callers; the error log and the option-off fallback are separate cold helpers.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The vanilla getter is 211 IL bytes, of which about 133 are the never-taken error log with
		/// its string array and concatenation, so RyuJIT rejects it as too large to inline. Moving that
		/// branch behind a <see cref="MethodImplOptions.NoInlining"/> helper leaves a small hot body,
		/// but on .NET 10 the trimmed helper is still rejected by the discretionary inline heuristic;
		/// the explicit <see cref="MethodImplOptions.AggressiveInlining"/> is what makes the wrapper
		/// collapse into its callers.
		/// </para>
		/// <para>
		/// The option gate is a <c>static readonly</c> latch (see <see cref="CurToilGate"/>) so CoreCLR
		/// folds it into a constant after startup. The check order, null behavior and log text match
		/// vanilla exactly.
		/// </para>
		/// </remarks>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static Toil JobDriverCurToil(JobDriver driver)
		{
			if (!CurToilGate.Active)
				return VanillaJobDriverCurToil(driver);

			var index = driver.curToilIndex;
			var job = driver.job;
			if (index < 0 || job == null)
				return null;

			// Pawn.CurJob is `jobs?.curJob`; reading the field directly drops one null test.
			// A driver with an assigned job always has its tracker, and a mod that patches
			// Pawn.CurJob makes CheckFastCurToil disable this option.
			if (driver.pawn.jobs.curJob != job)
				return null;

			var toils = driver.toils;
			if (index >= toils.Count)
				return InvalidCurToil(driver);

			return toils[index];
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static Toil VanillaJobDriverCurToil(JobDriver driver)
		{
			if (driver.curToilIndex < 0 || driver.job == null || driver.pawn.CurJob != driver.job)
				return null;
			if (driver.curToilIndex >= driver.toils.Count)
			{
				Log.Error(driver.pawn?.ToString() + " with job " + driver.pawn.CurJob?.ToString() +
					" tried to get CurToil with curToilIndex=" + driver.curToilIndex + " but only has " +
					driver.toils.Count + " toils.");
				return null;
			}
			return driver.toils[driver.curToilIndex];
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static Toil InvalidCurToil(JobDriver driver)
		{
			Log.Error(driver.pawn?.ToString() + " with job " + driver.pawn.CurJob?.ToString() +
				" tried to get CurToil with curToilIndex=" + driver.curToilIndex + " but only has " +
				driver.toils.Count + " toils.");
			return null;
		}

		/// <summary>
		/// Replacement body for <c>JobDriver.HaveCurToil</c>. The vanilla body is 58 IL bytes and calls
		/// <c>List&lt;T&gt;.get_Count</c> and <c>Pawn.CurJob</c>, which is still enough for the .NET 10
		/// inline heuristic to leave it as a call; the replacement is force-inlined instead.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool JobDriverHaveCurToil(JobDriver driver)
		{
			if (!CurToilGate.Active)
				return VanillaJobDriverHaveCurToil(driver);

			var index = driver.curToilIndex;
			if (index >= 0 && index < driver.toils.Count && driver.job != null)
				return driver.pawn.jobs.curJob == driver.job;
			return false;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool VanillaJobDriverHaveCurToil(JobDriver driver)
		{
			if (driver.curToilIndex >= 0 && driver.curToilIndex < driver.toils.Count && driver.job != null)
				return driver.pawn.CurJob == driver.job;
			return false;
		}

		/// <summary>Replacement body for <c>ThingWithComps.Tick</c>.</summary>
		public static void ThingCompTick(ThingWithComps thing)
		{
			if (ThingCompTickCache.Tick(thing))
				return;

			var comps = thing.comps;
			if (comps == null)
				return;

			var count = comps.Count;
			for (var i = 0; i < count; i++)
				comps[i].CompTick();
		}

		/// <summary>Replacement body for <c>ThingWithComps.TickInterval</c>.</summary>
		public static void ThingCompTickInterval(ThingWithComps thing, int delta)
		{
			if (ThingCompTickCache.TickInterval(thing, delta))
				return;

			var comps = thing.comps;
			if (comps == null)
				return;

			var count = comps.Count;
			for (var i = 0; i < count; i++)
				comps[i].CompTickInterval(delta);
		}

		/// <summary>Replacement body for <c>ThingWithComps.TickRare</c>.</summary>
		public static void ThingCompTickRare(ThingWithComps thing)
		{
			if (ThingCompTickCache.TickRare(thing))
				return;

			var comps = thing.comps;
			if (comps == null)
				return;

			var count = comps.Count;
			for (var i = 0; i < count; i++)
				comps[i].CompTickRare();
		}

		/// <summary>Replacement body for <c>ThingWithComps.TickLong</c>.</summary>
		public static void ThingCompTickLong(ThingWithComps thing)
		{
			if (ThingCompTickCache.TickLong(thing))
				return;

			var comps = thing.comps;
			if (comps == null)
				return;

			var count = comps.Count;
			for (var i = 0; i < count; i++)
				comps[i].CompTickLong();
		}

		/// <summary>
		/// Replacement body for <c>HediffWithComps.PostTick</c>. The cache applies the accumulated
		/// severity itself when it runs, so the fallback here is the exact vanilla body.
		/// </summary>
		public static void HediffPostTick(HediffWithComps hediff)
		{
			if (HediffCompTickCache.PostTick(hediff))
				return;

			var comps = hediff.comps;
			if (comps == null)
				return;

			var severityAdjustment = 0f;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompPostTick(ref severityAdjustment);
			if (severityAdjustment != 0f)
				hediff.Severity += severityAdjustment;
		}

		/// <summary>Replacement body for <c>HediffWithComps.PostTickInterval</c>.</summary>
		public static void HediffPostTickInterval(HediffWithComps hediff, int delta)
		{
			if (HediffCompTickCache.PostTickInterval(hediff, delta))
				return;

			var comps = hediff.comps;
			if (comps == null)
				return;

			var severityAdjustment = 0f;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompPostTickInterval(ref severityAdjustment, delta);
			if (severityAdjustment != 0f)
				hediff.Severity += severityAdjustment;
		}

		/// <summary>
		/// Replacement body for <c>Pawn_HealthTracker.HealthTick</c>. The fast path reads the gate once
		/// and handles the whole hediff loop; any decline or helper exception falls back to the
		/// vanilla-equivalent body, so observable behavior stays vanilla when the path cannot run.
		/// </summary>
		public static void HealthTick(Pawn_HealthTracker tracker)
		{
			if (HediffCompTickGate.Active)
			{
				try
				{
					if (HediffTickFastPath.TryRunTick(tracker))
						return;
				}
				catch (Exception ex)
				{
					YaOptMod.Error("YaOpt HealthTick fast path failed: " + ex);
				}
			}

			HediffTickFastPath.RunVanillaTick(tracker);
		}

		/// <summary>
		/// Branch target inserted into <c>Pawn_HealthTracker.HealthTickInterval</c>. Returns
		/// <see cref="HediffTickFastPath.Fallback"/> so the inserted IL keeps the original loop when the
		/// gate is closed or the fast path declines; <see cref="HediffTickFastPath.DoneContinue"/> and
		/// <see cref="HediffTickFastPath.DoneReturn"/> tell the branch where to go instead.
		/// </summary>
		public static int HealthTickIntervalFast(Pawn_HealthTracker tracker, int delta)
		{
			if (!HediffCompTickGate.Active)
				return HediffTickFastPath.Fallback;

			try
			{
				return HediffTickFastPath.RunTickInterval(tracker, delta);
			}
			catch (Exception ex)
			{
				// The walk is self-contained; if anything still escapes after it started, the original
				// loop must not be rerun over hediffs already interval-ticked. Return the post-sweep state
				// instead of Fallback.
				YaOptMod.Error("YaOpt HealthTickInterval fast path failed: " + ex);
				return tracker.Dead ? HediffTickFastPath.DoneReturn : HediffTickFastPath.DoneContinue;
			}
		}

		/// <summary>
		/// Replacement body for <c>Ideo.IdeoTick</c>. The cache walks only the precepts whose runtime type
		/// overrides <c>Tick</c>; every other state keeps the vanilla loop.
		/// </summary>
		public static void IdeoTick(Ideo ideo)
		{
			if (!PreceptTickCache.TickIdeo(ideo))
			{
				var precepts = ideo.precepts;
				if (precepts != null)
				{
					// The base-precept filter can be closed by a foreign patch while the ritual skip
					// stays valid: this loop keeps every precept call, and only skips a ritual body
					// that is provably inert. See PreceptTickCache.CanSkipRitualTick.
					var skipRitual = PreceptTickCache.RitualSkipEnabled();
					var playerHasIdeo = skipRitual && PreceptTickCache.HasPlayerIdeo(ideo);
					for (var i = 0; i < precepts.Count; i++)
					{
						var precept = precepts[i];
						if (skipRitual && precept is Precept_Ritual ritual &&
							PreceptTickCache.CanSkipRitualTick(ritual, ideo, playerHasIdeo))
						{
							continue;
						}
						precept.Tick();
					}
				}
			}

			if (ideo.colonistBelieverCountCached == -1)
				ideo.RecacheColonistBelieverCount();
		}

		/// <summary>
		/// Replacement body for <c>IdeoManager.IdeoManagerTick</c>. Ideoligions with no pawn spawned on
		/// any map are skipped until one arrives; the player's primary ideoligion always ticks.
		/// </summary>
		/// <remarks>
		/// This sits above <see cref="IdeoTick"/> on purpose: a foreign prefix that replaces the
		/// <c>Ideo.IdeoTick</c> loop (for example a per-ideo throttle) never runs for a skipped
		/// ideoligion, so the whole walk including that prefix is saved.
		/// </remarks>
		public static void IdeoManagerTick(IdeoManager manager)
		{
			var ideos = manager.ideos;
			if (ideos == null)
				return;

			if (!PrepatcherState.IdeoLocalHolderActive)
			{
				for (var i = 0; i < ideos.Count; i++)
					ideos[i].IdeoTick();
				return;
			}

			IdeoLocalHolderGate.RefreshIfDue();
			for (var i = 0; i < ideos.Count; i++)
			{
				var ideo = ideos[i];
				if (IdeoLocalHolderGate.HasLocalHolders(ideo))
					ideo.IdeoTick();
			}
		}

		/// <summary>
		/// Replacement body for <c>WorldObject.Tick</c>. The cache walks only the comps that override
		/// <c>CompTick</c>; every other state keeps the vanilla walk.
		/// </summary>
		public static void WorldObjectTick(WorldObject worldObject)
		{
			if (WorldObjectCompTickCache.Tick(worldObject))
				return;

			var comps = worldObject.comps;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompTick();
		}

		/// <summary>
		/// Replacement body for <c>WorldObject.TickInterval</c>.
		/// </summary>
		public static void WorldObjectTickInterval(WorldObject worldObject, int delta)
		{
			if (WorldObjectCompTickCache.TickInterval(worldObject, delta))
				return;

			var comps = worldObject.comps;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompTickInterval(delta);
		}

		/// <summary>
		/// Replacement body for <c>WorldObject.UpdateRateTicks</c>. Vanilla answers 15 off the world map and 1
		/// on it; the slow-tick option raises the off-map period.
		/// </summary>
		/// <remarks>
		/// Caravans keep the vanilla period. Their work is delta-scaled, so a longer period conserves total
		/// movement, but the caravan dot on the world map is redrawn every tick and would step in one-second
		/// jumps; they are also a handful of objects, so the ring loses nothing worth the stutter.
		/// </remarks>
		public static int WorldObjectUpdateRateTicks(WorldObject worldObject)
		{
			// First because it is the branch that must never be raised: with the world map drawn, every object
			// runs its interval phase on every call by design.
			if (WorldRendererUtility.WorldSelected)
				return 1;

			if (!WorldObjectPeriodGate.Active || worldObject is Caravan)
				return WorldObjectTickScheduler.VanillaPeriod;

			return WorldObjectTickScheduler.Interval;
		}

		/// <summary>
		/// Replacement body for <c>RegionAndRoomQuery.RegionAt</c>. The fast path reads the grid
		/// directly when nothing is pending rebuild; every other state keeps the vanilla lookup and
		/// the region-type mask.
		/// </summary>
		public static Region RegionAt(IntVec3 c, Map map, RegionType allowedRegionTypes)
		{
			if (!c.InBounds(map))
				return null;

			if (PrepatcherState.RegionQueryFastActive &&
				RegionQueryFast.TryGetCleanRegion(map, c, out var region))
			{
				return region != null && (region.type & allowedRegionTypes) != 0 ? region : null;
			}

			var validRegion = map.regionGrid.GetValidRegionAt(c);
			return validRegion != null && (validRegion.type & allowedRegionTypes) != 0
				? validRegion
				: null;
		}

		/// <summary>
		/// Replacement body for <c>RegionGrid.GetValidRegionAt</c>. The disposed, out-of-bounds and
		/// disabled-updater paths are the vanilla body, including its logging; the fast path only
		/// replaces the rebuild bookkeeping when nothing is pending.
		/// </summary>
		public static Region GetValidRegionAt(RegionGrid grid, IntVec3 c)
		{
			if (grid.disposed)
				return null;

			var map = grid.map;
			if (!c.InBounds(map))
			{
				Log.Error("Tried to get valid region out of bounds at " + c.ToString());
				return null;
			}

			if (PrepatcherState.RegionQueryFastActive &&
				RegionQueryFast.TryGetCleanRegion(map, c, out var region))
			{
				return region;
			}

			if (!map.regionAndRoomUpdater.Enabled && map.regionAndRoomUpdater.AnythingToRebuild)
			{
				Log.Warning("Trying to get valid region at " + c.ToString() +
							" but RegionAndRoomUpdater is disabled. The result may be incorrect.");
			}

			map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();

			var result = grid.regionGrid[map.cellIndices.CellToIndex(c)];
			return result != null && result.valid ? result : null;
		}

		/// <summary>
		/// Replacement body for <c>RegionAndRoomQuery.RoomAt</c>. Same answer as
		/// <c>DistrictAt(c, map, mask)?.Room</c> — the bounds check stays silent like <c>RegionAt</c> —
		/// but the cell is read through the flattened grid lookup instead of
		/// <c>RoomAt</c> -> <c>DistrictAt</c> -> <c>RegionAt</c> -> <c>GetValidRegionAt</c>.
		/// </summary>
		/// <remarks>
		/// The fallback goes straight to <c>GetValidRegionAt</c>: the caller is already known to be
		/// in bounds, and that body keeps the disposed, disabled-updater and logging paths intact.
		/// </remarks>
		public static Room RoomAt(IntVec3 c, Map map, RegionType allowedRegionTypes)
		{
			if (!c.InBounds(map))
				return null;

			if (PrepatcherState.RegionQueryFastActive &&
				RegionQueryFast.TryGetCleanRegion(map, c, out var region))
			{
				return RegionQueryFast.RoomFromRegion(region, allowedRegionTypes);
			}

			return RegionQueryFast.RoomFromRegion(map.regionGrid.GetValidRegionAt(c), allowedRegionTypes);
		}

		/// <summary>
		/// Replacement body for <c>RegionAndRoomQuery.GetRoom(Thing, RegionType)</c>. A spawned thing
		/// answers from its own position, which is exactly what <c>SpawnedParentOrMe</c> returns for
		/// it, so the holder walk only runs for things that are not on a map.
		/// </summary>
		public static Room GetRoom(Thing thing, RegionType allowedRegionTypes)
		{
			if (PrepatcherState.RegionQueryFastActive && thing.Spawned)
			{
				IntVec3 c = thing.Position;
				Map map = thing.Map;
				if (c.InBounds(map) &&
					RegionQueryFast.TryGetCleanRegion(map, c, out var region))
				{
					return RegionQueryFast.RoomFromRegion(region, allowedRegionTypes);
				}
			}

			Thing holder = thing.SpawnedParentOrMe;
			if (holder == null)
				return null;

			District district = RegionAndRoomQuery.DistrictAt(holder.Position, holder.Map, allowedRegionTypes);
			return district != null ? district.Room : null;
		}

		/// <summary>
		/// Replacement body for <c>Pawn.IsShambler</c>. The cached answer is a single injected field
		/// read; the vanilla hediff scan stays as the fallback when the cache is off or the field was
		/// not injected.
		/// </summary>
		/// <remarks>
		/// A load-time replacement is used instead of a Harmony prefix because the getter is a hot,
		/// tiny property: <c>GenHostility.HostileTo</c> reads it twice per pair, so the prefix wrapper
		/// both cost more than the list scan it replaced and stopped the getter from being inlined at
		/// those call sites.
		/// </remarks>
		public static bool IsShambler(Pawn pawn)
		{
			return PawnShamblerCache.IsShambler(pawn);
		}

		/// <summary>
		/// Replacement body for <c>WorkGiverDef.Worker</c>. The hit path is the vanilla one — a null
		/// check on <c>workerInt</c> — and the tolerance only engages when the class cannot be created.
		/// </summary>
		/// <remarks>
		/// Neither <c>ConfigErrors</c> implementation validates the worker type in 1.7, so a def whose
		/// class is missing or unconstructible turns into an exception the moment a pawn looks for a
		/// job. A load-time body replacement keeps the cost at one field read: the prefix and finalizer
		/// this replaces made every access to the getter non-inlineable, and a finalizer additionally
		/// wrapped the whole method in an exception handler.
		/// <para>
		/// Construction goes through <see cref="DefWorkerFactory"/> rather than
		/// <c>Activator.CreateInstance</c>: running the activator from this assembly lets mods that
		/// trust only vanilla callers reject the construction (see the factory's remarks).
		/// </para>
		/// </remarks>
		public static WorkGiver WorkGiverWorker(WorkGiverDef def)
		{
			var worker = def.workerInt;
			if (worker != null)
				return worker;

			if (!PrepatcherState.DefWorkerValidationActive)
			{
				worker = (WorkGiver)DefWorkerFactory.Create(def.giverClass);
				worker.def = def;
				def.workerInt = worker;
				return worker;
			}

			if (def.giverClass == null)
				return DisableWorkGiver(def, null);

			try
			{
				worker = (WorkGiver)DefWorkerFactory.Create(def.giverClass);
			}
			catch (Exception exception)
			{
				// Only a failed construction is swallowed; the def becomes inert instead of fatal.
				return DisableWorkGiver(def, exception);
			}

			worker.def = def;
			def.workerInt = worker;
			return worker;
		}

		/// <summary>
		/// Replacement body for <c>IncidentDef.Worker</c>; same reasoning as
		/// <see cref="WorkGiverWorker"/>.
		/// </summary>
		public static IncidentWorker IncidentDefWorker(IncidentDef def)
		{
			var worker = def.workerInt;
			if (worker != null)
				return worker;

			if (!PrepatcherState.DefWorkerValidationActive)
			{
				worker = (IncidentWorker)DefWorkerFactory.Create(def.workerClass);
				worker.def = def;
				def.workerInt = worker;
				return worker;
			}

			if (def.workerClass == null)
				return DisableIncidentWorker(def, null);

			try
			{
				worker = (IncidentWorker)DefWorkerFactory.Create(def.workerClass);
			}
			catch (Exception exception)
			{
				return DisableIncidentWorker(def, exception);
			}

			worker.def = def;
			def.workerInt = worker;
			return worker;
		}

		/// <summary>
		/// Replacement body for <c>PawnRenderNodeProperties.Worker</c>. Vanilla's getter calls
		/// <c>GenWorker&lt;PawnRenderNodeWorker&gt;.Get(workerClass)</c> on every access even though
		/// <c>EnsureInitialized()</c> already stores the instance in <c>workerInt</c>; the hit path here is that
		/// one field read.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The fallback does not write <c>workerInt</c>: a render worker can read the getter on a worker
		/// thread, and publishing into <c>GenWorker</c>'s plain dictionary from there is not thread-safe.
		/// The result is still the instance vanilla would have returned, and once the main thread has run
		/// <c>EnsureInitialized</c> the fallback never runs again.
		/// </para>
		/// <para>
		/// The body replacement is installed at load time, before settings exist, so the enabled check is
		/// made here through <see cref="PrepatcherState.PawnRenderNodeWorkerActive"/>. When the option is off
		/// or the replacement did not install, this runs the vanilla <c>GenWorker.Get</c> expression.
		/// </para>
		/// </remarks>
		public static PawnRenderNodeWorker PawnRenderNodeWorker(PawnRenderNodeProperties props)
		{
			if (!PrepatcherState.PawnRenderNodeWorkerActive)
				return GenWorker<PawnRenderNodeWorker>.Get(props.workerClass);

			var worker = props.workerInt;
			if (worker != null)
				return worker;

			return GenWorker<PawnRenderNodeWorker>.Get(props.workerClass);
		}

		/// <summary>
		/// Replaces a broken worker with a no-op and reports it as a permanent, player-visible change
		/// rather than as a swallowed exception.
		/// </summary>
		/// <remarks>
		/// The losing symptom of this fallback is silence: the def keeps loading, no pawn is ever given
		/// the work, and nothing else in the log mentions it. Players then file the report against
		/// whichever mod they suspect, so the line has to name the def, the owning content pack, the
		/// exception and the consequence in one entry, and it has to sit in the red section where
		/// support requests actually get read.
		/// </remarks>
		private static WorkGiver DisableWorkGiver(WorkGiverDef def, Exception exception)
		{
			// Read the declared class before the swap below overwrites it, so the log names the mod's type.
			var declaredClass = def.giverClass;
			var fallback = new WorkGiver_AlwaysSkip { def = def };
			def.giverClass = typeof(WorkGiver_AlwaysSkip);
			def.workerInt = fallback;

			_disabledWorkGiverCount++;
			var defName = def.defName ?? "null";
			var modName = def.modContentPack?.Name ?? "null";
			var reason = exception == null
				? "the def declares no giverClass"
				: $"creating {declaredClass?.FullName ?? "null"} threw {exception.GetType().Name}: {exception.Message}";
			Log.ErrorOnce(
				$"[YaOpt] Work type permanently disabled — WorkGiverDef '{defName}' from mod '{modName}': {reason}."
				+ Environment.NewLine
				+ "No pawn will ever be given this work again this session: YaOpt swapped in a no-op worker so that the same "
				+ "exception is not thrown again on every job search. If a feature of '" + modName + "' silently never happens "
				+ "(nothing is hauled, refuelled, restocked, built, treated or cleaned by that work type), this line is the "
				+ "reason — report it to that mod's author. Vanilla behaviour would be to throw on every job search instead."
				+ Environment.NewLine
				+ $"WorkGiverDefs disabled so far this session: {_disabledWorkGiverCount}."
				+ (exception == null ? string.Empty : Environment.NewLine + exception),
				LogKeyWorkGiver + def.index);
			return fallback;
		}

		private static IncidentWorker DisableIncidentWorker(IncidentDef def, Exception exception)
		{
			// Read the declared class before the swap below overwrites it, so the log names the mod's type.
			var declaredClass = def.workerClass;
			var fallback = new IncidentWorker_AlwaysSkip { def = def };
			def.workerClass = typeof(IncidentWorker_AlwaysSkip);
			def.workerInt = fallback;

			_disabledIncidentWorkerCount++;
			var defName = def.defName ?? "null";
			var modName = def.modContentPack?.Name ?? "null";
			var reason = exception == null
				? "the def declares no workerClass"
				: $"creating {declaredClass?.FullName ?? "null"} threw {exception.GetType().Name}: {exception.Message}";
			Log.ErrorOnce(
				$"[YaOpt] Incident permanently disabled — IncidentDef '{defName}' from mod '{modName}': {reason}."
				+ Environment.NewLine
				+ "This event can never fire again this session: YaOpt swapped in a no-op worker so that the same exception is "
				+ "not thrown again on every incident check. If an event from '" + modName + "' silently never happens, this line "
				+ "is the reason — report it to that mod's author. Vanilla behaviour would be to throw on every incident check instead."
				+ Environment.NewLine
				+ $"IncidentDefs disabled so far this session: {_disabledIncidentWorkerCount}."
				+ (exception == null ? string.Empty : Environment.NewLine + exception),
				LogKeyIncident + def.index);
			return fallback;
		}
	}
}