#if YAOPT_AI_PROBE
// Unified AI tick probe: think tree (JobGiver), work givers and job drivers in one ledger.
// Compiled only when the YAOPT_AI_PROBE symbol is set:
//
//   dotnet build Source/YaOpt.sln -c Release -p:YaOptAiProbe=true
//
// -p:YaOptWorkGiverProbe=true still works; it maps onto the same switch.
// A normal build leaves this file empty; keep the probes out of shipped builds.
//
// Design intent: a game restart is expensive, so one capture must answer every open question.
// The output is complete rather than tidy: every root frame, every attribution table and every
// shape classification is printed each window. Read it in this order:
//
//   BUDGET           how much of a tick the AI costs, split decision / execution.
//   DECISION LEDGER  where the decision side goes: think entry points, giver gating, candidate
//                    enumeration, giver validators, job construction, search.
//   TOP GIVERS       the same cost attributed to a WorkGiverDef. Self is additive, so a giver that
//                    costs a lot and offers no job is visible; an earlier version dropped those.
//   JOB DRIVER       execution side, with self split by toil shape. BareWait is the number that
//                    matters: pawn-ticks where the toil has no action and no condition, i.e. the
//                    driver was called to do nothing at all.
//   TOP JOBS         per JobDef inclusive, with Self = inclusive - end check - toil advance.
//                    A def with high Self and a low end-check row spends its ticks in its own
//                    tickAction; a def with a high end-check row spends them re-confirming that
//                    the job may continue.
//   TOP END CHECKS / TOP TOIL ADVANCES / TOP INTERVAL ACTIONS / TOP JOB CONSTRUCTION
//                    four per-def attributions, so a spike in any of them names a def.
//   SKIP CANDIDATE   which driver types spend pawn-ticks on a toil a skip guard could remove
//                    outright, and how much of the tail that is. This is the table a "stop ticking
//                    idle toils" optimisation is sized from, because DriverTick is one non-virtual
//                    method and the only per-type decision available is an exact-type whitelist.
//                    Read TRAP next to it: the Delay rows look skippable and are not.
//   V3 SHADOW        the same idea as an actual cadence scheduler: every pawn-tick is classified
//                    into Passive / Goto / Deadline / ConditionOnly / Active, and the ticks a v3
//                    guard would skip are counted with their measured cost. This is the size of
//                    the optimisation before it is written, not after.
//   COND CADENCE SIM a condition result is the only thing an end check exists for, so the probe
//                    records every non-Ongoing result together with the toil age at which it
//                    happened. For a candidate K the dump reports how many real job endings would
//                    have been delayed and by how many ticks. It never re-evaluates a condition
//                    out of schedule: conditions have side effects (EndJobWith), so a shadow
//                    evaluation would change the game instead of measuring it.
//   CONDITIONS THAT ENDED A JOB
//                    the per-slot split of those results, so a K can be justified per condition
//                    rather than only globally.
//   WORK SCAN BY WORKTYPE
//                    TOP GIVERS aggregated by WorkTypeDef instead of WorkGiverDef: a worktype
//                    with a 0% offer rate is what a per-(pawn, worktype) cooldown would skip.
//   INTERVAL DELTA   the delta distribution of DriverTickInterval actions. A cadence that scales
//                    a linear job's progress by delta is only safe if delta is the shape measured
//                    here.
//   ERROR RECOVER    every JobUtility.TryStartErrorRecoverJob with the def it interrupted and
//                    whether it happened inside a condition check. This is the safety net the
//                    adaptive K=1 demotion will be keyed on.
//   TOP PAWNS        per-pawn driver cost. One modded pawn holding a heavy toil is invisible in
//                    an average and obvious here.
//
// Why job driver cost is usually misattributed. JobDriver.DriverTick runs once per spawned pawn
// per tick and spends most of that time inside delegates: Toil.tickAction, Toil.preTickActions and
// the fail conditions. A sampling profiler charges delegate time to the caller, so an expensive
// toil action is reported as DriverTick self time even though the driver body itself only
// decrements a counter and compares references. The driver section therefore splits the tick into:
//
//   DriverSelf   framework (CurToil lookups, JobChanged checks, tick counters) plus the toil's
//                tickAction, preTickActions and mote, split further by toil shape.
//   EndCheck     globalFailConditions and the current toil's endConditions, iterated every tick.
//                Mod-added fail conditions live here; one that scans the map shows up as driver
//                cost but has nothing to do with the driver. Also reported per job def, because a
//                def can be cheap to tick and still pay a reachability check every single tick.
//   ToilAdvance  cleanup, preInitActions and initAction of the next toil, including the cascade
//                through instant toils. High counts per pawn-tick mean toil churn.
//
// Two accounting rules make the numbers trustworthy:
//
// 1. Timing uses a ThreadStatic child-tick accumulator so nested frames subtract their children.
//    A depth counter decides who owns the accumulator: a frame hands its inclusive time back
//    only when a parent frame is still open. Without that distinction the last frame of every
//    tick would leave a leftover behind and the balance warning would fire on every tick.
// 2. The accumulator and the "current giver" index are saved and restored by every frame, so a
//    driver tick that ends its job and re-enters the think tree does not double count, and a
//    search issued from inside a validator is charged to the giver that issued it.
//
// Known limits, so the output is not over-read:
//
// - Delegates are invisible. Time spent inside Toil.tickAction is charged to DriverSelf, and time
//   inside a fail condition is charged to EndCheck, because a sampling profiler and this probe
//   both see the delegate call site. Splitting further would mean rewriting delegate fields,
//   which this probe refuses to do.
// - PotentialWorkThingsGlobal / PotentialWorkCellsGlobal are often lazy iterators. The Enum
//   column then only measures iterator construction; the enumeration itself is charged to
//   JobGiverWork self. A near-zero Enum on a scanner giver is expected, not a bug.
// - Per-def Self subtracts every toil advance, including the ones that happen while a job is
//   being constructed inside StartJob rather than inside DriverTick. That under-counts a def's
//   self whenever those two disagree, and the disagreement is not small: a def whose Self clamps
//   to zero (DoBill 7.40 ms of driver against 22.23 ms of advance in the same window) has an
//   advance total that is mostly nested instant-toil cascades, not wall time. Read TOP TOIL
//   ADVANCES by max and by rank within one def; never sum it across defs.
// - Root frames are a chain, not siblings: CheckForJobOverride runs a whole DetermineNextJob, and
//   DetermineNextJob starts with the constant tree. AI TOTAL therefore double counts whatever ran
//   nested, and AI UNIQUE is the same sum minus the parts that opened while another root was open.
// - The probe costs about two Stopwatch calls per frame plus one dictionary hit per pawn-tick.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using YaOpt.Prepatch;

namespace YaOpt.Helpers
{
	internal enum AiProbeBucket
	{
		// Decision entry points. They are separate roots because each runs on its own schedule:
		// DetermineNextJob when a job ends, the constant tree and the override check on the
		// interval tick.
		ThinkDecision,
		ThinkConstant,
		ThinkOverride,
		// Work giver decision.
		JobGiverWork,
		GiverUsable,
		GiverGate,
		CandidateEnum,
		NonScan,
		ThingCheck,
		ThingJob,
		CellCheck,
		CellJob,
		// Shared by the decision and the execution side.
		ClosestSearch,
		// Inside GenClosest.ClosestThingReachable: the early-out check, the region BFS and the
		// non-reachable global fallback all sit inside ClosestSearch inclusive time with no frame of
		// their own, so a 7 ms search could not say whether it was region traversal or list scanning.
		ClosestEarlyOut,
		ClosestRegionBfs,
		ClosestGlobalList,
		StartJob,
		// Job driver execution.
		DriverTick,
		DriverEndCheck,
		DriverToilAdvance,
		DriverTickInterval,
		// Vanilla helpers that a hot tickAction calls into. They are ordinary nested frames, so the
		// caller's self drops by exactly what they report: measuring them decomposes the cost
		// instead of adding to it.
		CompScannerUsed,
		SkillTrackerLearn,
		// The three calls that make up a sleeping pawn's tickAction body. LayDown measured 3.0 us
		// per pawn-tick while its vanilla body is four hash-interval checks and two need updates,
		// so one of these three is carrying a cost the source does not show.
		BedRelatedEffects,
		RestShouldWakeUp,
		RestCanFallAsleep,
		// Inside ApplyBedRelatedEffects. The total was one 6 ms row; these are the calls that make
		// it up, timed directly in the method body and subtracted from the parent's self.
		LayDownComfort,
		LayDownRestStat,
		LayDownRestTick,
		LayDownMetaIcon,
		LayDownBedThoughts,
		// Inside TryActuallyStartNextToil. Advances are rare and can cost milliseconds; splitting
		// the previous toil's Cleanup, the preInitActions calls and the initAction call says which
		// of the four places a spike came from, instead of leaving it all in the advance total.
		ToilCleanup,
		ToilPreInit,
		ToilInit,
		// Calls behind the expensive initAction delegates: PlaceHauledThingInCell falls back to the
		// store-cell search, and Slaughter's 47 ms spike is DoExecutionByCut -> ExecutionInt.
		StoreCellSearch,
		StoreCellSearchIn,
		StoreCellWorker,
		ExecutionCut,
		// Think tree decomposition. Only JobGiver_Work had a frame of its own; the other 17 classes
		// that override TryIssueJobPackage and the 23 that override GetPriority were pure residual,
		// which is how a 9.4 ms think spike could hide behind a 204 us average. Every node instance
		// is charged here, keyed by its runtime type name.
		ThinkNode,
		ThinkPriority,
		// Job lifecycle after the last tick. StartJob was measured from the beginning; the cleanup
		// chain that mirrors it was not measured at all.
		JobEnd,
		JobCleanup,
		DriverCleanup,
		// Inside DriverTick, between the end check and the JobChanged guard. preTickActions are the
		// hook mods actually use, and they were indistinguishable from vanilla tickAction body.
		ToilPreTick,
		ToilTickAction,
		// job.mote.Maintain() at the end of DriverTick. It is a callvirt, not a delegate, so neither
		// the Action brackets nor the shape classifier saw it before.
		ToilMote,
		// Interval internals: the auto-attack probe and the faction target query it runs.
		WaitAutoAttack,
		HostileTargetQuery,
		// Job construction is four parts and only the total was measured, so "the driver is
		// expensive to build" and "the job that just finished is expensive to tear down" were the
		// same number. Reusing a driver instead of constructing one is only worth it if MakeDriver
		// and SetupToils are the bulk; the rest stays whatever StartJob does anyway.
		MakeDriver,
		SetupToils,
		PreToilReservations,
		// AI input refresh. "Is an enemy near me" runs from MindState on its own 100-tick schedule,
		// not inside a think tree, so it is invisible in ThinkTree / JobDriver / Interval even
		// though it is an 18-region breadth-first walk per pawn. Nothing in the ledger covered it,
		// which meant the candidate shortcut ("no hostile on this map -> answer false") had no size.
		EnemyScan,
		// The stat read at the top of a plant work tick. HarvestDesignated spends 16.3 us per
		// interval action and its vanilla body is one GetStatValue plus one Learn, so this frame
		// says how much of that 16.3 the uncached stat pipeline owns. A WorkDonePerTick frame is
		// one call per harvest tick, i.e. ~1000 per window, which is cheap enough to probe.
		PlantWorkSpeed,
		// Pawn pathfinding. These frames are installed by PatherTickProbe.cs. They share the same
		// bucket ledger and child-tick accumulator as the AI frames, so a pather frame opened
		// inside a driver tick is subtracted from that driver's self instead of added to it.
		PatherTick,
		PatherUnstuck,
		PatherNeedNewPath,
		PatherRequest,
		// StartPath is what an interval action calls when a chase target moved or a toil re-issued
		// its destination. It resolves the path mode, runs a full reachability query and queues a new
		// path request; the actual search lands in GetPath later, from PatherTick. Without its own
		// frame this cost is indistinguishable from the interval action that asked for it.
		PatherStartPath,
		PatherGetPath,
		PatherEnterCell,
		PatherSetupCell,
		PatherCellCost,
		PatherGridCost,
		PatherMoveSpeed,
		// Arrival is priced apart from entry because the toil it starts belongs to the job system.
		// In profile13 the pair PatherArrived -> JobDriver.Notify_PatherArrived -> toil start was
		// 28% of everything a profiler attributed to TryEnterNextPathCell, and without its own
		// frame it is indistinguishable from entry work.
		PatherArrived,
		PatherToilStart,
		// GenClosest.ClosestThing_Global_Reachable. Only ClosestThingReachable had a frame, and the
		// two are not interchangeable: the regional one walks 30 regions and then falls back to the
		// whole map, the global one always walks the caller's IEnumerable. Every "no reachable X on
		// this map" search ends up in this one, and joy givers call it once per attempt.
		GlobalSearch,
		// One JobGiver_GetJoy attempt against one JoyGiverDef. The think-node table gives GetJoy a
		// single row, which cannot separate "one expensive giver" from "N givers tried in a row":
		// vanilla drops the failed giver's weight to zero and draws again, so one call is 1..n full
		// attempts. Start covers the giver body, Inclusive adds the searches it ran underneath.
		JoyAttempt,
		Count
	}

	// Why the current toil is being ticked. BareWait is the pure-overhead case: the toil has no
	// action and no condition, so the only thing the frame buys is a countdown and a few branches.
	internal enum DriverShape
	{
		NoToil = 0,
		BareWait = 1,
		WaitWithConditions = 2,
		Action = 3,
		Count = 4
	}

