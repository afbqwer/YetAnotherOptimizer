using System.Collections.Generic;
using System.Runtime.CompilerServices;
using RimWorld;
using Verse;
using Verse.AI;
using YaOpt.Prepatch;

namespace YaOpt.Helpers
{
	/// <summary>Why <see cref="DriverConditionCadence"/> pinned a job def to every-tick checks.</summary>
	/// <remarks>
	/// Recorded on every classification so a def showing <c>avgK 1.00</c> in the probe dump says
	/// which early return produced it instead of leaving the reader to guess.
	/// </remarks>
	internal enum CadencePin
	{
		None = 0,
		/// <summary>Drafted, in a mental state, or a combat/ingestion/carried job.</summary>
		Critical = 1,
		/// <summary>A condition threw twice; pinned for the rest of the session.</summary>
		Demoted = 2,
		/// <summary>A condition threw once; K is 2 until the window expires.</summary>
		SoftDemoted = 3,
		/// <summary>The driver no longer owns <c>job</c>, so nothing can be classified.</summary>
		StaleJob = 4,
		/// <summary>The job ended before this postfix unwound.</summary>
		NoCurToil = 5,
		/// <summary>Toils exist but the index is out of range.</summary>
		NoToil = 6,
		/// <summary>Not a core def; gets the short fixed bound.</summary>
		Modded = 7,
		/// <summary>The advance was deferred (recursion guard); the toil did not change.</summary>
		Deferred = 8,
		/// <summary>A check ran before any classification; it was classified on the spot.</summary>
		Unclassified = 9,
		/// <summary>The toil has no end condition and the job has no global fail condition.</summary>
		EmptyConditions = 10
	}

	/// <summary>
	/// Evaluates a job driver's fail and end conditions periodically instead of on every tick.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>JobDriver.CheckCurrentToilEndOrFail</c> walks <c>globalFailConditions</c> and the current
	/// toil's <c>endConditions</c> on every <c>DriverTick</c>. The probe capture in
	/// <c>.analysis/1.7-AI-TICK-BATCH2-IMPROVEMENT.md</c> measures 72,406 evaluations per window of
	/// which about 4.2 return a non-<c>Ongoing</c> result: the conditions almost always confirm
	/// that the job may continue, and most of them read configuration state (bed ownership, storage
	/// settings, the research project) that does not change between ticks.
	/// </para>
	/// <para>
	/// This helper samples those conditions at a bounded interval. The driver body still runs every
	/// tick, so <c>ticksLeftThisToil</c>, <c>debugTicksSpentThisToil</c>, <c>tickAction</c>,
	/// <c>preTickActions</c>, <c>job.mote</c> and <c>DriverTickInterval</c> are untouched; only the
	/// tick at which a failing condition ends the job is delayed, by at most <c>K</c> ticks.
	/// </para>
	/// <para>
	/// <c>K</c> is a fixed function of (job def, current toil shape). It deliberately does not read
	/// <c>Pawn.UpdateRateTicks</c>: that value is <c>GenTicks.GetCameraUpdateRate</c>, i.e. 1-5 while
	/// the pawn is on screen and 15 otherwise, so it would make the delay depend on where the camera
	/// happens to be and on whether the map is the current one. It also gates
	/// <c>Thing.TickInterval</c>, not <c>Tick</c>, so <c>DriverTick</c> would still run every tick
	/// and <c>K</c> would be a plain added delay, not a divisor on an existing throttle. A fixed
	/// table keeps the bound at 0.03-0.13 s and reproducible across sessions.
	/// </para>
	/// <para>
	/// The state lives on the driver instance, which is not pooled, and a zero value means "due",
	/// so it needs no scribe support.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptDriverConditionCadence"/>
	/// <seealso cref="Patches.Verse_AI_JobDriver_CheckCurrentToilEndOrFail"/>
	public static class DriverConditionCadence
	{
		/// <summary>
		/// Per-driver cadence state, injected by the Prepatcher. A zero <see cref="K"/> means the
		/// toil has not been classified yet; the first check classifies it in place.
		/// </summary>
		public struct State
		{
			/// <summary>Absolute tick at which the conditions may be evaluated again.</summary>
			public int NextCheckTick;

