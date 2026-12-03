using System.Collections.Generic;
using System.Runtime.CompilerServices;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using YaOpt.Prepatch;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Evaluates a job driver's fail and end conditions periodically instead of on every tick.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>JobDriver.CheckCurrentToilEndOrFail</c> walks <c>globalFailConditions</c> and the current
	/// toil's <c>endConditions</c> on every <c>DriverTick</c>. The probe capture in
	/// <c>.analysis/1.7-DRIVER-SCHEDULER-ANALYSIS.md</c> measures 72,498 evaluations per window of
	/// which only about 4.4 return a non-<c>Ongoing</c> result: the conditions almost always confirm
	/// that the job may continue, and most of them read configuration state (bed ownership, storage
	/// settings, the research project) that does not change between ticks.
	/// </para>
	/// <para>
	/// This helper samples those conditions at a bounded interval. The driver body still runs every
	/// tick, so <c>ticksLeftThisToil</c>, <c>debugTicksSpentThisToil</c>, <c>tickAction</c>,
	/// <c>preTickActions</c>, <c>job.mote</c> and <c>DriverTickInterval</c> are untouched; only the
	/// tick at which a failing condition ends the job is delayed, by at most <c>K</c> ticks. <c>K</c>
	/// is derived from the pawn's own update rate, forced to 1 for drafted, mental-state, combat and
	/// ingestion jobs, and kept short for unknown modded jobs. The state lives on the driver
	/// instance, which is not pooled, and a zero value means "due", so it needs no scribe support.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptDriverConditionCadence"/>
	/// <seealso cref="Patches.Verse_AI_JobDriver_CheckCurrentToilEndOrFail"/>
	public static class DriverConditionCadence
	{
		/// <summary>
		/// Per-driver cadence state, injected by the Prepatcher. A zero <see cref="K"/> means the
		/// toil has not been classified yet and is treated like <c>K = 1</c>.
		/// </summary>
		public struct State
		{
			/// <summary>Absolute tick at which the conditions may be evaluated again.</summary>
			public int NextCheckTick;

			/// <summary>Sampling interval in ticks. Zero means unclassified.</summary>
			public byte K;
		}

		private const int IdleMinK = 4;
		private const int IdleMaxK = 30;
		private const int ActiveMinK = 2;
		private const int ActiveMaxK = 8;
		private const int ModMinK = 2;
		private const int ModMaxK = 4;

		/// <summary>Job defs that reported an error recovery and were demoted to <c>K = 1</c>.</summary>
		private static readonly HashSet<JobDef> _demoted = new HashSet<JobDef>();

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static int Now()
		{
			return TickCache.Active ? TickCache.Ticks : GenTicks.TicksGame;
		}

		/// <summary>
		/// Marks the conditions as due. Called when a toil begins so its first check runs on the same
		/// tick as vanilla instead of waiting for the previous interval to expire.
		/// </summary>
		internal static void ForceDue(JobDriver driver)
		{
			ref var state = ref driver.DriverCondCadence();
			state.NextCheckTick = 0;
		}

		/// <summary>
		/// Returns true when the condition list should be evaluated on this call. Returning false
		/// from the prefix is exactly "every condition still reports Ongoing".
		/// </summary>
		internal static bool ShouldEvaluate(JobDriver driver)
		{
			ref var state = ref driver.DriverCondCadence();
			var k = state.K;

			// Unclassified or critical: keep the vanilla every-tick behaviour.
			if (k <= 1)
				return true;

			var now = Now();
			if (now < state.NextCheckTick)
				return false;

			state.NextCheckTick = now + k;
			return true;
		}

		/// <summary>
		/// Recomputes <c>K</c> after a toil advance. Runs after <c>initAction</c>, so a mod that adds
		/// a tick action or an end condition while initialising the toil is seen here.
		/// </summary>
		internal static void Classify(JobDriver driver)
		{
			// A deferred advance (ToilRecursionGuard or any prefix that skipped the body) leaves
			// wantBeginNextToil set; the toil did not change, so the existing K stays.
			if (driver.wantBeginNextToil)
				return;

			ref var state = ref driver.DriverCondCadence();
			var k = ComputeK(driver);
			state.K = (byte)k;
			state.NextCheckTick = Now() + k;
		}

		/// <summary>
		/// Permanently drops a job def to <c>K = 1</c> after an error recovery, so a modded
		/// condition that throws once is checked every tick from then on.
		/// </summary>
		internal static void Demote(JobDriver driver, Pawn pawn)
		{
			var def = driver?.job?.def ?? pawn?.CurJob?.def;
			if (def == null || !_demoted.Add(def))
				return;

			YaOptMod.Warning(
				$"Driver condition cadence: {def.defName} reported an error recovery; " +
				"its conditions will be checked every tick for the rest of this session.");
		}

		private static int ComputeK(JobDriver driver)
		{
			var pawn = driver.pawn;
			var job = driver.job;
			if (pawn == null || job == null || pawn.CurJob != job)
				return 1;

			var def = job.def;
			if (def == null || IsCritical(pawn, def) || _demoted.Contains(def))
				return 1;

			var overrideK = OverrideK(def);
			if (overrideK > 0)
				return overrideK;

			var rate = pawn.UpdateRateTicks;
			if (rate < 1)
				rate = 1;

			// Unknown modded jobs get a short, fixed bound: the delay stays under about 0.1 s while
			// still removing most evaluations. Vanilla jobs follow the pawn's own update rate.
			if (def.modContentPack == null || !def.modContentPack.IsCoreMod)
				return Mathf.Clamp(rate, ModMinK, ModMaxK);

			// TryActuallyStartNextToil can end the job and clear its toils before this postfix
			// unwinds. The driver then still holds the old job, and a job instance that was returned
			// to the pool can be reused for the new current job, so pawn.CurJob == job can be true
			// again while curToilIndex is past the now empty toils list. HaveCurToil checks the job
			// identity and the index bounds without CurToil's error log.
			if (!driver.HaveCurToil)
				return 1;

			var toil = driver.CurToil;
			if (toil == null)
				return 1;

			var active = toil.tickAction != null
				|| (toil.preTickActions != null && toil.preTickActions.Count > 0)
				|| job.mote != null;

			return active
				? Mathf.Clamp(rate / 2, ActiveMinK, ActiveMaxK)
				: Mathf.Clamp(rate, IdleMinK, IdleMaxK);
		}

		private static bool IsCritical(Pawn pawn, JobDef def)
		{
			if (pawn.Drafted || pawn.InMentalState)
				return true;

			return def == JobDefOf.Wait_Combat
				|| def == JobDefOf.AttackMelee
				|| def == JobDefOf.Flee
				|| def == JobDefOf.Ingest
				|| def == JobDefOf.Carried;
		}

		private static int OverrideK(JobDef def)
		{
			// Jobs whose fail conditions are expensive and whose target can disappear while the job
			// keeps working. The short bound keeps the "target destroyed but the action continues"
			// window small. See section 10.6 of the analysis document.
			if (def == JobDefOf.DoBill || def == JobDefOf.HaulToCell)
				return 2;

			if (def == JobDefOf.LayDown || def == JobDefOf.Research)
				return 4;

			return 0;
		}
	}
}