	// The four v3 scheduler modes plus the two shapes that get their own cadence. Classification is
	// deliberately conservative: anything the scheduler could not prove harmless is Active, and
	// Active is the mode that never skips.
	internal enum DriverMode
	{
		NoToil = 0,
		Passive = 1,
		GotoPassive = 2,
		Deadline = 3,
		ConditionOnly = 4,
		Active = 5,
		Count = 6
	}

	internal static partial class AiTickProbe
	{
		internal struct Frame
		{
			public long Start;
			public long SavedChild;
			// The giver that was active when this frame opened. A search or an enumeration frame
			// reports to it; a giver frame reports to GiverIndex, which is its own.
			public int SavedGiver;
			public int GiverIndex;
			public int JobDefIndex;
			public byte Shape;
			// What a skip guard would have decided for this tick, filled in before the body runs.
			// Classifying afterwards would read the toil the tick advanced into, not the one it ran.
			public ushort Skip;
			// Root bucket that was already open when this frame opened, or -1. CheckForJobOverride
			// runs a whole DetermineNextJob inside itself and DetermineNextJob starts with the
			// constant tree, so "roots" are really a chain; this is what lets the dump subtract the
			// duplicated part instead of reporting AI as 23.9%.
			public int SavedRoot;
			// Index into the runtime think-node table. Only a ThinkNode frame sets it; EndNode
			// charges the closed frame to that row, so the dump can name the node instead of
			// subtracting it into ResidualThink.
			public int NodeIndex;
			// Node that was open when this frame opened. Six vanilla nodes call
			// base.TryIssueJobPackage, so the same runtime type can appear twice in one stack; the
			// inner frame still owns its self time but must not add a second call.
			public int SavedNode;
			// CurToilIndex at the moment DriverTick opened. Identifies which toil inside a job is
			// the expensive one; the def total cannot.
			public byte ToilIndex;
			// The v3 classification taken before the body ran. Only DriverTick fills it.
			public TickClass Tick;
			// DriverTickInterval's delta and whether an action is attached to it. Read before the
			// frame opens for the same reason the toil is classified first.
			public int IntervalDelta;
			public bool IntervalAction;
			// The job is the 1-tick Wait_MaintainPosture that vanilla inserts after every
			// successful job (Pawn_JobTracker.EndCurrentJob). A real MaintainPosture job can last
			// minutes, so only the def is not enough to separate the life-cycle tax from real work.
			public bool ShortWait;
			// Which JoyGiverDef this attempt is against, i.e. the def whose Worker.TryGiveJob is
			// about to run. Only a JoyAttempt frame fills it.
			public int JoyIndex;
		}

		private sealed class Ledger
		{
			public long Calls;
			public long Self;
			public long Inclusive;
			public long Max;
			public long InclusiveMax;
			// Inclusive time that ran inside another root. A root row keeps it so AI TOTAL can be
			// printed both raw and de-duplicated.
			public long Nested;
		}

		// One ThingRequestGroup of GenClosest.ClosestThingReachable. A search issued from a work
		// giver and one issued from a think node look identical in the ledger and cost wildly
		// different amounts, so the group and the caller kind are split here.
		private struct SearchLedger
		{
			public long Calls;
			public long Self;
			public long Max;
			public long FreeCalls;
			public long FreeSelf;
		}

		private struct JobLedger
		{
			public long Calls;
			public long Inclusive;
			public long Max;
			// EndCurrentJob's own body. Its inclusive also contains TryFindAndStartJob, i.e. the
			// next think tree, which is why sorting job ends by inclusive names the wrong culprit.
			public long Self;
			// Self, not inclusive: a def whose average self is 26 us can be either one expensive
			// tick or every tick being expensive, and those need different fixes. The average
			// cannot tell them apart, this can.
			public long SelfMax;
			// Which toil inside the def owned SelfMax. A job def is a sequence, and "Clean is slow"
			// is useless when only toil 2 of 6 is. 0xFF means the row never recorded one.
			public byte WorstToil;
			public long WorstToilSelf;
			// Interval rows only. A DriverTickInterval frame is one number, and a chase job and a
			// reading job reach it for completely different reasons: the reader pays a whole
			// CheckForJobOverride think every 600 ticks, the chaser pays StartPath whenever the
			// target moved. Both are ordinary nested frames, so they are already subtracted from
			// Self; these columns say which of the two owns the average.
			public long Think;
			public long ThinkCalls;
			public long Path;
			public long PathCalls;
		}

		private struct ShapeLedger
		{
			public long Calls;
			public long Self;
		}

		// One row per delegate method found at DriverTick's two Action.Invoke call sites.
		// Ticks is wall clock, not subtracted self: a nested probe inside a tickAction is still
		// inside this delegate's wall time, the same rule BodyTickAction follows.
		// The JobDefIndex is the last def seen for this delegate, printed next to the name so a
		// lambda shared by several defs can be spotted.
		private struct DelegateBodyLedger
		{
			public long PreCalls;
			public long PreTicks;
			public long TickCalls;
			public long TickTicks;
			public long PreInitCalls;
			public long PreInitTicks;
			public long PreInitSelfTicks;
			public long InitCalls;
			public long InitTicks;
			public long InitSelfTicks;
			public long Max;
			public int JobDefIndex;
		}

		// Stack entry for a frame inserted directly into a vanilla method body by a probe transpiler.
		// A plain struct array avoids a per-call allocation; the stack stays shallow (one frame for
		// each nested target call), and a leaked entry from an exception is cleared at tick entry.
		private struct InlineProbeSlot
		{
			public Frame Frame;
			public int Bucket;
			public int DelegateId;
			public int JobDefIndex;
			public bool Active;
		}

		// One row per JobDriver runtime type. The skip guard can only whitelist by exact type --
		// JobDriver.DriverTick is one non-virtual method shared by every driver -- so this table is
		// the only place a per-type decision can be read off. The columns are the reasons a tick
		// could or could not be removed:
		//
		//   PassiveNever/Arrival  no action, no condition on either side, no mote, and the toil
		//                         ends on an event or never. The tick buys nothing.
		//   Timer                 same shape but Delay: the countdown lives in DriverTick, so
		//                         removing the tick would stretch the toil. This is the trap that
		//                         makes "BareWait" an unsafe proxy for "skippable".
		//   HasMote/HasPreTick    the two blockers that are not a delegate in the toil body.
		private struct DriverTypeLedger
		{
			public Type Type;
			public long Calls;
			public long Self;
			public long PassiveNever;
			public long PassiveArrival;
			public long PassiveSelf;
			public long Timer;
			public long TimerSelf;
			public long HasMote;
			public long HasPreTick;
			public long NoToil;
			// What the v3 shadow says about this type: ticks a cadence would not run at all, and the
			// DriverTick inclusive time they carried. This is the per-type number the whitelist needs.
			public long Skippable;
			public long SkippableSelf;
		}

		// One fail condition of one job def. Samples and Ticks are the sampled subset only; the
		// dump divides one by the other, so sampling scales the cost of measuring without biasing
		// the per-call figure.
		private struct ConditionLedger
		{
			public long Samples;
			public long Ticks;
			public long Max;
			// How many of this slot's evaluations returned something other than Ongoing. The timing
			// columns are sampled 1/16; this one is exact, because it is the whole point of the slot.
			public long NonOngoing;
		}

		// One row per v3 mode. Self and SkippableSelf are DriverTick inclusive, not self: a skipped
		// tick also skips the end check and the toil advance that ran inside it, so the saving is the
		// frame, not the driver body.
		private struct ModeLedger
		{
			public long Ticks;
			public long Self;
			public long Skippable;
			public long SkippableSelf;
			public long SentinelWakes;
			public long DeadlineTicks;
			public long KSum;
			// End check inclusive that ran while this mode was ticking. Active mode is never
			// skipped, so this is where the condition cadence (not the tick skip) has to pay off:
			// the K estimate in the dump is derived from this column.
			public long EndCheck;
		}

		// Interval deltas. DriverTickInterval receives the accumulated tick delta, and a cadence that
		// scales a linear job by it is only valid if the delta distribution is what the vanilla tick
		// rate implies. WithAction separates timers that do work from the empty ones.
		private struct IntervalDeltaLedger
		{
			public long Calls;
			public long DeltaSum;
			public long WithAction;
		}

		private struct ErrorRecoverLedger
		{
			public long Total;
			public long DuringCondition;
		}

		// Self is additive per giver; Search and Enum accumulate frames issued while this giver was
		// the innermost one, so a search is charged once, to the giver that asked for it.
		private struct GiverLedger
		{
			public long Calls;
			public long Self;
			public long Search;
			public long Enum;
			public long Offers;
		}

		private sealed class PawnCost
		{
			public long Ticks;
			public long Calls;
			public int JobDefIndex = -1;
		}

		// One row for PawnUtility.EnemiesAreNearby. It is a leaf frame: nothing inside it is probed,
		// so self and inclusive are the same number. The splits exist because the three ways to
		// shrink it need different evidence:
		//   MindCalls  the 100-tick MindState refresh, which is the only caller that runs for every
		//              pawn regardless of state. If this is not the bulk, the bucket is not worth a
		//              shortcut and the other callers should be read one by one.
		//   OwnCalls   calls made by a player-faction pawn. A "TargetsHostileToColony is empty"
		//              check can only answer those, so this is the ceiling of that optimisation.
		//   EmptyCalls calls that returned false. A shortcut that fires changes exactly this set.
		private sealed class EnemyScanLedger
		{
			public long Calls;
			public long Self;
			public long Max;
			public long MindCalls;
			public long MindSelf;
			public long OwnCalls;
			public long OwnSelf;
			public long EmptyCalls;
		}

		// CheckForAutoAttack, split by whether the pawn belongs to the player. The same 9-cell scan
		// runs for wild animals, and a hostile-presence shortcut can only be exact for player-faction
		// pawns; without this split the size of P2 is a guess that depends on which animals happen to
		// be wandering.
		private sealed class WaitAutoAttackLedger
		{
			public long PlayerCalls;
			public long PlayerSelf;
			public long OtherCalls;
			public long OtherSelf;
		}

		// The 1-tick Wait_MaintainPosture life cycle. Three separate hooks add to it because the tax
		// is paid in three places (construction, one toil advance, teardown) and the fix for each is
		// different. End is self, not inclusive: EndCurrentJob's inclusive contains the whole
		// follow-up think, which would make this row look thirty times larger than it is.
		private sealed class ShortWaitLedger
		{
			public long Starts;
			public long StartTicks;
			public long Advances;
			public long AdvanceTicks;
			public long Ends;
			public long EndTicks;
		}

		public const int WindowTicks = 600;

		// Slots 0..7 are global fail conditions, 8..15 the toil's end conditions. Slot 15 absorbs
		// overflow: a def with eleven end conditions must not write into its neighbour's row.
		private const int ConditionStride = 16;
		private const int ConditionToilBase = 8;
		// One sample in sixteen. A condition costs 2-3 ns to skip and about 25 ns to measure, so the
		// average lands near 1.5 ns per condition instead of 25. The window sees roughly 250k
		// condition calls, so ~15k samples remain, which is far more than the per-slot mean needs.
		private const int ConditionSampleMask = 15;

		[ThreadStatic] private static Ledger[] _threadBuckets;
		[ThreadStatic] private static ShapeLedger[] _threadShapes;
		[ThreadStatic] private static GiverLedger[] _threadGivers;
		[ThreadStatic] private static JobLedger[] _threadJobs;
		[ThreadStatic] private static JobLedger[] _threadEndChecks;
		[ThreadStatic] private static JobLedger[] _threadToilAdvances;
		// Split of TryActuallyStartNextToil: previous toil cleanup, preInitActions delegates and
		// initAction delegates. Each table is per job def and uses the same columns as advances.
		[ThreadStatic] private static JobLedger[] _threadToilCleanup;
		[ThreadStatic] private static JobLedger[] _threadToilPreInit;
		[ThreadStatic] private static JobLedger[] _threadToilInit;
		[ThreadStatic] private static JobLedger[] _threadIntervals;
		// Child time inside one DriverTickInterval frame, indexed by AiProbeBucket. Only allocated and
		// filled while an interval frame is open, so the per-tick frames pay nothing. The buckets that
		// matter are ThinkOverride (the 600-tick CheckForJobOverride inside a reading toil) and
		// PatherStartPath (a chase toil re-issuing its path); both are ordinary nested frames, which
		// is why this can be read as a split of the interval frame rather than an addition to it.
		[ThreadStatic] private static long[] _intervalChild;
		[ThreadStatic] private static int[] _intervalChildCalls;
		[ThreadStatic] private static int _intervalDepth;
		[ThreadStatic] private static JobLedger[] _threadStarts;
		// Job teardown, the mirror of _threadStarts. EndCurrentJob runs once per finished job and
		// was completely unmeasured, so its per-def cost had to be guessed from StartJob.
		[ThreadStatic] private static JobLedger[] _threadEndJobs;
		[ThreadStatic] private static JobLedger[] _threadPreTicks;
		// tickAction wall time per def. The bucket total says how much tickAction costs overall;
		// only this table says which JobDef pays it (its Self was inclusive of tickAction before).
		[ThreadStatic] private static JobLedger[] _threadTickActions;
		// job.mote.Maintain per def. A non-null job.mote is a per-tick virtual call that runs
		// after tickAction and used to be folded into DriverSelf.
		[ThreadStatic] private static JobLedger[] _threadMotes;
		// Per delegate method, keyed by the global _delegateNames list below.
		[ThreadStatic] private static DelegateBodyLedger[] _threadDelegateBodies;
		// Global name registry, same shape as _nodeNames: written once per delegate method,
		// resolved only on a cache miss so the per-tick path stays a reference comparison.
		private static readonly List<string> _delegateNames = new List<string>(64);
		private static readonly object _delegateLock = new object();
		private static Dictionary<MethodInfo, int> _delegateIndex;
		[ThreadStatic] private static Action _lastDelegateAction;
		[ThreadStatic] private static int _lastDelegateId = -1;
		// Current action's delegate id, captured at Begin* so End* never touches the delegate.
		[ThreadStatic] private static int _preTickDelegate = -1;
		[ThreadStatic] private static int _tickActionDelegate = -1;
		// Inline probe stack used by probe transpilers that bracket calls inside a hot vanilla body.
		[ThreadStatic] private static InlineProbeSlot[] _inlineProbes;
		[ThreadStatic] private static int _inlineProbeDepth;
		// Mote.Maintain brackets. Same depth rule as preTickActions: Maintain can be re-entered
		// through a nested DriverTick that starts a job synchronously.
		[ThreadStatic] private static long _moteStart;
		[ThreadStatic] private static int _moteDepth;
		[ThreadStatic] private static Dictionary<Pawn, PawnCost> _threadPawns;
		// Per driver runtime type. Small and append-only: a session sees a dozen driver classes,
		// and a linear scan over them is cheaper than a dictionary hit on a per-pawn-tick path.
		[ThreadStatic] private static DriverTypeLedger[] _threadDriverTypes;
		[ThreadStatic] private static int _driverTypeCount;
		[ThreadStatic] private static int _driverTypeLast = -1;