			/// <summary>Sampling interval in ticks. Zero means not classified yet.</summary>
			public byte K;
		}

		private struct DemoteState
		{
			public int ExpireTick;
			public int Strikes;
		}

		/// <summary>The toil runs a tick action or a pre-tick action every tick: keep the delay tiny.</summary>
		private const int ActiveK = 4;

		/// <summary>
		/// Nothing happens between ticks, so a longer interval costs only latency.
		/// </summary>
		/// <remarks>
		/// Must divide 60. This schedule is a plain arithmetic progression per driver, while other
		/// mods sample on a fixed phase, most notably Achtung's wrapper around conditions that call
		/// <c>ForbidUtility.IsForbidden</c>, which only consults the real condition when
		/// <c>Gen.IsHashIntervalTick(actor, 60)</c> holds. The two are both alive only where the
		/// progressions intersect: an intersection exists iff the phases agree modulo
		/// <c>gcd(K, 60)</c>, and once it exists its period is <c>lcm(K, 60)</c>. With 4 the period is
		/// exactly 60; with 8 it doubles to 120 and the forbidden check degrades from one second to
		/// two. Keeping <c>K</c> a divisor of 60 makes the alignment exact instead of accidental.
		/// </remarks>
		private const int IdleK = 6;

		/// <summary>
		/// Long sleep toil. 15 keeps the 60-tick alignment needed by modded forbidden checks; the
		/// cadence simulation puts the worst delayed ending at 9 ticks (0.15 s at 60 TPS), with a
		/// hard upper bound of 15 ticks (0.25 s).
		/// </summary>
		private const int LayDownK = 15;

		/// <summary>
		/// Long wander toil. Shares the 15-tick bound with <see cref="LayDownK"/>; its target
		/// disappearance is the only ending condition that can be delayed.
		/// </summary>
		private const int GotoWanderK = 15;

		/// <summary>
		/// Never evaluate: the lists are empty, so the walk cannot end the job and the call is pure
		/// overhead. Distinct from <c>K = 0</c>, which means "not classified yet".
		/// </summary>
		internal const byte NeverK = 255;

		/// <summary>Unknown code, unknown condition purity: the shortest useful interval.</summary>
		private const int ModK = 2;

		/// <summary>After one condition throw, back off but stay recoverable.</summary>
		private const int SoftDemotedK = 2;

		/// <summary>30 s at 60 tps. A second strike inside this window is permanent.</summary>
		private const int SoftDemoteTicks = 1800;

		private const int DemoteStrikes = 2;

		/// <summary>Vanilla's own message for the catch inside <c>CheckCurrentToilEndOrFail</c>.</summary>
		private const string ConditionRecoverContext = "CheckCurrentToilEndOrFail";

		/// <summary>Job defs whose cadence was permanently disabled after repeated condition throws.</summary>
		private static readonly HashSet<JobDef> _demoted = new HashSet<JobDef>();

		/// <summary>Temporary back-off after a single condition throw.</summary>
		private static readonly Dictionary<JobDef, DemoteState> _softDemoted =
			new Dictionary<JobDef, DemoteState>();

		private const int PinStride = 11;

#if YAOPT_AI_PROBE
		// ---- probe-only counters ----------------------------------------------------------
		//
		// TOP END CHECKS counts invocations of CheckCurrentToilEndOrFail, and a skipped
		// invocation still pays the probe's own prefix and postfix, so its call count and
		// us/call are the same whether K is 1 or 30. These counters separate "the condition
		// list was walked" from "the tick was skipped" on the same path, which is the only way
		// the dump can show whether K is doing anything. Compiled out of shipped builds, so the
		// hot path there stays exactly as it was.
		private static long[] _probeEvals;
		private static long[] _probeSkips;
		private static long[] _probeKSum;
		private static int[] _probePins;
		private static readonly long[] _probeKHistogram = new long[32];