		// JobDriver_Goto adds its exit-map preTickAction unconditionally, which is the single reason
		// the walk toil is not passive. Removing that gate is only safe if exitMapOnArrival is
		// rarely set, so the ratio has to be measured rather than assumed. Facing ticks are the
		// other blocker: a duty focus or an overrideFacing installs a real tickAction.
		private static long _gotoTicks;
		private static long _gotoExitMapTicks;
		private static long _gotoFacingTicks;

		// The denominator for a guard placed on JobTrackerTick instead of DriverTick: that method
		// runs for every spawned pawn, including the ones with no driver at all, so the cost of the
		// guard is calls x nanoseconds and the saving only applies to the sub-set with a driver.
		[ThreadStatic] private static long _jobTrackerTicks;
		[ThreadStatic] private static long _jobTrackerWithDriver;

		// End condition breakdown. CheckCurrentToilEndOrFail iterates globalFailConditions and the
		// current toil's endConditions; the per-def total cannot say which of them costs what, which
		// is exactly the open question for HaulToCell. The transpiler brackets every Invoke() with
		// ConditionStart/ConditionEnd, and the slot comes from the loop index pushed by
		// ProbeGlobalSlot/ProbeToilSlot just before get_Item.
		[ThreadStatic] private static ConditionLedger[] _threadConditions;
		// Age at which a condition returned non-Ongoing, in ticks since the toil started. Exact
		// (nothing is sampled here); 128 covers every K the scheduler can produce. The v3 projection
		// is computed from this histogram, never by re-running a condition out of schedule.
		private const int ConditionAgeCap = 128;
		[ThreadStatic] private static long[] _conditionEndAge;
		[ThreadStatic] private static ModeLedger[] _threadModes;
		[ThreadStatic] private static IntervalDeltaLedger[] _threadIntervalDeltas;
		[ThreadStatic] private static ErrorRecoverLedger[] _threadErrors;
		// Buckets: 1, 2, 3, 4, 5-7, 8-14, 15-29, 30+. Index 0 is never used (delta is >= 1).
		private static readonly string[] _intervalDeltaLabels =
			{ "0", "1", "2", "3", "4", "5-7", "8-14", "15-29", "30+" };
		[ThreadStatic] private static long[] _intervalDeltaBuckets;
		// Depth, not a flag: a condition that ends the job starts the next job inside its own
		// EndJobWith, and that chain runs a fresh CheckCurrentToilEndOrFail. A flag would be cleared
		// by the inner call and an error raised later in the chain would be misattributed.
		[ThreadStatic] private static int _conditionDepth;
		// Resolved delegate names per (def, slot). Written once and never cleared: a delegate does
		// not change within a session, and clearing per window would show a name only when that
		// slot happened to be sampled that window.
		[ThreadStatic] private static Dictionary<int, string> _conditionNames;
		// GenClosest searches, split by ThingRequestGroup. Sized from the enum on first use.
		[ThreadStatic] private static SearchLedger[] _threadSearches;

		// --- probe v2: the AI input refresh, the two life-cycle taxes and the wait faction split ---
		// A search is opened by JobGiver_Work's own body, before any giver frame exists, so
		// SavedGiver is -1 for exactly the searches worth attributing. The giver is recovered from
		// the first validator that runs inside the search: HasJobOnThing is a giver frame, and one
		// search validates candidates of one giver only.
		[ThreadStatic] private static int _searchDepth;
		[ThreadStatic] private static int _searchGiver;
		[ThreadStatic] private static EnemyScanLedger _enemyScans;
		[ThreadStatic] private static long _enemyScanStart;
		[ThreadStatic] private static int _enemyScanDepth;
		// Depth, not a flag: a mind-state tick can run another pawn's tick through a lord or a
		// mental-state transition, and the inner call would clear the flag for the outer one.
		[ThreadStatic] private static int _mindStateDepth;
		[ThreadStatic] private static WaitAutoAttackLedger _waitAutoAttacks;
		[ThreadStatic] private static ShortWaitLedger _shortWaits;
		// Who issued the search. Group alone is not enough: BuildingArtificial at 490 us per call
		// can be a chair lookup, a reading chair or a turret mount, and the fix differs. Captured
		// from a sampled stack trace because the group table said "no giver" for 94% of the time
		// and that is exactly the case where the caller is the only useful fact.
		private struct CallerLedger
		{
			public long Samples;
			public long Ticks;
		}

		// 1/64 produced eleven samples in a 779-search window, and the estimate from a single
		// sample was off by an order of magnitude. A stack trace costs a few microseconds and this
		// only runs for searches that came from outside a work giver, so 1/16 is affordable.
		private const int CallerSampleRate = 16;
		[ThreadStatic] private static string[] _callerNames;
		[ThreadStatic] private static CallerLedger[] _callers;
		[ThreadStatic] private static int _callerCount;
		// Not reset per window: a fixed phase would sample the same call site in every window.
		[ThreadStatic] private static int _callerSample;

		// One row per runtime ThinkNode type. The type is discovered at runtime because a mod's
		// giver inherits ThinkNode_JobGiver without overriding TryIssueJobPackage, so the declaring
		// method says nothing and only __instance.GetType() names the real node.
		private struct NodeLedger
		{
			public long Calls;
			public long Self;
			public long Inclusive;
			public long Max;
		}

		private static readonly List<string> _nodeNames = new List<string>(96);
		private static readonly object _nodeLock = new object();
		private static Dictionary<Type, int> _nodeIndex;
		[ThreadStatic] private static NodeLedger[] _threadNodes;
		// Priority rows are a separate table on purpose: a node can be cheap to run and expensive to
		// rank, and mixing the two into one row hides exactly that difference.
		[ThreadStatic] private static NodeLedger[] _threadPriorities;
		// Per-tick and worst-tick accumulators, same indexing as _threadNodes. The worst window
		// average says nothing about the one tick a player feels, so the spike gets its own
		// breakdown instead of being a single number.
		[ThreadStatic] private static long[] _tickNodeSelf;
		[ThreadStatic] private static long[] _worstNodeSelf;
		// GenClosest.ClosestThing_Global_Reachable time, keyed by the think node that was open when
		// the search started. The bucket total says how much the primitive costs; only the node row
		// says whether that is hauling, a work scanner or a joy giver. Kept as a side column instead
		// of being folded into NodeLedger.Self so the existing THINK NODES columns stay as they are.
		[ThreadStatic] private static long[] _nodeSearch;
		[ThreadStatic] private static long[] _nodeSearchCalls;
		[ThreadStatic] private static int _nodeCapacity;
		// Resolved once per end check, so the condition path never re-runs the null and capacity
		// checks between two timestamps.
		[ThreadStatic] private static ConditionLedger[] _conditionTable;
		[ThreadStatic] private static int _conditionSample;
		[ThreadStatic] private static long _conditionStart;
		[ThreadStatic] private static int _conditionSlot;
		[ThreadStatic] private static int _conditionDef = -1;

		// Sum of DriverTick self time, straight from LastSelf(). DriverSelf in the dump is instead a
		// subtraction of the two nested bucket totals, which also removes advances that happened
		// outside DriverTick (StartJob, ReadyForNextToil). When the two disagree the subtraction is
		// the one that is wrong, and this column says by how much.
		[ThreadStatic] private static long _driverExclusive;

		[ThreadStatic] private static long _childTicks;
		// How many probe frames are open right now. The accumulator can only be handed back to a
		// parent that still exists: at depth 0 the parent is the tick itself, which never reads it.
		[ThreadStatic] private static int _depth;
		// Innermost giver, so a search or an enumeration can be charged to whoever asked for it.
		[ThreadStatic] private static int _giver = -1;
		// Self time of the frame End() just closed. Read by the few postfixes that need to attribute
		// self rather than inclusive time; a second accumulator read would be wrong after End has
		// already handed the children back.
		[ThreadStatic] private static long _lastSelf;
		// Bucket of the outermost frame that is open right now, or -1. Written only when a root frame
		// opens at depth 0, cleared when the depth returns to 0.
		[ThreadStatic] private static int _openRoot = -1;
		// Innermost think node that is open right now, or -1. Used only to keep a base call from
		// being counted as a second visit to the same node.
		[ThreadStatic] private static int _openNode = -1;

		private static int _windowTicks;
		private static long _frameTicks;
		private static long _unbalanced;
		private static int _unbalancedRuns;
		private static readonly double _perMs = Stopwatch.Frequency / 1000.0;

		// A single tick can dwarf the whole window. 108 ms of interval action is one freeze, not a
		// throughput problem, and the two need different fixes, so the window has to report the
		// distribution and not only the total. SlowTickMs is the bar for "a player would see this":
		// at 1.25 ms/tick the average frame runs several ticks, so 6 ms is a visible hitch.
		private const int SlowTickMs = 6;
		private static long _frameMax;
		private static int _frameMaxAt;
		private static int _slowTicks;
		private static long _slowTicksTotal;
		private static long _worstTickTicks;
		private static long _worstTickFrameTicks;
		private static int _worstTickAt;
		private static int _worstTickBucket = -1;
		private static int _worstTickJob = -1;
		private static int _worstTickGc;
		// Heaviest frame inside the tick that is currently running.
		private static long _tickWorstTicks;
		private static int _tickWorstBucket = -1;
		private static int _tickWorstJob = -1;
		private static int _gc0AtTickStart;
		private static bool _gcProbeOk = true;
		private static bool _memBaseline;

		// Managed heap at the start of the window plus the collection counters. A 100 ms "call" that
		// coincides with a gen0 collection is the GC, not the code: the probe's own timestamps
		// cannot tell those apart because a pause stops the thread that is being measured.
		private static long _heapStart;
		private static int _gc0Start;
		private static int _gc1Start;
		private static int _gc2Start;

		public static bool Enabled = true;

		// Grows the per-thread node tables to hold at least index+1 rows. _nodeNames is global and
		// _nodeCapacity is per thread, so a thread that first sees a type late still gets the array.
		private static void EnsureNodes(int index)
		{
			if (index < _nodeCapacity)
				return;
			var size = Math.Max(64, index + 32);
			var nodes = new NodeLedger[size];
			if (_threadNodes != null)
				Array.Copy(_threadNodes, nodes, _nodeCapacity);
			_threadNodes = nodes;
			var priorities = new NodeLedger[size];
			if (_threadPriorities != null)
				Array.Copy(_threadPriorities, priorities, _nodeCapacity);
			_threadPriorities = priorities;
			var tick = new long[size];
			if (_tickNodeSelf != null)
				Array.Copy(_tickNodeSelf, tick, _nodeCapacity);
			_tickNodeSelf = tick;
			var worst = new long[size];
			if (_worstNodeSelf != null)
				Array.Copy(_worstNodeSelf, worst, _nodeCapacity);
			_worstNodeSelf = worst;
			// Global searches charged to the node that issued them. Same index space, same growth.
			var search = new long[size];
			if (_nodeSearch != null)
				Array.Copy(_nodeSearch, search, _nodeCapacity);
			_nodeSearch = search;
			var searchCalls = new long[size];
			if (_nodeSearchCalls != null)
				Array.Copy(_nodeSearchCalls, searchCalls, _nodeCapacity);
			_nodeSearchCalls = searchCalls;
			_nodeCapacity = size;
		}

		private static int NodeIndexOf(Type type)
		{
			var map = _nodeIndex;
			if (map != null && map.TryGetValue(type, out var index))
				return index;
			lock (_nodeLock)
			{
				map = _nodeIndex;
				if (map == null)
					_nodeIndex = map = new Dictionary<Type, int>(96);
				if (map.TryGetValue(type, out index))
					return index;
				index = _nodeNames.Count;
				_nodeNames.Add(type.Name);
				map[type] = index;
				return index;
			}
		}

		// A think node frame. It reuses Begin/End so nesting and self-time behave like every other
		// frame, then charges the closed frame to its runtime type instead of to ResidualThink.
		internal static void BeginNode(out Frame frame, Type type, AiProbeBucket bucket)
		{
			Begin(out frame, bucket);
			frame.NodeIndex = NodeIndexOf(type);
			frame.SavedNode = _openNode;
			_openNode = frame.NodeIndex;
			EnsureNodes(frame.NodeIndex);
		}

		internal static void EndNode(AiProbeBucket bucket, Frame frame)
		{
			if (frame.Start == 0)
				return;
			var inclusive = End(bucket, frame);
			var self = _lastSelf;
			var index = frame.NodeIndex;
			var priority = bucket == AiProbeBucket.ThinkPriority;
			var nodes = priority ? _threadPriorities : _threadNodes;
			_openNode = frame.SavedNode;
			if (nodes == null || index < 0 || index >= _nodeCapacity)
				return;
			ref var row = ref nodes[index];
			// A base.TryIssueJobPackage call from an override of the same type is already inside the
			// outer call. Its self time is real and stays, but counting it again halves us/call.
			if (frame.SavedNode != index)
				row.Calls++;
			row.Self += self;
			row.Inclusive += inclusive;
			if (self > row.Max)
				row.Max = self;
			// Only the run table feeds the worst-tick snapshot; priority ranking is not what a
			// player feels as a freeze.
			if (priority)
				return;
			var tick = _tickNodeSelf;
			if (tick != null && index < tick.Length)
				tick[index] += self;
		}

		// Every concrete ThinkNode override of one method. 18 classes override TryIssueJobPackage and
		// 23 override GetPriority; patching all of them is cheap and needs no per-class patch body.
		// JobGiver_Work is skipped for TryIssueJobPackage because it already has a dedicated frame.
		internal static List<MethodBase> NodeMethods(string name)
		{
			var result = new List<MethodBase>(32);
			var args = name == "GetPriority"
				? new[] { typeof(Pawn) }
				: new[] { typeof(Pawn), typeof(JobIssueParams) };
			Type[] types;
			try
			{
				types = typeof(ThinkNode).Assembly.GetTypes();
			}
			catch (ReflectionTypeLoadException e)
			{
				// A partial list is still useful: every type that loaded wrong is one we would have
				// reported as residual anyway.
				types = e.Types;
			}
			for (var i = 0; i < types.Length; i++)
			{
				var type = types[i];
				// An abstract class is still a target: ThinkNode_JobGiver and ThinkNode_Conditional
				// are both abstract and both carry the implementation every mod giver inherits. The
				// method check below is what filters the truly abstract ones.
				if (type == null || !typeof(ThinkNode).IsAssignableFrom(type))
					continue;
				if (name != "GetPriority" && type == typeof(JobGiver_Work))
					continue;
				MethodInfo method;
				try
				{
					method = type.GetMethod(name, BindingFlags.Public | BindingFlags.Instance |
						BindingFlags.DeclaredOnly, null, args, null);
				}
				catch (AmbiguousMatchException)
				{
					continue;
				}
				if (method == null || method.IsAbstract || !method.IsVirtual)
					continue;
				if (!result.Contains(method))
					result.Add(method);
			}
			// An empty TargetMethods makes Harmony skip the whole patch class, which would silently
			// disable the probe. Falling back to a method that definitely exists keeps the plugin
			// installed and makes the failure visible as a zero row instead of a missing table.
			if (result.Count == 0)
			{
				var fallbackType = name == "GetPriority" ? typeof(ThinkNode) : typeof(ThinkNode_Priority);
				var fallback = fallbackType.GetMethod(name, BindingFlags.Public | BindingFlags.Instance,
					null, args, null);
				if (fallback != null)
					result.Add(fallback);
			}
			if (name == "GetPriority")
				PatchedPriorityNodes = result.Count;
			else
				PatchedIssueNodes = result.Count;
			return result;
		}

		// How many methods the dynamic patch actually installed. Printed in the table header because
		// a partial install looks exactly like "the tree is cheap" otherwise.
		internal static int PatchedIssueNodes;
		internal static int PatchedPriorityNodes;
		// Three in vanilla: JobGiver_GetJoy plus the InBed and InGatheringArea overrides. Printed in
		// the joy header for the same reason as the two above.
		internal static int PatchedJoyAttempts;

		private static Ledger[] Buckets()
		{
			var buckets = _threadBuckets;
			if (buckets == null)
			{
				buckets = new Ledger[(int)AiProbeBucket.Count];
				for (var i = 0; i < buckets.Length; i++)
					buckets[i] = new Ledger();
				_threadBuckets = buckets;
			}
			return buckets;
		}

		private static ShapeLedger[] Shapes()
		{
			var shapes = _threadShapes;
			if (shapes == null)
			{
				shapes = new ShapeLedger[(int)DriverShape.Count];
				_threadShapes = shapes;
			}
			return shapes;
		}

		private static SearchLedger[] Searches()
		{
			var searches = _threadSearches;
			if (searches == null)
			{
				var max = 0;
				foreach (ThingRequestGroup group in Enum.GetValues(typeof(ThingRequestGroup)))
				{
					if ((int)group > max)
						max = (int)group;
				}
				searches = new SearchLedger[max + 1];
				_threadSearches = searches;
			}
			return searches;
		}

		// Self time of one GenClosest search, charged to its ThingRequestGroup and to whether it was
		// issued from inside a work giver. The ledger alone cannot tell "a haul search that ran 800
		// candidates" from "an attack-target probe that found nothing", and those need opposite fixes.
		internal static void RecordSearchGroup(ThingRequestGroup group, long self, bool free)
		{
			var table = Searches();
			var index = (int)group;
			if (index < 0 || index >= table.Length)
				return;
			table[index].Calls++;
			table[index].Self += self;
			if (self > table[index].Max)
				table[index].Max = self;
			if (!free)
				return;
			table[index].FreeCalls++;
			table[index].FreeSelf += self;
		}

		// One sampled stack trace per CallerSampleRate searches, keyed by the first RimWorld/Verse
		// frame above GenClosest itself. Sampling keeps the cost near zero: 730 searches per window
		// at 150 pawns, so about 11 traces, and a trace is only taken for the no-giver case where
		// the group table has nothing else to say.
		internal static void RecordSearchCaller()
		{
			if (++_callerSample % CallerSampleRate != 0)
				return;
			string key = null;
			try
			{
				var trace = new StackTrace(1, false);
				for (var i = 0; i < trace.FrameCount; i++)
				{
					var method = trace.GetFrame(i)?.GetMethod();
					if (method == null)
						continue;
					var type = method.DeclaringType;
					// GenClosest is the callee, and the Harmony wrapper lives in our own namespace.
					if (type == null || type == typeof(GenClosest))
						continue;
					var ns = type.Namespace;
					if (ns == null || (!ns.StartsWith("RimWorld") && !ns.StartsWith("Verse")))
						continue;
					key = type.Name + "." + method.Name;
					break;
				}
			}
			catch (Exception)
			{
				// A stripped frame or a missing method is not worth losing the window over.
				return;
			}
			if (key == null)
				return;

			var names = _callerNames;
			var table = _callers;
			if (names == null || table == null)
			{
				names = new string[16];
				table = new CallerLedger[16];
				_callerNames = names;
				_callers = table;
			}
			for (var i = 0; i < _callerCount; i++)
			{
				if (!string.Equals(names[i], key, StringComparison.Ordinal))
					continue;
				table[i].Samples++;
				table[i].Ticks += _lastSelf;
				return;
			}
			if (_callerCount == names.Length)
				return;
			names[_callerCount] = key;
			table[_callerCount].Samples = 1;
			table[_callerCount].Ticks = _lastSelf;
			_callerCount++;
		}

		private static Dictionary<Pawn, PawnCost> Pawns()
		{
			var pawns = _threadPawns;
			if (pawns == null)
			{
				pawns = new Dictionary<Pawn, PawnCost>(256);
				_threadPawns = pawns;
			}
			return pawns;
		}

		private static GiverLedger[] Givers()
		{
			var givers = _threadGivers;
			if (givers == null)
			{
				givers = new GiverLedger[DefDatabase<WorkGiverDef>.AllDefsListForReading.Count + 1];
				_threadGivers = givers;
			}
			return givers;
		}

		// One grower for the five per-def tables. They all key off JobDef.index and all need the
		// same capacity, so a single helper keeps them from drifting apart.
		private static JobLedger[] Table(ref JobLedger[] table)
		{
			var needed = DefDatabase<JobDef>.AllDefsListForReading.Count + 1;
			if (table == null || table.Length < needed)
				table = new JobLedger[needed];
			return table;
		}

		internal static void Begin(out Frame frame, AiProbeBucket bucket = AiProbeBucket.Count)
		{
			frame.SavedChild = _childTicks;
			frame.SavedGiver = _giver;
			frame.SavedRoot = _openRoot;
			frame.GiverIndex = -1;
			frame.JobDefIndex = -1;
			frame.JoyIndex = -1;
			frame.Shape = 0;
			frame.Skip = 0;
			frame.NodeIndex = -1;
			frame.SavedNode = -1;
			frame.ToilIndex = 0;
			frame.Tick = default(TickClass);
			frame.IntervalDelta = 0;
			frame.IntervalAction = false;
			frame.ShortWait = false;
			_childTicks = 0;
			// Only a root declares itself, and only at depth 0. A root that opens while another root
			// is already open (CheckForJobOverride -> DetermineNextJob -> constant tree) is recorded
			// on the *outer* root, which is how the duplicate in AI TOTAL gets measured.
			if (_depth == 0)
				_openRoot = bucket == AiProbeBucket.Count ? -1 : (int)bucket;
			_depth++;
			// Read the clock last: bookkeeping above is probe overhead and must not be charged to
			// the frame it is timing.
			frame.Start = Stopwatch.GetTimestamp();
		}

		// Called after Begin, so SavedGiver already holds the enclosing giver and End restores it.
		internal static void EnterGiver(ref Frame frame, int index)
		{
			frame.GiverIndex = index;
			_giver = index;
			// The first validator inside a search names the giver that issued it: JobGiver_Work
			// calls GenClosest from its own loop, where no giver frame is open yet.
			if (_searchDepth > 0 && _searchGiver < 0 && index >= 0)
				_searchGiver = index;
		}

		// Self time of the frame that End() just closed, in stopwatch ticks.
		internal static long LastSelf()
		{
			return _lastSelf;
		}

		// DriverTick's body is a straight line -- preTickActions, tickAction, mote -- with no frame
		// of its own around the first two, so a transpiler brackets them. These are wall clock, not
		// subtracted self: a nested probe inside tickAction (ApplyBedRelatedEffects, Learn, ...) is
		// already taken out of DriverSelf, but it still counts here. Read them as a split of the
		// driver body, never add them to a total.
		[ThreadStatic] private static long _preTickStart;
		// Which def the pre-tick actions belong to. Probe_DriverTick sets it, EndPreTick charges the
		// wall time to that def, so the dump names the job a mod attached work to instead of
		// reporting one anonymous lump.
		[ThreadStatic] private static int _driverJobDef = -1;
		[ThreadStatic] private static long _tickActionStart;
		[ThreadStatic] private static int _preTickDepth;
		[ThreadStatic] private static int _tickActionDepth;

		internal static void BeginPreTick(Action action)
		{
			if (_preTickDepth++ == 0)
			{
				// Resolve the delegate before reading the clock: the dictionary lookup is probe
				// overhead and otherwise lands inside every measured tickAction on tiny lambdas.
				_preTickDelegate = DelegateIndexOf(action);
				_preTickStart = Stopwatch.GetTimestamp();
			}
		}

		internal static void EndPreTick()
		{
			if (_preTickDepth <= 0)
				return;
			if (--_preTickDepth != 0 || _preTickStart == 0)
				return;
			var ticks = Stopwatch.GetTimestamp() - _preTickStart;
			AddBody(AiProbeBucket.ToilPreTick, ticks);
			RecordPreTick(_driverJobDef, ticks);
			RecordDelegateBody(_preTickDelegate, _driverJobDef, ticks, true);
			_preTickDelegate = -1;
			_preTickStart = 0;
		}

		internal static void BeginTickAction(Action action)
		{
			if (_tickActionDepth++ == 0)
			{
				_tickActionDelegate = DelegateIndexOf(action);
				_tickActionStart = Stopwatch.GetTimestamp();
			}
		}

		internal static void EndTickAction()
		{
			if (_tickActionDepth <= 0)
				return;
			if (--_tickActionDepth != 0 || _tickActionStart == 0)
				return;
			var ticks = Stopwatch.GetTimestamp() - _tickActionStart;
			AddBody(AiProbeBucket.ToilTickAction, ticks);
			RecordTickAction(_driverJobDef, ticks);
			RecordDelegateBody(_tickActionDelegate, _driverJobDef, ticks, false);
			_tickActionDelegate = -1;
			_tickActionStart = 0;
		}

		// A transpiler brackets a call inside a hot vanilla method with BeginInline / EndInline.
		// The begin call consumes its bucket argument, so the call's own arguments and return value
		// stay untouched on the stack. The frame is ordinary nested bookkeeping: it is subtracted
		// from the parent's self and its inclusive time is available to the report.
		private static void PushInline(AiProbeBucket bucket, int delegateId)
		{
			var stack = _inlineProbes;
			if (stack == null)
			{
				stack = new InlineProbeSlot[16];
				_inlineProbes = stack;
			}
			var index = _inlineProbeDepth;
			if (index < stack.Length)
			{
				stack[index].Bucket = (int)bucket;
				stack[index].DelegateId = delegateId;
				stack[index].JobDefIndex = _driverJobDef;
				stack[index].Active = true;
				Begin(out stack[index].Frame, bucket);
			}
			_inlineProbeDepth++;
		}