		internal static long[] ProbeEvals => _probeEvals;
		internal static long[] ProbeSkips => _probeSkips;
		internal static long[] ProbeKSum => _probeKSum;
		internal static int[] ProbePins => _probePins;
		internal static long[] ProbeKHistogram => _probeKHistogram;

		internal static void ResetProbe()
		{
			var evals = _probeEvals;
			if (evals != null)
			{
				System.Array.Clear(evals, 0, evals.Length);
				System.Array.Clear(_probeSkips, 0, _probeSkips.Length);
				System.Array.Clear(_probeKSum, 0, _probeKSum.Length);
				System.Array.Clear(_probePins, 0, _probePins.Length);
			}
			System.Array.Clear(_probeKHistogram, 0, _probeKHistogram.Length);
		}

		private static void GrowProbe(int index)
		{
			var size = index + 64;
			var evals = new long[size];
			var skips = new long[size];
			var kSum = new long[size];
			var pins = new int[size * PinStride];
			if (_probeEvals != null)
			{
				System.Array.Copy(_probeEvals, evals, _probeEvals.Length);
				System.Array.Copy(_probeSkips, skips, _probeEvals.Length);
				System.Array.Copy(_probeKSum, kSum, _probeEvals.Length);
				System.Array.Copy(_probePins, pins, _probeEvals.Length * PinStride);
			}
			_probeEvals = evals;
			_probeSkips = skips;
			_probeKSum = kSum;
			_probePins = pins;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static void ProbeRecord(long[] table, int index, bool evaluated, int k)
		{
			if (table == null || index >= table.Length)
			{
				GrowProbe(index);
				table = _probeEvals;
			}

			if (!evaluated)
			{
				_probeSkips[index]++;
				return;
			}

			table[index]++;
			_probeKSum[index] += k;
			// Index 0 is "not classified yet", 1 is "every tick". Both are paid in full, so the
			// histogram has to keep them apart from the bounded 2..8 that actually saves work.
			if (k >= 0 && k < _probeKHistogram.Length)
				_probeKHistogram[k]++;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static void ProbeRecord(JobDriver driver, int k, bool evaluated)
		{
			var def = driver.job?.def;
			if (def != null)
				ProbeRecord(_probeEvals, def.index, evaluated, k);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static void ProbePin(JobDriver driver, CadencePin reason)
		{
			if (reason == CadencePin.None)
				return;
			var def = driver.job?.def;
			if (def == null)
				return;
			var index = def.index;
			if (_probeEvals == null || index >= _probeEvals.Length)
				GrowProbe(index);
			_probePins[index * PinStride + (int)reason]++;
		}
#else
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static void ProbeRecord(JobDriver driver, int k, bool evaluated)
		{
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static void ProbePin(JobDriver driver, CadencePin reason)
		{
		}
#endif

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static int Now()
		{
			return GenTicks.TicksGame;
		}

		/// <summary>
		/// Marks the conditions as due. Called when a toil begins so its first check runs on the same
		/// tick as vanilla instead of waiting for the previous interval to expire.
		/// </summary>
		internal static void ForceDue(JobDriver driver)
		{
			ref var state = ref driver.DriverCondCadence();
			state.NextCheckTick = 0;
			// A toil that never evaluates would otherwise hand its K to the next toil, skipping the
			// first check that ForceDue just made due. Reset it so that check classifies the new
			// toil (K = 0 takes the lazy path).
			if (state.K == NeverK)
				state.K = 0;
		}

		/// <summary>
		/// Returns true when the condition list should be evaluated on this call. Returning false
		/// from the prefix is exactly "every condition still reports Ongoing".
		/// </summary>
		internal static bool ShouldEvaluate(JobDriver driver)
		{
			ref var state = ref driver.DriverCondCadence();
			var k = state.K;

			// A driver restored from a save never passes through TryActuallyStartNextToil:
			// curToilIndex is scribed and SetupToils rebuilds the toil list, so DriverTick walks
			// straight into CheckCurrentToilEndOrFail with CurToil already set and Classify never
			// runs for that toil. LayDown is the worst case - one toil per sleep - so a save loaded
			// at night leaves every sleeper at K = 0 and the whole night runs unthrottled. Classify
			// lazily here instead: this branch runs once per driver, and the toil it reads is the
			// one being ticked, so a mod's initAction has already run.
			if (k == 0)
			{
				ProbePin(driver, CadencePin.Unclassified);
				Classify(driver);
				k = state.K;
				// Same contract as ForceDue on a fresh toil: the check that discovered the missing
				// classification is the one that evaluates, so the discovery costs no extra delay.
				state.NextCheckTick = 0;
			}

			// Nothing to evaluate for the rest of this toil.
			if (k == NeverK)
			{
				ProbeRecord(driver, k, false);
				return false;
			}

			// Pinned: keep the vanilla every-tick behaviour.
			if (k <= 1)
			{
				ProbeRecord(driver, k, true);
				return true;
			}

			var now = Now();
			if (now < state.NextCheckTick)
			{
				ProbeRecord(driver, k, false);
				return false;
			}

			state.NextCheckTick = now + k;
			ProbeRecord(driver, k, true);
			return true;
		}

		/// <summary>
		/// Recomputes <c>K</c> after a toil advance. Runs after <c>initAction</c>, so a mod that adds
		/// a tick action or an end condition while initialising the toil is seen here.
		/// </summary>
		internal static void Classify(JobDriver driver)
		{
			ref var state = ref driver.DriverCondCadence();

			// A deferred advance (ToilRecursionGuard or any prefix that skipped the body) leaves
			// wantBeginNextToil set; the toil did not change, so the existing K stays. An
			// unclassified driver has no K to keep, though: bailing out there would leave it at
			// K = 0 (a full walk every tick) for the rest of the toil, so it falls through and is
			// classified against whatever toil is current.
			if (driver.wantBeginNextToil && state.K != 0)
			{
				ProbePin(driver, CadencePin.Deferred);
				return;
			}

			var k = ComputeK(driver);
			state.K = (byte)k;
			state.NextCheckTick = Now() + k;
		}

		/// <summary>
		/// Backs a job def off to <c>K = 1</c> when one of its conditions threw.
		/// </summary>
		/// <remarks>
		/// <c>JobUtility.TryStartErrorRecoverJob</c> is the catch-all for the whole driver:
		/// <c>SetupToils</c>, <c>DriverTick</c>, <c>DriverTickInterval</c>, the toil actions and the
		/// condition walk all funnel into it. Only the last one says anything about sampling, so the
		/// vanilla message is checked first — a mod that throws from a tick action is a mod bug and
		/// must not cost this def its cadence for the session. If the message ever changes the check
		/// fails open (no demotion), which keeps the optimisation on rather than pinning it.
		/// </remarks>
		internal static void Demote(JobDriver driver, Pawn pawn, string context)
		{
			if (context == null || !context.Contains(ConditionRecoverContext))
				return;

			var def = driver?.job?.def ?? pawn?.CurJob?.def;
			if (def == null || _demoted.Contains(def))
				return;

			var now = Now();
			_softDemoted.TryGetValue(def, out var state);
			var strikes = now < state.ExpireTick ? state.Strikes + 1 : 1;

			if (strikes >= DemoteStrikes)
			{
				_softDemoted.Remove(def);
				_demoted.Add(def);
				YaOptMod.Warning(
					$"Driver condition cadence: a fail/end condition of {def.defName} " +
					$"({def.modContentPack?.Name ?? "unknown source"}) threw again inside the back-off " +
					"window; its conditions will be checked every tick for the rest of this session.");
				return;
			}

			_softDemoted[def] = new DemoteState
			{
				ExpireTick = now + SoftDemoteTicks,
				Strikes = strikes
			};
			YaOptMod.Warning(
				$"Driver condition cadence: a fail/end condition of {def.defName} " +
				$"({def.modContentPack?.Name ?? "unknown source"}) threw; K is {SoftDemotedK} for the " +
				$"next {SoftDemoteTicks / 60} s, then it returns to the normal table.");
		}

		/// <summary>
		/// Number of job defs whose cadence was permanently disabled this session. Printed once at
		/// startup so a session where the optimisation silently degraded is visible without waiting
		/// for the per-def warning.
		/// </summary>
		internal static int DemotedCount => _demoted.Count;

		private static int ComputeK(JobDriver driver)
		{
			var pawn = driver.pawn;
			var job = driver.job;
			if (pawn == null || job == null || pawn.CurJob != job)
				return Pin(driver, CadencePin.StaleJob, 1);

			var def = job.def;
			if (def == null)
				return 1;

			if (IsCritical(pawn, def))
				return Pin(driver, CadencePin.Critical, 1);

			if (_demoted.Contains(def))
				return Pin(driver, CadencePin.Demoted, 1);

			if (_softDemoted.TryGetValue(def, out var soft) && Now() < soft.ExpireTick)
				return Pin(driver, CadencePin.SoftDemoted, SoftDemotedK);

			var overrideK = OverrideK(def);
			if (overrideK > 0)
				return Pin(driver, CadencePin.None, overrideK);

			if (def.modContentPack == null || !def.modContentPack.IsCoreMod)
				return Pin(driver, CadencePin.Modded, ModK);

			// TryActuallyStartNextToil can end the job and clear its toils before this postfix
			// unwinds. The driver then still holds the old job, and a job instance that was returned
			// to the pool can be reused for the new current job, so pawn.CurJob == job can be true
			// again while curToilIndex is past the now empty toils list. HaveCurToil checks the job
			// identity and the index bounds without CurToil's error log.
			if (!driver.HaveCurToil)
				return Pin(driver, CadencePin.NoCurToil, 1);

			var toil = driver.CurToil;
			if (toil == null)
				return Pin(driver, CadencePin.NoToil, 1);

			// Both lists are built in MakeNewToils and are never emptied afterwards, so an empty
			// pair is a stable verdict for the life of the toil: the walk cannot end the job, and
			// skipping the call entirely is worth more than sampling it. Goto and the wander toils
			// are the mass case (about 44k of the 71k checks per window).
			if ((toil.endConditions == null || toil.endConditions.Count == 0) &&
				(driver.globalFailConditions == null || driver.globalFailConditions.Count == 0))
			{
				return Pin(driver, CadencePin.EmptyConditions, NeverK);
			}

			var active = toil.tickAction != null
				|| (toil.preTickActions != null && toil.preTickActions.Count > 0)
				|| job.mote != null;

			return active ? ActiveK : IdleK;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static int Pin(JobDriver driver, CadencePin reason, int k)
		{
			ProbePin(driver, reason);
			return k;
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

			// Clean is the single most expensive end check (FailOnDespawnedOrNull, ~4 ms/window,
			// 17% of the total) and it fires about twice a window, so 4 ticks is 0.07 s of delay.
			if (def == JobDefOf.Clean)
				return 4;

			// LayDown and GotoWander are the two largest remaining condition walks. Their endings
			// are passive (bed/target gone), so they use the longer 15-tick bound. Long Research
			// toils keep the idle cadence; only "despawned" style conditions can end them.
			if (def == JobDefOf.LayDown)
				return LayDownK;

			if (def == JobDefOf.GotoWander)
				return GotoWanderK;

			if (def == JobDefOf.Research)
				return IdleK;

			return 0;
		}
	}
}