		internal static void BeginInline(AiProbeBucket bucket)
		{
			PushInline(bucket, -1);
		}

		internal static void BeginToilCleanup()
		{
			PushInline(AiProbeBucket.ToilCleanup, -1);
		}

		internal static void BeginToilPreInit(Action action)
		{
			PushInline(AiProbeBucket.ToilPreInit, DelegateIndexOf(action));
		}

		internal static void BeginToilInit(Action action)
		{
			PushInline(AiProbeBucket.ToilInit, DelegateIndexOf(action));
		}

		internal static void EndInline()
		{
			if (_inlineProbeDepth <= 0)
				return;
			_inlineProbeDepth--;
			var stack = _inlineProbes;
			if (stack == null || _inlineProbeDepth >= stack.Length)
				return;
			ref var slot = ref stack[_inlineProbeDepth];
			if (!slot.Active)
				return;
			slot.Active = false;
			var bucket = (AiProbeBucket)slot.Bucket;
			var inclusive = End(bucket, slot.Frame);
			var self = LastSelf();
			var job = slot.JobDefIndex;
			switch (bucket)
			{
				case AiProbeBucket.ToilCleanup:
					RecordToilPhaseJob(ref _threadToilCleanup, job, inclusive);
					break;
				case AiProbeBucket.ToilPreInit:
					RecordToilPhaseJob(ref _threadToilPreInit, job, inclusive);
					RecordToilDelegate(slot.DelegateId, job, inclusive, self, true);
					break;
				case AiProbeBucket.ToilInit:
					RecordToilPhaseJob(ref _threadToilInit, job, inclusive);
					RecordToilDelegate(slot.DelegateId, job, inclusive, self, false);
					break;
			}
		}

		// job.mote.Maintain(). A depth counter keeps a nested DriverTick from closing the outer
		// frame early; the time is wall clock and already taken out of DriverSelf by AddBody's
		// bucket only in the ledger sense (DriverTick's own self does not subtract it, exactly
		// like preTickActions / tickAction).
		internal static void BeginMote()
		{
			if (_moteDepth++ == 0)
				_moteStart = Stopwatch.GetTimestamp();
		}

		internal static void EndMote()
		{
			if (_moteDepth <= 0)
				return;
			if (--_moteDepth != 0 || _moteStart == 0)
				return;
			var ticks = Stopwatch.GetTimestamp() - _moteStart;
			_moteStart = 0;
			AddBody(AiProbeBucket.ToilMote, ticks);
			RecordMote(_driverJobDef, ticks);
		}

		// StartJob's reservation call. TryMakePreToilReservations is abstract, so there is no body to
		// patch; the frame is opened by a transpiler around the call instead. A depth counter keeps a
		// nested StartJob (an override that fails and starts a recovery job) from closing the frame
		// early.
		[ThreadStatic] private static long _reservationStart;
		[ThreadStatic] private static int _reservationDepth;

		internal static void BeginReservations()
		{
			if (_reservationDepth++ == 0)
				_reservationStart = Stopwatch.GetTimestamp();
		}

		internal static void EndReservations()
		{
			if (_reservationDepth <= 0)
				return;
			if (--_reservationDepth != 0 || _reservationStart == 0)
				return;
			AddBody(AiProbeBucket.PreToilReservations, Stopwatch.GetTimestamp() - _reservationStart);
			_reservationStart = 0;
		}

		private static void AddBody(AiProbeBucket bucket, long ticks)
		{
			var ledger = Buckets()[(int)bucket];
			ledger.Calls++;
			ledger.Self += ticks;
			// Leaf segments have no separately probed children of their own, so inclusive mirrors
			// self. Printing 0 there would look like a broken row.
			ledger.Inclusive += ticks;
			if (ticks > ledger.Max)
				ledger.Max = ticks;
			if (ticks > ledger.InclusiveMax)
				ledger.InclusiveMax = ticks;
		}

		// A transpiler that finds no anchor must say so once and leave vanilla alone. Silence would
		// look identical to "the probe ran and measured nothing", which is the failure mode this
		// project's conventions call out explicitly.
		private static bool _unmatchedWarned;

		internal static void WarnUnmatched(string target)
		{
			if (_unmatchedWarned)
				return;
			_unmatchedWarned = true;
			YaOptMod.Warning("[YaOpt-Probe] no anchor in " + target +
				"; that split is disabled for this run (vanilla behaviour kept)");
		}

		// True when the prefix actually ran. A patch installed ahead of ours that returns false skips
		// every later prefix but still runs the postfix, which then receives the default frame.
		internal static bool IsOpen(Frame frame)
		{
			return frame.Start != 0;
		}

		internal static long End(AiProbeBucket bucket, Frame frame)
		{
			// A prefix that returns false skips every later prefix but not the postfix, so a frame
			// that was never opened arrives here with Start == 0. Recording it would add a
			// timestamp-sized sample and overwrite the parent accumulator.
			if (frame.Start == 0)
				return 0;

			var inclusive = Stopwatch.GetTimestamp() - frame.Start;
			var self = inclusive - _childTicks;
			if (self < 0)
				self = 0;
			if (_depth > 0)
				_depth--;
			// Only frames that are nested inside an open interval frame are charged to it. At this
			// point _depth is the parent's depth, so 0 means this was the interval root itself.
			if (_intervalDepth > 0 && _depth > 0)
			{
				var intervalChild = _intervalChild;
				if (intervalChild != null && (int)bucket < intervalChild.Length)
				{
					intervalChild[(int)bucket] += inclusive;
					_intervalChildCalls[(int)bucket]++;
				}
			}
			// Only a nested frame hands its inclusive time to a parent. At depth 0 there is no
			// parent frame, so writing the value back would leave a leftover in the accumulator at
			// the end of every single tick -- which is exactly what an earlier version reported as
			// "unbalanced frame" on 600 of 600 ticks.
			_childTicks = _depth > 0 ? frame.SavedChild + inclusive : 0;
			if (_depth == 0)
				_openRoot = -1;
			_giver = frame.SavedGiver;
			_lastSelf = self;

			// Charged to the tick that is running, so ExitTick can say which frame owned the slow
			// tick instead of only how long it took. Only an outermost frame qualifies: a nested
			// end check or search would otherwise win every time its parent already did, and the
			// answer we want is "which unit of work owned the tick".
			if (_depth == 0 && inclusive > _tickWorstTicks)
			{
				_tickWorstTicks = inclusive;
				_tickWorstBucket = (int)bucket;
				_tickWorstJob = frame.JobDefIndex;
			}

			var tickBuckets = _tickBucketSelf;
			if (tickBuckets != null && (int)bucket < tickBuckets.Length)
				tickBuckets[(int)bucket] += self;

			var ledger = Buckets()[(int)bucket];
			ledger.Calls++;
			ledger.Self += self;
			ledger.Inclusive += inclusive;
			if (self > ledger.Max)
				ledger.Max = self;
			if (inclusive > ledger.InclusiveMax)
				ledger.InclusiveMax = inclusive;
			// A root that ran inside another root is counted twice by AI TOTAL. Record how much, so
			// the dump can print the raw and the de-duplicated figure side by side.
			if (frame.SavedRoot >= 0)
				ledger.Nested += inclusive;
			return inclusive;
		}

		// The tick root owns the accumulator and the depth counter. A frame that never closed (the
		// original threw, so no postfix ran) would otherwise leave both stuck for the rest of the
		// session, which silences the check instead of reporting it.
		// Per-bucket self for the tick in progress. Without this the worst tick can only be
		// attributed when its heaviest frame is a think node; on the 149-pawn window the 10.1 ms
		// tick was a driver interval action and the node table showed 1.1 ms of it.
		[ThreadStatic] private static long[] _tickBucketSelf;
		[ThreadStatic] private static long[] _worstBucketSelf;

		internal static void EnterTick()
		{
			if (_depth != 0 || _childTicks != 0)
			{
				_unbalanced += _childTicks;
				_unbalancedRuns++;
			}
			_childTicks = 0;
			_depth = 0;
			_intervalDepth = 0;
			_giver = -1;
			_openRoot = -1;
			_openNode = -1;
			// DriverTick wraps its whole body in try/catch (IL_0000 .try, handler at IL_01a5), so a
			// throwing tickAction skips the inserted End call and leaves the depth counter stuck at
			// one. Resetting at the tick boundary makes that self-healing: at worst the rest of the
			// tick goes unmeasured, instead of every later tick for the session.
			_preTickDepth = 0;
			_tickActionDepth = 0;
			_moteDepth = 0;
			_conditionDepth = 0;
			_reservationDepth = 0;
			_reservationStart = 0;
			_inlineProbeDepth = 0;
			_preTickStart = 0;
			_preTickDelegate = -1;
			_tickActionStart = 0;
			_tickActionDelegate = -1;
			_moteStart = 0;
			// The collision site tag is set by a transpiler inside PatherTick. A throwing pather
			// frame can skip its End, so clear the tag and depth here as well.
			ResetPatherTickState();
			_tickWorstTicks = 0;
			_tickWorstBucket = -1;
			_tickWorstJob = -1;
			_driverJobDef = -1;
			var tickBuckets = _tickBucketSelf;
			if (tickBuckets == null)
			{
				tickBuckets = new long[(int)AiProbeBucket.Count];
				_tickBucketSelf = tickBuckets;
				_worstBucketSelf = new long[(int)AiProbeBucket.Count];
			}
			Array.Clear(tickBuckets, 0, tickBuckets.Length);
			// Only the rows that exist are cleared. The array grows on demand, so its length is an
			// upper bound and clearing all of it would be wasted work on every one of 600 ticks.
			var tickNodes = _tickNodeSelf;
			if (tickNodes != null)
			{
				var live = _nodeNames.Count;
				if (live > tickNodes.Length)
					live = tickNodes.Length;
				Array.Clear(tickNodes, 0, live);
			}
			_gc0AtTickStart = GcCount(0);
			// Reset runs at the end of a dump, so the very first window has no baseline. Take it
			// here once, before any work of this tick has been done.
			if (!_memBaseline)
			{
				_heapStart = GC.GetTotalMemory(false);
				_gc0Start = _gc0AtTickStart;
				_gc1Start = GcCount(1);
				_gc2Start = GcCount(2);
				_memBaseline = true;
			}
		}

		internal static void ExitTick(long startedAt)
		{
			// A leaked frame does not have to leave a non-zero accumulator behind: Begin clears it,
			// so an exception thrown before the first child frame leaves zero but leaves the depth
			// wrong. Both signals count.
			if (_depth != 0)
			{
				_unbalanced += _childTicks;
				_unbalancedRuns++;
			}
			_childTicks = 0;
			_depth = 0;
			_intervalDepth = 0;
			_giver = -1;
			_openRoot = -1;
			_openNode = -1;
			_driverJobDef = -1;
			var frame = Stopwatch.GetTimestamp() - startedAt;
			if (frame > SlowTickMs * _perMs)
			{
				_slowTicks++;
				_slowTicksTotal += frame;
				if (frame > _worstTickTicks)
				{
					_worstTickTicks = frame;
					_worstTickAt = _windowTicks + 1;
					_worstTickBucket = _tickWorstBucket;
					_worstTickJob = _tickWorstJob;
					_worstTickFrameTicks = _tickWorstTicks;
					// Snapshot the per-node self of this tick. The window average cannot say which
					// node produced a 9.4 ms think; this can, because it keeps the spike's own rows
					// instead of the sum of 600 ticks.
					var tickNodes = _tickNodeSelf;
					var worstNodes = _worstNodeSelf;
					if (tickNodes != null && worstNodes != null && tickNodes.Length == worstNodes.Length)
						Array.Copy(tickNodes, worstNodes, tickNodes.Length);
					var tickBuckets = _tickBucketSelf;
					var worstBuckets = _worstBucketSelf;
					if (tickBuckets != null && worstBuckets != null && tickBuckets.Length == worstBuckets.Length)
						Array.Copy(tickBuckets, worstBuckets, tickBuckets.Length);
					// A pause on this thread also lands inside the frame it interrupted, so a
					// collection here is the difference between "this code is slow" and "the GC
					// stopped the world while this code happened to be on the stack".
					_worstTickGc = GcCount(0) - _gc0AtTickStart;
				}
			}
			Tick(frame);
		}

		// GC.CollectionCount is a runtime call, not a field read. One per tick is enough to answer
		// whether a hitch was a collection, and if the runtime refuses the call it must not throw
		// once per tick for the rest of the session.
		private static int GcCount(int generation)
		{
			if (!_gcProbeOk)
				return 0;
			try
			{
				return GC.CollectionCount(generation);
			}
			catch (Exception)
			{
				_gcProbeOk = false;
				return 0;
			}
		}

		internal static void RecordGiver(int index, long self, bool entry)
		{
			if (index < 0)
				return;
			var givers = Givers();
			if (index >= givers.Length)
				return;
			givers[index].Self += self;
			if (entry)
				givers[index].Calls++;
		}

		internal static void RecordGiverJobResult(int index)
		{
			// Float-menu validation can also call JobOnThing outside an AI decision. Only count
			// results produced while a probe frame (normally JobGiver_Work or one of its giver
			// frames) is open.
			if (_depth == 0 || index < 0)
				return;
			var givers = Givers();
			if (index < givers.Length)
				givers[index].Offers++;
		}

		// Charged to the giver that was innermost when the search started, not to whoever happens to
		// be running when it ends.
		internal static void RecordGiverSearch(int index, long inclusive)
		{
			if (index < 0)
				return;
			var givers = Givers();
			if (index < givers.Length)
				givers[index].Search += inclusive;
		}

		internal static void RecordGiverEnum(int index, long inclusive)
		{
			if (index < 0)
				return;
			var givers = Givers();
			if (index < givers.Length)
				givers[index].Enum += inclusive;
		}

		// --- joy ---------------------------------------------------------------------

		// One row per JoyGiverDef, indexed by Def.index. JoyGiverDef is its own database, so index is
		// dense from 0 and the dump can name a row straight out of AllDefsListForReading; no name
		// registry is needed. Same NodeLedger shape as the think-node rows because the dump prints
		// the same five columns.
		[ThreadStatic] private static NodeLedger[] _threadJoy;

		private static NodeLedger[] JoyRows()
		{
			var rows = _threadJoy;
			var needed = DefDatabase<JoyGiverDef>.DefCount + 1;
			if (rows != null && rows.Length >= needed)
				return rows;
			rows = new NodeLedger[needed];
			_threadJoy = rows;
			return rows;
		}

		// The def is the whole point of the frame: the think-node row already says GetJoy ran, and
		// only the def says which of the 22 givers was asked and how often it was asked in a row.
		internal static void BeginJoyAttempt(out Frame frame, JoyGiverDef def)
		{
			Begin(out frame, AiProbeBucket.JoyAttempt);
			frame.JoyIndex = def != null ? def.index : -1;
		}

		internal static void EndJoyAttempt(Frame frame)
		{
			if (frame.Start == 0)
				return;
			var inclusive = End(AiProbeBucket.JoyAttempt, frame);
			var index = frame.JoyIndex;
			var rows = JoyRows();
			if (index < 0 || index >= rows.Length)
				return;
			ref var row = ref rows[index];
			row.Calls++;
			row.Self += _lastSelf;
			row.Inclusive += inclusive;
			if (_lastSelf > row.Max)
				row.Max = _lastSelf;
		}

		// Lives here because the table and the counter have to agree on the index space, which is
		// the same reason NodeIndexOf does. Dump-time only, so an unseen type is simply zero.
		internal static long NodeCalls(Type type)
		{
			var map = _nodeIndex;
			if (map == null || !map.TryGetValue(type, out var index))
				return 0;
			var nodes = _threadNodes;
			if (nodes == null || index >= _nodeCapacity)
				return 0;
			return nodes[index].Calls;
		}

		// The think node that is running right now, or -1. A frame opened inside one (a search, a
		// target query) needs it at prefix time, because End has already restored the value by the
		// time the postfix runs.
		internal static int OpenNode
		{
			get { return _openNode; }
		}

		// Search time charged to the node that issued it, not the node that was running when the
		// search returned. Nested searches inherit the outer node, which is what the caller wants:
		// the inner search exists because the outer one asked a validator.
		internal static void RecordNodeSearch(int index, long inclusive)
		{
			if (index < 0 || index >= _nodeCapacity)
				return;
			var table = _nodeSearch;
			var calls = _nodeSearchCalls;
			if (table == null || calls == null)
				return;
			table[index] += inclusive;
			calls[index]++;
		}

		// --- probe v2 ----------------------------------------------------------------

		// Opened by Probe_ClosestThingReachable. Nested searches keep the outer giver: an inner
		// search is issued by a validator of the outer one and belongs to the same giver.
		internal static void EnterSearch()
		{
			if (_searchDepth++ == 0)
				_searchGiver = -1;
		}

		internal static void ExitSearch()
		{
			if (_searchDepth > 0)
				_searchDepth--;
		}

		// SavedGiver is the giver that was innermost when the search opened, which is -1 for every
		// search issued from JobGiver_Work's own loop. The validator that the search runs is a
		// giver frame, so the first one seen inside the search names the giver the search belongs
		// to. Falling back to SavedGiver keeps searches issued from inside a validator attributed
		// the way they were before this existed.
		internal static int SearchGiver(int savedGiver)
		{
			if (_searchGiver >= 0)
				return _searchGiver;
			return savedGiver;
		}

		internal static void EnterMindStateTick()
		{
			_mindStateDepth++;
		}

		internal static void ExitMindStateTick()
		{
			if (_mindStateDepth > 0)
				_mindStateDepth--;
		}

		// Depth, not a flag: a conditional think node can call this while the mind-state refresh is
		// already inside it, and a bare flag would let the inner call clear the outer timestamp.
		internal static void BeginEnemyScan()
		{
			if (_enemyScanDepth++ == 0)
				_enemyScanStart = Stopwatch.GetTimestamp();
		}

		// EnemiesAreNearby is a leaf: no probed frame opens inside it, so this wall time is also its
		// self time. The three splits are counters, not timers, and each answers a different
		// question (see EnemyScanLedger).
		internal static void EndEnemyScan(Pawn pawn, bool result)
		{
			if (_enemyScanDepth == 0)
				return;
			if (--_enemyScanDepth != 0)
				return;
			var start = _enemyScanStart;
			_enemyScanStart = 0;
			if (start == 0)
				return;
			var ticks = Stopwatch.GetTimestamp() - start;
			var ledger = _enemyScans ?? (_enemyScans = new EnemyScanLedger());
			ledger.Calls++;
			ledger.Self += ticks;
			if (ticks > ledger.Max)
				ledger.Max = ticks;
			if (_mindStateDepth > 0)
			{
				ledger.MindCalls++;
				ledger.MindSelf += ticks;
			}
			if (pawn != null && pawn.Faction == Faction.OfPlayer)
			{
				ledger.OwnCalls++;
				ledger.OwnSelf += ticks;
			}
			if (!result)
				ledger.EmptyCalls++;
		}

		// CheckForAutoAttack's 9-cell scan. The player/other split decides whether the hostile-
		// presence shortcut reaches most of it: the shortcut is only exact for player-faction pawns.
		internal static void RecordWaitAutoAttack(bool playerFaction, long self)
		{
			var ledger = _waitAutoAttacks ?? (_waitAutoAttacks = new WaitAutoAttackLedger());
			if (playerFaction)
			{
				ledger.PlayerCalls++;
				ledger.PlayerSelf += self;
			}
			else
			{
				ledger.OtherCalls++;
				ledger.OtherSelf += self;
			}
		}

		// True for the 1-tick Wait_MaintainPosture that vanilla inserts after a successful job.
		// A real maintain-posture job (rituals, guards) carries a much larger expiryInterval, so
		// the def alone would mix the tax with real work.
		internal static bool IsShortWait(Job job)
		{
			return job != null && job.def == JobDefOf.Wait_MaintainPosture && job.expiryInterval <= 1;
		}

		internal static void RecordShortWaitStart(long inclusive)
		{
			var ledger = _shortWaits ?? (_shortWaits = new ShortWaitLedger());
			ledger.Starts++;
			ledger.StartTicks += inclusive;
		}

		internal static void RecordShortWaitAdvance(long inclusive)
		{
			var ledger = _shortWaits ?? (_shortWaits = new ShortWaitLedger());
			ledger.Advances++;
			ledger.AdvanceTicks += inclusive;
		}

		// Self, not inclusive: EndCurrentJob's inclusive contains the entire follow-up think, which
		// is the thing this tax delays rather than a part of it.
		internal static void RecordShortWaitEnd(long self)
		{
			var ledger = _shortWaits ?? (_shortWaits = new ShortWaitLedger());
			ledger.Ends++;
			ledger.EndTicks += self;
		}

		// Maintain-posture branch decisions, indexed by MaintainPostureOutcome. The churn ledger
		// above only sees the jobs that were built, so on its own it cannot separate "the branch is
		// mostly unreachable" from "the branch is mostly captured". Every call records exactly one
		// outcome, so the sum is the number of times vanilla reached the branch with a pather.
		private static readonly int[] _maintainPosture = new int[8];

		internal static int[] MaintainPostureCounts => _maintainPosture;

		internal static void RecordMaintainPosture(byte outcome)
		{
			if (outcome < _maintainPosture.Length)
				_maintainPosture[outcome]++;
		}

		internal static void ResetMaintainPosture()
		{
			Array.Clear(_maintainPosture, 0, _maintainPosture.Length);
		}

		internal static void RecordShape(byte shape, long self)
		{
			var shapes = Shapes();
			if (shape >= shapes.Length)
				return;
			shapes[shape].Calls++;
			shapes[shape].Self += self;
		}

		// Classifies the tick the way a skip guard would have to, and records why. The predicate is
		// deliberately stricter than DriverShape.BareWait: it also requires an event or never
		// completion, no mote and no conditions on either side. BareWait only says the toil has
		// nothing to run, which is also true of a Delay toil whose only purpose is to count down.
		internal const ushort SkipNever = 1;
		internal const ushort SkipArrival = 2;
		internal const ushort SkipTimer = 4;
		internal const ushort SkipMote = 8;
		internal const ushort SkipPreTick = 16;
		internal const ushort SkipNoToil = 32;
		internal const ushort SkipGoto = 64;
		internal const ushort SkipGotoExitMap = 128;
		internal const ushort SkipGotoFacing = 256;

		internal static ushort ClassifySkip(JobDriver driver)
		{
			var toil = driver.CurToil;
			if (toil == null)
				return SkipNoToil;

			var job = driver.job;
			var flags = 0;
			// JobDriver_Goto is reported even when it is not passive, because the reason it is not
			// passive is exactly what the dump needs to argue about: an unconditional exit-map
			// preTick and, rarely, a facing tickAction.
			if (job != null && job.def == JobDefOf.Goto)
			{
				flags |= SkipGoto;
				if (job.exitMapOnArrival)
					flags |= SkipGotoExitMap;
				if (toil.tickAction != null)
					flags |= SkipGotoFacing;
			}

			var hasMote = job != null && job.mote != null;
			if (hasMote)
				flags |= SkipMote;
			if (toil.preTickActions != null)
				flags |= SkipPreTick;
			if (toil.tickAction != null || toil.preTickActions != null || hasMote)
				return (ushort)flags;
			if ((toil.endConditions != null && toil.endConditions.Count > 0) ||
				(driver.globalFailConditions != null && driver.globalFailConditions.Count > 0))
				return (ushort)flags;

			switch (toil.defaultCompleteMode)
			{
				case ToilCompleteMode.Never:
					flags |= SkipNever;
					break;
				case ToilCompleteMode.PatherArrival:
					flags |= SkipArrival;
					break;
				case ToilCompleteMode.Delay:
					flags |= SkipTimer;
					break;
			}
			return (ushort)flags;
		}

		// Everything a v3 guard needs to decide this tick, computed before the body runs. The mode is
		// derived from the shape of the *current* toil, and the skip decision from the toil age and
		// the deadline, so this reads no state the vanilla tick is about to change.
		internal struct TickClass
		{
			public byte Mode;
			public int K;
			public bool HasConditions;
			public bool Skippable;
			public bool SentinelWake;
			public bool DeadlineTick;
		}

		internal static TickClass ClassifyTick(JobDriver driver)
		{
			var result = default(TickClass);
			var toil = driver.CurToil;
			if (toil == null)
			{
				result.Mode = (byte)DriverMode.NoToil;
				result.K = 1;
				return result;
			}

			var job = driver.job;
			var hasTick = toil.tickAction != null;
			var hasPre = toil.preTickActions != null && toil.preTickActions.Count > 0;
			var hasMote = job != null && job.mote != null;
			// Goto's preTick is the exit-map gate, which the shape test below ignores. The exact
			// driver type is required: a mod subclass can change MakeNewToils and the count checks
			// would then only prove a number, not the vanilla behaviour.
			if (job != null && job.def == JobDefOf.Goto && driver.GetType() == typeof(JobDriver_Goto) &&
				toil.defaultCompleteMode == ToilCompleteMode.PatherArrival && !hasTick && !hasMote &&
				!job.exitMapOnArrival && !job.failIfCantJoinOrCreateCaravan &&
				!job.GetTarget(TargetIndex.A).HasThing && toil.preTickActions != null &&
				toil.preTickActions.Count == 1 &&
				toil.endConditions != null && toil.endConditions.Count == 3)
			{
				result.Mode = (byte)DriverMode.GotoPassive;
				result.K = 60;
				result.HasConditions = true;
				// The three vanilla FailOn delegates are shape-checked above, not evaluated. The tick
				// is still owed a sentinel, so age 0 and every 60th tick are mandatory.
				result.SentinelWake = driver.debugTicksSpentThisToil % 60 == 0;
				result.Skippable = !result.SentinelWake && !driver.wantBeginNextToil;
				return result;
			}

			var hasConditions = (toil.endConditions != null && toil.endConditions.Count > 0) ||
				(driver.globalFailConditions != null && driver.globalFailConditions.Count > 0);
			result.HasConditions = hasConditions;

			if (hasTick || hasPre || hasMote)
			{
				result.Mode = (byte)DriverMode.Active;
				result.K = ActiveCadence(driver);
				return result;
			}

			switch (toil.defaultCompleteMode)
			{
				case ToilCompleteMode.Never:
				case ToilCompleteMode.PatherArrival:
					if (hasConditions)
					{
						result.Mode = (byte)DriverMode.ConditionOnly;
						result.K = IdleCadence(driver);
						result.Skippable = !driver.wantBeginNextToil &&
							!SkipDue(result.K, driver.debugTicksSpentThisToil);
						return result;
					}
					result.Mode = (byte)DriverMode.Passive;
					result.K = 60;
					result.SentinelWake = driver.debugTicksSpentThisToil % 60 == 0;
					result.Skippable = !result.SentinelWake && !driver.wantBeginNextToil;
					return result;
				case ToilCompleteMode.Delay:
					result.Mode = (byte)DriverMode.Deadline;
					result.K = IdleCadence(driver);
					// The countdown only advances inside DriverTick, so the tick where it reaches the
					// deadline is mandatory. Conditions, when present, additionally need their due
					// ticks, which is why a conditional deadline is not fully skippable either.
					result.DeadlineTick = driver.ticksLeftThisToil <= 1;
					result.Skippable = !result.DeadlineTick && !driver.wantBeginNextToil &&
						(!hasConditions || !SkipDue(result.K, driver.debugTicksSpentThisToil));
					return result;
				default:
					// Instant and FinishedBusy have no event the scheduler can hook cheaply.
					result.Mode = (byte)DriverMode.Active;
					result.K = 1;
					return result;
			}
		}

		private static bool SkipDue(int k, int age)
		{
			return k <= 1 || age % k == 0;
		}

		// Base cadence follows the game's own update rate: animals and off-screen pawns tick at 15,
		// an on-screen pawn at zoom+1. K is derived from that so a close camera cannot make the
		// cadence coarser than the interval path it complements.
		private static int UpdateRate(JobDriver driver)
		{
			var pawn = driver.pawn;
			if (pawn == null)
				return 15;
			var rate = pawn.UpdateRateTicks;
			return rate < 1 ? 1 : rate;
		}

		private static int ActiveCadence(JobDriver driver)
		{
			var k = UpdateRate(driver) / 2;
			if (k < 2)
				k = 2;
			if (k > 8)
				k = 8;
			return k;
		}

		private static int IdleCadence(JobDriver driver)
		{
			var k = UpdateRate(driver);
			if (k < 4)
				k = 4;
			if (k > 30)
				k = 30;
			return k;
		}

		private static ModeLedger[] Modes()
		{
			var table = _threadModes;
			if (table == null)
			{
				table = new ModeLedger[(int)DriverMode.Count];
				_threadModes = table;
			}
			return table;
		}

		// End check time of the driver tick currently running. The end check frame closes before the
		// driver frame, so its inclusive cannot be read at Postfix time; the driver prefix clears
		// this accumulator and the end check postfix adds to it. TryActuallyStartNextToil's own end
		// check is inside the same driver frame in the common path, so it is charged to the current
		// mode rather than to the job it starts.
		[ThreadStatic] private static long _tickEndCheckTicks;

		internal static void ResetTickEndCheck()
		{
			_tickEndCheckTicks = 0;
		}

		internal static void AddTickEndCheck(long inclusive)
		{
			_tickEndCheckTicks += inclusive;
		}

		internal static long TickEndCheck()
		{
			return _tickEndCheckTicks;
		}

		internal static void RecordMode(byte mode, TickClass tick, long inclusive, long endCheck)
		{
			var table = Modes();
			if (mode >= table.Length)
				return;
			ref var row = ref table[mode];
			row.Ticks++;
			row.Self += inclusive;
			row.EndCheck += endCheck;
			row.KSum += tick.K;
			if (tick.SentinelWake)
				row.SentinelWakes++;
			if (tick.DeadlineTick)
				row.DeadlineTicks++;
			if (!tick.Skippable)
				return;
			row.Skippable++;
			row.SkippableSelf += inclusive;
		}

		// A non-Ongoing result is recorded with the toil age it happened at. Nothing is sampled: the
		// event count equals the number of condition-driven job endings in the window, which is a
		// few hundred at most, so the exact distribution is affordable and the only honest way to
		// project a delay. The K projection lives in the dump.
		internal static void RecordConditionResult(JobCondition result, JobDriver driver)
		{
			if (result == JobCondition.Ongoing)
				return;
			var def = _conditionDef;
			if (def < 0)
				return;
			var conditions = _threadConditions;
			if (conditions != null)
			{
				var index = def * ConditionStride + _conditionSlot;
				if (index >= 0 && index < conditions.Length)
					conditions[index].NonOngoing++;
			}
			var ages = _conditionEndAge;
			if (ages == null)
			{
				ages = new long[ConditionAgeCap];
				_conditionEndAge = ages;
			}
			var age = driver != null ? driver.debugTicksSpentThisToil : 0;
			if (age < 0)
				age = 0;
			if (age >= ages.Length)
				age = ages.Length - 1;
			ages[age]++;
		}

		private static ErrorRecoverLedger[] Errors()
		{
			var needed = DefDatabase<JobDef>.AllDefsListForReading.Count + 1;
			var table = _threadErrors;
			if (table == null || table.Length < needed)
			{
				table = new ErrorRecoverLedger[needed];
				_threadErrors = table;
			}
			return table;
		}

		internal static void RecordErrorRecover(JobDriver driver, Pawn pawn)
		{
			var def = driver != null ? driver.job?.def : null;
			if (def == null)
				def = pawn != null && pawn.jobs != null ? pawn.jobs.curJob?.def : null;
			if (def == null || def.index < 0)
				return;
			var table = Errors();
			if (def.index >= table.Length)
				return;
			table[def.index].Total++;
			if (_conditionDepth > 0)
				table[def.index].DuringCondition++;
		}

		private static IntervalDeltaLedger[] DeltaTable()
		{
			var needed = DefDatabase<JobDef>.AllDefsListForReading.Count + 1;
			var table = _threadIntervalDeltas;
			if (table == null || table.Length < needed)
			{
				table = new IntervalDeltaLedger[needed];
				_threadIntervalDeltas = table;
			}
			return table;
		}

		internal static void RecordIntervalDelta(int jobDefIndex, int delta, bool hasAction)
		{
			var buckets = _intervalDeltaBuckets;
			if (buckets == null)
			{
				buckets = new long[_intervalDeltaLabels.Length];
				_intervalDeltaBuckets = buckets;
			}
			buckets[DeltaBucket(delta)]++;

			if (jobDefIndex < 0)
				return;
			var table = DeltaTable();
			if (jobDefIndex >= table.Length)
				return;
			ref var row = ref table[jobDefIndex];
			row.Calls++;
			row.DeltaSum += delta;
			if (hasAction)
				row.WithAction++;
		}

		private static int DeltaBucket(int delta)
		{
			if (delta <= 1)
				return delta <= 0 ? 0 : 1;
			if (delta == 2)
				return 2;
			if (delta == 3)
				return 3;
			if (delta == 4)
				return 4;
			if (delta <= 7)
				return 5;
			if (delta <= 14)
				return 6;
			if (delta <= 29)
				return 7;
			return 8;
		}

		internal static void RecordDriverType(JobDriver driver, ushort skip, long self, bool skippable,
			long inclusive)
		{
			var type = driver.GetType();
			var table = _threadDriverTypes;
			if (table == null)
			{
				table = new DriverTypeLedger[32];
				_threadDriverTypes = table;
			}
			var index = _driverTypeLast;
			if (index < 0 || index >= _driverTypeCount || !ReferenceEquals(table[index].Type, type))
			{
				index = -1;
				for (var i = 0; i < _driverTypeCount; i++)
				{
					if (!ReferenceEquals(table[i].Type, type))
						continue;
					index = i;
					break;
				}
				if (index < 0)
				{
					// Vanilla alone ships more than thirty JobDriver subclasses, and a modded save
					// adds its own, so the table has to grow rather than silently drop the tail --
					// the dropped types would be exactly the modded ones this probe is hunting.
					if (_driverTypeCount == table.Length)
					{
						var grown = new DriverTypeLedger[table.Length * 2];
						Array.Copy(table, grown, table.Length);
						table = grown;
						_threadDriverTypes = grown;
					}
					index = _driverTypeCount++;
					table[index].Type = type;
				}
				_driverTypeLast = index;
			}

			ref var row = ref table[index];
			row.Calls++;
			row.Self += self;
			if (skippable)
			{
				row.Skippable++;
				row.SkippableSelf += inclusive;
			}
			if ((skip & SkipNoToil) != 0)
				row.NoToil++;
			if ((skip & SkipMote) != 0)
				row.HasMote++;
			if ((skip & SkipPreTick) != 0)
				row.HasPreTick++;
			if ((skip & SkipNever) != 0)
			{
				row.PassiveNever++;
				row.PassiveSelf += self;
			}
			else if ((skip & SkipArrival) != 0)
			{
				row.PassiveArrival++;
				row.PassiveSelf += self;
			}
			else if ((skip & SkipTimer) != 0)
			{
				row.Timer++;
				row.TimerSelf += self;
			}

			if ((skip & SkipGoto) == 0)
				return;
			_gotoTicks++;
			if ((skip & SkipGotoExitMap) != 0)
				_gotoExitMapTicks++;
			if ((skip & SkipGotoFacing) != 0)
				_gotoFacingTicks++;
		}

		internal static void RecordJobTrackerTick(bool hasDriver)
		{
			_jobTrackerTicks++;
			if (hasDriver)
				_jobTrackerWithDriver++;
		}

		internal static void RecordJob(int jobDefIndex, long inclusive, long self, byte toilIndex)
		{
			if (jobDefIndex < 0)
				return;
			var jobs = Table(ref _threadJobs);
			if (jobDefIndex >= jobs.Length)
				return;
			jobs[jobDefIndex].Calls++;
			jobs[jobDefIndex].Inclusive += inclusive;
			if (inclusive > jobs[jobDefIndex].Max)
				jobs[jobDefIndex].Max = inclusive;
			if (self > jobs[jobDefIndex].SelfMax)
			{
				jobs[jobDefIndex].SelfMax = self;
				jobs[jobDefIndex].WorstToil = toilIndex;
				jobs[jobDefIndex].WorstToilSelf = self;
			}
		}

		// Same job def, different question: the fail conditions of that def's current toil. Split from
		// the driver ledger because a def can be cheap to tick and still pay a reachability check
		// every tick, which is the case this probe exists to expose.
		internal static void RecordJobEndCheck(int jobDefIndex, long inclusive)
		{
			if (jobDefIndex < 0)
				return;
			var checks = Table(ref _threadEndChecks);
			if (jobDefIndex >= checks.Length)
				return;
			checks[jobDefIndex].Calls++;
			checks[jobDefIndex].Inclusive += inclusive;
			if (inclusive > checks[jobDefIndex].Max)
				checks[jobDefIndex].Max = inclusive;
		}

		// Job teardown, the mirror of StartJob. EndCurrentJob runs once per finished job; before
		// this existed its cost was invisible and had to be inferred from the def's StartJob row.
		internal static void RecordJobEnd(int jobDefIndex, long inclusive, long self)
		{
			if (jobDefIndex < 0)
				return;
			var ends = Table(ref _threadEndJobs);
			if (jobDefIndex >= ends.Length)
				return;
			ends[jobDefIndex].Calls++;
			ends[jobDefIndex].Inclusive += inclusive;
			ends[jobDefIndex].Self += self;
			if (inclusive > ends[jobDefIndex].Max)
				ends[jobDefIndex].Max = inclusive;
		}

		// Per-def total of the pre-tick actions the transpiler brackets in DriverTick. These are mod
		// delegates, so a single lump cannot say whether to look at one job or at the whole colony.
		internal static void RecordPreTick(int jobDefIndex, long ticks)
		{
			if (jobDefIndex < 0)
				return;
			var table = Table(ref _threadPreTicks);
			if (jobDefIndex >= table.Length)
				return;
			table[jobDefIndex].Calls++;
			table[jobDefIndex].Inclusive += ticks;
			if (ticks > table[jobDefIndex].Max)
				table[jobDefIndex].Max = ticks;
		}

		// Per-def tickAction wall time. Same shape as RecordPreTick so both tables print through
		// AppendJobTable and can be compared row for row.
		internal static void RecordTickAction(int jobDefIndex, long ticks)
		{
			if (jobDefIndex < 0)
				return;
			var table = Table(ref _threadTickActions);
			if (jobDefIndex >= table.Length)
				return;
			table[jobDefIndex].Calls++;
			table[jobDefIndex].Inclusive += ticks;
			if (ticks > table[jobDefIndex].Max)
				table[jobDefIndex].Max = ticks;
		}

		internal static void RecordMote(int jobDefIndex, long ticks)
		{
			if (jobDefIndex < 0)
				return;
			var table = Table(ref _threadMotes);
			if (jobDefIndex >= table.Length)
				return;
			table[jobDefIndex].Calls++;
			table[jobDefIndex].Inclusive += ticks;
			if (ticks > table[jobDefIndex].Max)
				table[jobDefIndex].Max = ticks;
		}

		// Resolves a delegate to its row in _delegateNames. The hot path is one reference compare:
		// a pawn's current toil usually invokes the same delegate instance across consecutive
		// ticks, so the method lookup and lock are only paid when the toil changes.
		internal static int DelegateIndexOf(Action action)
		{
			if (action == null)
				return -1;
			if (ReferenceEquals(action, _lastDelegateAction))
				return _lastDelegateId;
			MethodInfo method;
			try
			{
				method = action.Method;
			}
			catch (Exception)
			{
				return -1;
			}
			if (method == null)
				return -1;
			var map = _delegateIndex;
			int id;
			if (map != null && map.TryGetValue(method, out id))
			{
				_lastDelegateAction = action;
				_lastDelegateId = id;
				return id;
			}
			lock (_delegateLock)
			{
				map = _delegateIndex;
				if (map == null)
					_delegateIndex = map = new Dictionary<MethodInfo, int>(64);
				if (!map.TryGetValue(method, out id))
				{
					id = _delegateNames.Count;
					_delegateNames.Add(FormatDelegateName(method));
					map[method] = id;
				}
			}
			_lastDelegateAction = action;
			_lastDelegateId = id;
			return id;
		}

		// A lambda lives in a compiler display class; walk out to the real owner type, but keep
		// the full synthesized method name (<MakeNewToils>b__5_1) so two lambdas in the same
		// factory do not collapse into one row. That name is what maps a row back to the vanilla
		// Toil factory or mod method that installed the delegate.
		private static string FormatDelegateName(MethodInfo method)
		{
			var type = method.DeclaringType;
			while (type != null && type.Name.IndexOf("<>c", StringComparison.Ordinal) >= 0)
				type = type.DeclaringType;
			return (type != null ? type.Name : "?") + "." + method.Name;
		}

		private static DelegateBodyLedger[] EnsureDelegateRows()
		{
			var rows = _threadDelegateBodies;
			var needed = _delegateNames.Count;
			if (rows == null || rows.Length < needed)
			{
				var size = Math.Max(needed, 64);
				var grown = new DelegateBodyLedger[size];
				if (rows != null)
					Array.Copy(rows, grown, rows.Length);
				_threadDelegateBodies = rows = grown;
			}
			return rows;
		}

		private static void RecordDelegateBody(int delegateId, int jobDefIndex, long ticks, bool pre)
		{
			if (delegateId < 0)
				return;
			var rows = EnsureDelegateRows();
			if (delegateId >= rows.Length)
				return;
			ref var row = ref rows[delegateId];
			if (pre)
			{
				row.PreCalls++;
				row.PreTicks += ticks;
			}
			else
			{
				row.TickCalls++;
				row.TickTicks += ticks;
			}
			if (ticks > row.Max)
				row.Max = ticks;
			if (jobDefIndex >= 0)
				row.JobDefIndex = jobDefIndex;
		}

		private static void RecordToilDelegate(int delegateId, int jobDefIndex, long ticks, long self,
			bool preInit)
		{
			if (delegateId < 0)
				return;
			var rows = EnsureDelegateRows();
			if (delegateId >= rows.Length)
				return;
			ref var row = ref rows[delegateId];
			if (preInit)
			{
				row.PreInitCalls++;
				row.PreInitTicks += ticks;
				row.PreInitSelfTicks += self;
			}
			else
			{
				row.InitCalls++;
				row.InitTicks += ticks;
				row.InitSelfTicks += self;
			}
			if (ticks > row.Max)
				row.Max = ticks;
			if (jobDefIndex >= 0)
				row.JobDefIndex = jobDefIndex;
		}

		private static void RecordToilPhaseJob(ref JobLedger[] table, int jobDefIndex, long inclusive)
		{
			if (jobDefIndex < 0)
				return;
			var rows = Table(ref table);
			if (jobDefIndex >= rows.Length)
				return;
			rows[jobDefIndex].Calls++;
			rows[jobDefIndex].Inclusive += inclusive;
			if (inclusive > rows[jobDefIndex].Max)
				rows[jobDefIndex].Max = inclusive;
		}

		internal static void SetDriverJob(int jobDefIndex)
		{
			_driverJobDef = jobDefIndex;
		}

		// Which job def owns an expensive toil transition. The count is small (about one per 100
		// pawn-ticks) but a single advance can cost milliseconds when it starts a job whose
		// initAction scans the map, so the per-def max is the interesting number here.
		internal static void RecordJobToilAdvance(int jobDefIndex, long inclusive)
		{
			if (jobDefIndex < 0)
				return;
			var advances = Table(ref _threadToilAdvances);
			if (jobDefIndex >= advances.Length)
				return;
			advances[jobDefIndex].Calls++;
			advances[jobDefIndex].Inclusive += inclusive;
			if (inclusive > advances[jobDefIndex].Max)
				advances[jobDefIndex].Max = inclusive;
		}

		// Interval action time per def. DriverTickInterval is a sibling root of DriverTick, so this
		// table cannot overlap the end check one: vanilla never checks conditions there.
		//
		// The frame alone cannot say why one def pays 156 us and another 2 us. Opening the child
		// accumulator before the frame and closing it after turns the row into a split: Self is what
		// the interval action itself costs, Think is the CheckForJobOverride that a reading toil runs
		// on a 600-tick hash window, and Path is the StartPath a chase toil re-issues every interval.
		internal static void BeginInterval()
		{
			if (_intervalDepth++ != 0)
				return;
			var child = _intervalChild;
			if (child == null)
			{
				child = new long[(int)AiProbeBucket.Count];
				_intervalChild = child;
				_intervalChildCalls = new int[(int)AiProbeBucket.Count];
			}
			else
			{
				Array.Clear(child, 0, child.Length);
				Array.Clear(_intervalChildCalls, 0, _intervalChildCalls.Length);
			}
		}

		internal static void EndInterval(int jobDefIndex, long inclusive)
		{
			if (_intervalDepth <= 0)
				return;
			// A nested interval frame (another pawn's driver reached through a synchronous job start)
			// keeps its own row but not the split: the child accumulator belongs to the outer frame,
			// so reading it here would charge the outer frame's children to the inner def as well.
			var outermost = --_intervalDepth == 0;

			var self = LastSelf();
			var child = _intervalChild;
			var calls = _intervalChildCalls;
			long think = 0, path = 0;
			int thinkCalls = 0, pathCalls = 0;
			if (outermost && child != null)
			{
				think = child[(int)AiProbeBucket.ThinkOverride];
				thinkCalls = calls[(int)AiProbeBucket.ThinkOverride];
				path = child[(int)AiProbeBucket.PatherStartPath];
				pathCalls = calls[(int)AiProbeBucket.PatherStartPath];
			}
			RecordInterval(jobDefIndex, inclusive, self, think, thinkCalls, path, pathCalls);
		}

		private static void RecordInterval(int jobDefIndex, long inclusive, long self, long think,
			int thinkCalls, long path, int pathCalls)
		{
			if (jobDefIndex < 0)
				return;
			var table = Table(ref _threadIntervals);
			if (jobDefIndex >= table.Length)
				return;
			ref var row = ref table[jobDefIndex];
			row.Calls++;
			row.Inclusive += inclusive;
			row.Self += self;
			row.Think += think;
			row.ThinkCalls += thinkCalls;
			row.Path += path;
			row.PathCalls += pathCalls;
			if (inclusive > row.Max)
				row.Max = inclusive;
		}

		// ---- End condition detail -----------------------------------------------------------
		// Answers a question the per-def total cannot: of the 3.0 us HaulToCell spends in end
		// checks every tick, which of its four conditions owns the time, and how much of the frame
		// is framework rather than any condition at all.

		private static ConditionLedger[] Conditions()
		{
			var table = _threadConditions;
			if (table == null)
			{
				var needed = (DefDatabase<JobDef>.AllDefsListForReading.Count + 1) * ConditionStride;
				table = new ConditionLedger[needed];
				_threadConditions = table;
			}
			return table;
		}

		// Called from Probe_ToilEndCheck.Prefix. The table is resolved here, once, so the two calls
		// made per condition never re-run a null or capacity check between two timestamps.
		internal static void ConditionDetailEnter(int jobDefIndex)
		{
			_conditionDef = jobDefIndex;
			_conditionTable = jobDefIndex >= 0 ? Conditions() : null;
			_conditionDepth++;
		}

		// Called from the postfix unconditionally: an Invoke that threw leaves a stale start value
		// behind, and the next window would otherwise charge two conditions to one sample.
		internal static void ConditionDetailLeave()
		{
			_conditionDef = -1;
			_conditionTable = null;
			_conditionStart = 0;
			if (_conditionDepth > 0)
				_conditionDepth--;
		}

		// The delegate behind a condition slot, resolved once per (def, slot). A lambda lives in a
		// compiler display class, so walk out to the real type and use the enclosing method name;
		// that is what a mod author recognises. Only sampled calls do the lookup, and the row is
		// written once, so the steady-state cost is one dictionary hit per sixteen conditions.
		internal static void ConditionName(Func<JobCondition> condition)
		{
			if (condition == null || _conditionStart == 0 || _conditionDef < 0)
				return;
			var key = _conditionDef * ConditionStride + _conditionSlot;
			var names = _conditionNames;
			if (names == null)
			{
				names = new Dictionary<int, string>(64);
				_conditionNames = names;
			}
			if (names.ContainsKey(key))
				return;
			var method = condition.Method;
			var type = method.DeclaringType;
			while (type != null && type.Name.IndexOf("<>c", StringComparison.Ordinal) >= 0)
				type = type.DeclaringType;
			var name = method.Name;
			if (name.Length > 2 && name[0] == '<')
			{
				var close = name.IndexOf('>');
				if (close > 1)
					name = name.Substring(1, close - 1);
			}
			names[key] = (type != null ? type.Name : "?") + "." + name;
		}

		// The loop index is on the stack as the argument of List<Func<JobCondition>>.get_Item, so the
		// transpiler duplicates it and calls one of these two before the getter runs. The slot must be
		// recorded on every call, sampled or not: RecordConditionResult keys off it, and the result
		// rows are exact rather than sampled.
		internal static void ConditionStartGlobal(int slot)
		{
			var index = slot >= 0 && slot < ConditionToilBase ? slot : ConditionToilBase - 1;
			_conditionSlot = index;
			if ((_conditionSample++ & ConditionSampleMask) != 0)
			{
				_conditionStart = 0;
				return;
			}
			_conditionStart = Stopwatch.GetTimestamp();
		}

		internal static void ConditionStartToil(int slot)
		{
			var index = slot >= 0 && slot < ConditionToilBase ? slot : ConditionToilBase - 1;
			_conditionSlot = ConditionToilBase + index;
			if ((_conditionSample++ & ConditionSampleMask) != 0)
			{
				_conditionStart = 0;
				return;
			}
			_conditionStart = Stopwatch.GetTimestamp();
		}

		internal static void ConditionEnd()
		{
			var start = _conditionStart;
			if (start == 0)
				return;
			_conditionStart = 0;
			var table = _conditionTable;
			var def = _conditionDef;
			if (table == null || def < 0)
				return;
			var index = def * ConditionStride + _conditionSlot;
			if (index >= table.Length)
				return;
			var ticks = Stopwatch.GetTimestamp() - start;
			table[index].Samples++;
			table[index].Ticks += ticks;
			if (ticks > table[index].Max)
				table[index].Max = ticks;
		}

		internal static void RecordDriverExclusive(long self)
		{
			_driverExclusive += self;
		}

		// Job construction: preToil reservations plus MakeNewToils. A def with a high max here is
		// allocating a lot of toils or scanning the map inside an initAction.
		internal static void RecordStart(int jobDefIndex, long inclusive)
		{
			if (jobDefIndex < 0)
				return;
			var table = Table(ref _threadStarts);
			if (jobDefIndex >= table.Length)
				return;
			table[jobDefIndex].Calls++;
			table[jobDefIndex].Inclusive += inclusive;
			if (inclusive > table[jobDefIndex].Max)
				table[jobDefIndex].Max = inclusive;
		}

		internal static void RecordPawn(Pawn pawn, int jobDefIndex, long inclusive)
		{
			if (pawn == null)
				return;
			var pawns = Pawns();
			PawnCost cost;
			if (!pawns.TryGetValue(pawn, out cost))
			{
				cost = new PawnCost();
				pawns[pawn] = cost;
			}
			cost.Ticks += inclusive;
			cost.Calls++;
			if (jobDefIndex >= 0)
				cost.JobDefIndex = jobDefIndex;
		}

		// What the toil is going to do this tick, decided before the original runs so the shape
		// matches the frame being measured.
		// CurToilIndex, clamped to a byte. -1 (no toil yet) becomes 0 so the column never prints 255
		// for "not started"; 0xFF stays reserved for "the row never recorded a toil".
		internal static byte ToilIndexOf(JobDriver driver)
		{
			var index = driver.CurToilIndex;
			if (index <= 0)
				return 0;
			return index > 254 ? (byte)254 : (byte)index;
		}

		internal static byte ClassifyToil(JobDriver driver)
		{
			var toil = driver.CurToil;
			if (toil == null)
				return (byte)DriverShape.NoToil;
			// job.mote.Maintain runs every tick at the end of DriverTick. ClassifySkip already
			// treats a mote as a blocker, so leaving it out here made a mote-only toil print as
			// BareWait ("the tick buys nothing") while it was in fact calling Maintain.
			if (toil.tickAction != null || toil.preTickActions != null ||
				(driver.job != null && driver.job.mote != null))
				return (byte)DriverShape.Action;
			var hasConditions = (toil.endConditions != null && toil.endConditions.Count > 0) ||
				(driver.globalFailConditions != null && driver.globalFailConditions.Count > 0);
			return hasConditions ? (byte)DriverShape.WaitWithConditions : (byte)DriverShape.BareWait;
		}

		internal static int DefIndex(Job job)
		{
			var def = job?.def;
			return def != null ? def.index : -1;
		}

		internal static void Tick(long frameTicks)
		{
			if (!Enabled)
				return;
			_frameTicks += frameTicks;
			if (frameTicks > _frameMax)
			{
				_frameMax = frameTicks;
				_frameMaxAt = _windowTicks + 1;
			}
			if (++_windowTicks < WindowTicks)
				return;
			_windowTicks = 0;
			Dump();
			Reset();
		}

	}
}
#endif
