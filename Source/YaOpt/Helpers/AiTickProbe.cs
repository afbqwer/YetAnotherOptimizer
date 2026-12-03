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

	internal static class AiTickProbe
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
		}

		private sealed class Ledger
		{
			public long Calls;
			public long Self;
			public long Inclusive;
			public long Max;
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
		}

		private struct ShapeLedger
		{
			public long Calls;
			public long Self;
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
		[ThreadStatic] private static JobLedger[] _threadIntervals;
		[ThreadStatic] private static JobLedger[] _threadStarts;
		// Job teardown, the mirror of _threadStarts. EndCurrentJob runs once per finished job and
		// was completely unmeasured, so its per-def cost had to be guessed from StartJob.
		[ThreadStatic] private static JobLedger[] _threadEndJobs;
		[ThreadStatic] private static JobLedger[] _threadPreTicks;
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
			frame.Start = Stopwatch.GetTimestamp();
			frame.SavedChild = _childTicks;
			frame.SavedGiver = _giver;
			frame.SavedRoot = _openRoot;
			frame.GiverIndex = -1;
			frame.JobDefIndex = -1;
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

		internal static void BeginPreTick()
		{
			if (_preTickDepth++ == 0)
				_preTickStart = Stopwatch.GetTimestamp();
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
			_preTickStart = 0;
		}

		internal static void BeginTickAction()
		{
			if (_tickActionDepth++ == 0)
				_tickActionStart = Stopwatch.GetTimestamp();
		}

		internal static void EndTickAction()
		{
			if (_tickActionDepth <= 0)
				return;
			if (--_tickActionDepth != 0 || _tickActionStart == 0)
				return;
			AddBody(AiProbeBucket.ToilTickAction, Stopwatch.GetTimestamp() - _tickActionStart);
			_tickActionStart = 0;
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
			_giver = -1;
			_openRoot = -1;
			_openNode = -1;
			// DriverTick wraps its whole body in try/catch (IL_0000 .try, handler at IL_01a5), so a
			// throwing tickAction skips the inserted End call and leaves the depth counter stuck at
			// one. Resetting at the tick boundary makes that self-healing: at worst the rest of the
			// tick goes unmeasured, instead of every later tick for the session.
			_preTickDepth = 0;
			_tickActionDepth = 0;
			_conditionDepth = 0;
			_reservationDepth = 0;
			_reservationStart = 0;
			_preTickStart = 0;
			_tickActionStart = 0;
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

		internal static void RecordGiver(int index, long self, bool entry, bool offer)
		{
			if (index < 0)
				return;
			var givers = Givers();
			if (index >= givers.Length)
				return;
			givers[index].Self += self;
			if (entry)
				givers[index].Calls++;
			if (offer)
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
		internal static void RecordInterval(int jobDefIndex, long inclusive)
		{
			if (jobDefIndex < 0)
				return;
			var table = Table(ref _threadIntervals);
			if (jobDefIndex >= table.Length)
				return;
			table[jobDefIndex].Calls++;
			table[jobDefIndex].Inclusive += inclusive;
			if (inclusive > table[jobDefIndex].Max)
				table[jobDefIndex].Max = inclusive;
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
			if (toil.tickAction != null || toil.preTickActions != null)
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

		public static void Reset()
		{
			_frameTicks = 0;
			_frameMax = 0;
			_frameMaxAt = 0;
			_slowTicks = 0;
			_slowTicksTotal = 0;
			_worstTickTicks = 0;
			_worstTickFrameTicks = 0;
			_worstTickAt = 0;
			_worstTickBucket = -1;
			_worstTickJob = -1;
			_worstTickGc = 0;
			_tickWorstTicks = 0;
			var worstNodes = _worstNodeSelf;
			if (worstNodes != null)
				Array.Clear(worstNodes, 0, worstNodes.Length);
			var nodeRows = _threadNodes;
			if (nodeRows != null)
				Array.Clear(nodeRows, 0, nodeRows.Length);
			var priorityRows = _threadPriorities;
			if (priorityRows != null)
				Array.Clear(priorityRows, 0, priorityRows.Length);
			_tickWorstBucket = -1;
			_tickWorstJob = -1;
			_heapStart = GC.GetTotalMemory(false);
			_gc0Start = GcCount(0);
			_gc1Start = GcCount(1);
			_gc2Start = GcCount(2);
			_unbalanced = 0;
			_unbalancedRuns = 0;
			_childTicks = 0;
			_depth = 0;
			var buckets = _threadBuckets;
			if (buckets == null)
				return;
			// Ledger is a class, so Array.Clear would null the elements and the next Buckets()
			// would hand out a null slot. Every field must be listed here by hand; Nested was
			// added later and missed, which made AI UNIQUE report -563 ms on the second window.
			for (var i = 0; i < buckets.Length; i++)
			{
				buckets[i].Calls = 0;
				buckets[i].Self = 0;
				buckets[i].Inclusive = 0;
				buckets[i].Max = 0;
				buckets[i].Nested = 0;
			}
			var givers = _threadGivers;
			if (givers != null)
				Array.Clear(givers, 0, givers.Length);
			var jobs = _threadJobs;
			if (jobs != null)
				Array.Clear(jobs, 0, jobs.Length);
			var checks = _threadEndChecks;
			if (checks != null)
				Array.Clear(checks, 0, checks.Length);
			var advances = _threadToilAdvances;
			if (advances != null)
				Array.Clear(advances, 0, advances.Length);
			var intervals = _threadIntervals;
			if (intervals != null)
				Array.Clear(intervals, 0, intervals.Length);
			var starts = _threadStarts;
			if (starts != null)
				Array.Clear(starts, 0, starts.Length);
			var ends = _threadEndJobs;
			if (ends != null)
				Array.Clear(ends, 0, ends.Length);
			// The shape table used to be missed here, so its five rows accumulated across every
			// window of the session: the second dump showed 18 windows of calls and 736% of driver.
			// A shape row is a value type, so it needs the same loop as the buckets.
			var shapes = _threadShapes;
			if (shapes != null)
			{
				for (var i = 0; i < shapes.Length; i++)
				{
					shapes[i].Calls = 0;
					shapes[i].Self = 0;
				}
			}
			var preTicks = _threadPreTicks;
			if (preTicks != null)
				Array.Clear(preTicks, 0, preTicks.Length);

			// Driver type rows keep their Type so the next window does not have to re-resolve the
			// names, but every counter has to restart: a row is a value type, so Array.Clear would
			// wipe the key as well and the table would re-grow from zero every window.
			var driverTypes = _threadDriverTypes;
			if (driverTypes != null)
			{
				for (var i = 0; i < _driverTypeCount; i++)
				{
					ref var row = ref driverTypes[i];
					row.Calls = 0;
					row.Self = 0;
					row.PassiveNever = 0;
					row.PassiveArrival = 0;
					row.PassiveSelf = 0;
					row.Timer = 0;
					row.TimerSelf = 0;
					row.HasMote = 0;
					row.HasPreTick = 0;
					row.NoToil = 0;
					row.Skippable = 0;
					row.SkippableSelf = 0;
				}
			}
			_driverTypeLast = -1;
			_gotoTicks = 0;
			_gotoExitMapTicks = 0;
			_gotoFacingTicks = 0;
			_jobTrackerTicks = 0;
			_jobTrackerWithDriver = 0;

			var conditions = _threadConditions;
			if (conditions != null)
				Array.Clear(conditions, 0, conditions.Length);
			var ages = _conditionEndAge;
			if (ages != null)
				Array.Clear(ages, 0, ages.Length);
			var modes = _threadModes;
			if (modes != null)
				Array.Clear(modes, 0, modes.Length);
			var deltas = _threadIntervalDeltas;
			if (deltas != null)
				Array.Clear(deltas, 0, deltas.Length);
			var errorRows = _threadErrors;
			if (errorRows != null)
				Array.Clear(errorRows, 0, errorRows.Length);
			var deltaBuckets = _intervalDeltaBuckets;
			if (deltaBuckets != null)
				Array.Clear(deltaBuckets, 0, deltaBuckets.Length);
			_conditionDepth = 0;
			var searches = _threadSearches;
			if (searches != null)
				Array.Clear(searches, 0, searches.Length);
			// probe v2: three single-instance ledgers. Dropping the reference is cheaper than
			// listing every field, and one allocation per window is invisible next to the
			// per-window dictionary churn the probe already does.
			_enemyScans = null;
			_waitAutoAttacks = null;
			_shortWaits = null;
			_searchDepth = 0;
			_searchGiver = -1;
			_mindStateDepth = 0;
			_enemyScanStart = 0;
			_enemyScanDepth = 0;
			// Names stay allocated; only the counters restart, so the next window reuses the keys.
			var callers = _callers;
			if (callers != null)
			{
				for (var i = 0; i < _callerCount; i++)
				{
					callers[i].Samples = 0;
					callers[i].Ticks = 0;
				}
			}
			_driverExclusive = 0;
			_conditionSample = 0;
			_conditionStart = 0;
			_conditionSlot = 0;
			_conditionDef = -1;
			_conditionTable = null;
			if (_threadPawns != null)
				_threadPawns.Clear();
			_giver = -1;
			_openNode = -1;
		}

		public static void Dump()
		{
			try
			{
				var buckets = _threadBuckets;
				if (buckets == null)
					return;
				var think = buckets[(int)AiProbeBucket.ThinkDecision];
				var driver = buckets[(int)AiProbeBucket.DriverTick];
				if (think.Calls == 0 && driver.Calls == 0)
					return;

				var sb = new StringBuilder();
				var mapCount = Find.Maps?.Count ?? 0;
				var pawnCount = 0;
				if (Find.Maps != null)
				{
					for (var i = 0; i < Find.Maps.Count; i++)
						pawnCount += Find.Maps[i].mapPawns?.AllPawnsCount ?? 0;
				}

				var frameMs = _frameTicks / _perMs;
				sb.AppendLine("[YaOpt-Probe] ===== window " + WindowTicks + " ticks | " + mapCount +
					" maps | " + pawnCount + " pawns =====");
				sb.AppendLine("[YaOpt-Probe] FRAME: " + Ms(_frameTicks) + " ms = " +
					(frameMs / WindowTicks).ToString("F3") + " ms/tick" +
					" | max " + Ms(_frameMax) + " ms at tick " + _frameMaxAt);
				AppendHitches(sb);
				AppendHeap(sb, frameMs);

				AppendBudget(sb, buckets, frameMs);
				AppendLedger(sb, buckets);
				AppendSearches(sb);
				AppendNodeTable(sb, _threadNodes, "THINK NODES (TryIssueJobPackage)", PatchedIssueNodes);
				AppendNodeTable(sb, _threadPriorities, "THINK PRIORITY (GetPriority)", PatchedPriorityNodes);
				AppendWorstTickNodes(sb);

				var candidates = buckets[(int)AiProbeBucket.ThingCheck].Calls +
					buckets[(int)AiProbeBucket.CellCheck].Calls;
				// Attempts, not jobs: a giver calls JobOnThing once per candidate until one succeeds,
				// so this counts probes of the job space, not new jobs. Divide by think calls to get
				// the candidates/think figure below.
				var attempts = buckets[(int)AiProbeBucket.ThingJob].Calls +
					buckets[(int)AiProbeBucket.CellJob].Calls +
					buckets[(int)AiProbeBucket.NonScan].Calls;

				AppendDriverSection(sb, buckets, driver);
				AppendShapes(sb, driver);
				AppendSkipCandidates(sb, driver, frameMs);
				AppendShadow(sb, driver, frameMs);
				AppendComponents(sb, buckets);
				AppendProbeV2(sb, buckets);
				AppendGivers(sb);
				AppendWorkScans(sb);
				AppendJobs(sb, driver);
				AppendJobTable(sb, "TOP END CHECKS", "share of all end check time", _threadEndChecks, 10);
				AppendConditionDetail(sb, buckets[(int)AiProbeBucket.DriverEndCheck]);
				AppendConditionCadence(sb);
				AppendJobTable(sb, "TOP TOIL ADVANCES", "share of all advance time", _threadToilAdvances, 8);
				AppendJobTable(sb, "TOP INTERVAL ACTIONS", "share of all interval action time",
					_threadIntervals, 8);
				AppendIntervalDeltas(sb);
				AppendJobTable(sb, "TOP JOB CONSTRUCTION", "share of all StartJob time",
					_threadStarts, 8);
				AppendJobConstruction(sb, buckets, frameMs);

				AppendJobTable(sb, "TOP PRETICK (mod preTickAction, wall clock)",
					"share of all preTick wall time", _threadPreTicks, 6);
				AppendJobEnds(sb);
				AppendErrorRecovers(sb);
				AppendPawns(sb, frameMs);

				sb.AppendLine("[YaOpt-Probe] SCALE: think " +
					(think.Inclusive / _perMs / WindowTicks).ToString("F3") + " ms/tick, " +
					(think.Calls > 0 ? (candidates / (double)think.Calls).ToString("F1") : "0") +
					" candidates/think, " + attempts + " job attempts");
				sb.AppendLine("[YaOpt-Probe]        driver " +
					(driver.Inclusive / _perMs / WindowTicks).ToString("F3") + " ms/tick, " +
					Us(driver.Inclusive, driver.Calls) + " us/pawn-tick, " +
					(driver.Calls > 0
						? (buckets[(int)AiProbeBucket.DriverToilAdvance].Calls * 100.0 / driver.Calls).ToString("F1")
						: "0") + " toil advances per 100 pawn-ticks");

				if (_unbalancedRuns != 0)
					sb.AppendLine("[YaOpt-Probe] WARNING: " + _unbalancedRuns +
						" tick(s) ended with an open probe frame, " + Ms(_unbalanced) + " ms unaccounted");

				YaOptMod.Log(sb.ToString());
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("[YaOpt-Probe] dump failed: " + ex);
			}
		}

		// The total says how much the window cost, not how it was paid. A hundred milliseconds
		// concentrated in one tick is a freeze the player sees; the same hundred spread over the
		// window is throughput. Every spike in this project so far has been the first kind, so the
		// slow ticks get named with the frame that owned them.
		private static void AppendHitches(StringBuilder sb)
		{
			if (_slowTicks == 0)
				return;
			sb.AppendLine("[YaOpt-Probe] SLOW TICKS: " + _slowTicks + " over " + SlowTickMs + " ms, " +
				Ms(_slowTicksTotal) + " ms total (" +
				(_slowTicksTotal * 100.0 / _frameTicks).ToString("F1") + "% of the window), worst " +
				Ms(_worstTickTicks) + " ms at tick " + _worstTickAt);
			var bucket = _worstTickBucket >= 0
				? ((AiProbeBucket)_worstTickBucket).ToString()
				: "no probe frame";
			var job = "?";
			var defs = DefDatabase<JobDef>.AllDefsListForReading;
			if (_worstTickJob >= 0 && _worstTickJob < defs.Count)
				job = defs[_worstTickJob].defName;
			sb.AppendLine("[YaOpt-Probe]   worst tick: heaviest frame " + bucket + " / " + job +
				" = " + Ms(_worstTickFrameTicks) + " ms" +
				(_worstTickGc > 0 ? ", " + _worstTickGc + " gen0 collection(s) inside the tick" : ""));
		}

		// Allocation is the one cost that does not show up in a frame until it does: a per-tick
		// allocation of a few hundred bytes is invisible in every table above and then costs a
		// hundred milliseconds in one tick. The delta is what the window grew by, not churn.
		private static void AppendHeap(StringBuilder sb, double frameMs)
		{
			var heap = GC.GetTotalMemory(false);
			var gen0 = GcCount(0) - _gc0Start;
			var grew = heap - _heapStart;
			// Zero collections with a growing heap is a real reading, not a broken counter: the
			// measurement profile can tune GC off precisely so a pause does not pollute the window.
			// The allocation is still real, only not reclaimed inside this window.
			var gcLine = gen0 + "/" + (GcCount(1) - _gc1Start) + "/" + (GcCount(2) - _gc2Start) +
				" (gen0/1/2)";
			if (gen0 == 0 && grew > 1048576)
				gcLine += " -- no gen0 while growing " + (grew / 1048576.0).ToString("F1") +
					" MB (GC tuned off for measurement, or counters unavailable)";
			sb.AppendLine("[YaOpt-Probe] HEAP: " + (heap / 1048576.0).ToString("F2") + " MB, " +
				(grew / 1024.0).ToString("F0") + " KB/window, " +
				(frameMs / WindowTicks).ToString("F3") + " ms/tick | GC " + gcLine);
		}

		// Nested frames, so these numbers are taken out of their caller's self and no total moves.
		// That is the point: the driver table can say a job costs 26 us per tick, only this can say
		// which line of its tickAction the 26 us belongs to.
		private static void AppendComponents(StringBuilder sb, Ledger[] buckets)
		{
			var used = buckets[(int)AiProbeBucket.CompScannerUsed];
			var learn = buckets[(int)AiProbeBucket.SkillTrackerLearn];
			var bed = buckets[(int)AiProbeBucket.BedRelatedEffects];
			var wake = buckets[(int)AiProbeBucket.RestShouldWakeUp];
			var fall = buckets[(int)AiProbeBucket.RestCanFallAsleep];
			if (used.Calls == 0 && learn.Calls == 0 && bed.Calls == 0)
				return;
			sb.AppendLine("[YaOpt-Probe] VANILLA HELPERS CALLED FROM TICK ACTIONS (nested, self time):");
			AppendHelperRow(sb, "CompScanner.Used", used);
			AppendHelperRow(sb, "Pawn_SkillTracker.Learn", learn);
			AppendHelperRow(sb, "Toils_LayDown.BedEffects", bed);
			AppendHelperRow(sb, "RestUtility.ShouldWakeUp", wake);
			AppendHelperRow(sb, "RestUtility.CanFallAsleep", fall);
			AppendHelperRow(sb, "JobDriver_PlantWork.WorkDonePerTick",
				buckets[(int)AiProbeBucket.PlantWorkSpeed]);
		}

		// Three blocks the first version of the probe could not see. They are printed together
		// because each is the sizing input for a different candidate and all three are "cost of a
		// decision that runs on a schedule of its own", not inside any root frame:
		//
		//   ENEMY PRESENCE   the 100-tick "is an enemy near" walk. Outside every root frame, so it
		//                    never appeared in the AI budget at all.
		//   WAIT AUTO-ATTACK the 9-cell scan, split by faction, because a hostile-presence shortcut
		//                    can only answer it for player-faction pawns.
		//   LIFE CYCLE CHURN the 1-tick Wait_MaintainPosture inserted after every successful job:
		//                    construction, one toil advance and teardown, i.e. a whole job life
		//                    cycle spent holding a posture.
		private static void AppendProbeV2(StringBuilder sb, Ledger[] buckets)
		{
			var enemies = _enemyScans;
			if (enemies != null && enemies.Calls != 0)
			{
				sb.AppendLine("[YaOpt-Probe] ENEMY PRESENCE SCAN (EnemiesAreNearby, leaf, outside every root frame):");
				sb.AppendLine("[YaOpt-Probe]   " + "scope".PadRight(20) + "   ms/win   calls   us/call  max us");
				AppendEnemyRow(sb, "all", enemies.Self, enemies.Calls, enemies.Max);
				AppendEnemyRow(sb, "  MindState 100t", enemies.MindSelf, enemies.MindCalls, 0);
				AppendEnemyRow(sb, "  player faction", enemies.OwnSelf, enemies.OwnCalls, 0);
				sb.AppendLine("[YaOpt-Probe]   -- MindState " + Share(enemies.MindCalls, enemies.Calls) +
					" of calls, player faction " + Share(enemies.OwnCalls, enemies.Calls) +
					", returned false " + Share(enemies.EmptyCalls, enemies.Calls) +
					" (that last set is what a hostile-presence shortcut changes)");
			}

			var waits = _waitAutoAttacks;
			if (waits != null && waits.PlayerCalls + waits.OtherCalls != 0)
			{
				sb.AppendLine("[YaOpt-Probe] WAIT AUTO-ATTACK BY FACTION (CheckForAutoAttack, 9-cell scan):");
				sb.AppendLine("[YaOpt-Probe]   " + "faction".PadRight(20) + "   ms/win   calls   us/call");
				AppendEnemyRow(sb, "player", waits.PlayerSelf, waits.PlayerCalls, 0);
				AppendEnemyRow(sb, "other", waits.OtherSelf, waits.OtherCalls, 0);
				sb.AppendLine("[YaOpt-Probe]   -- player share " +
					Share(waits.PlayerSelf, waits.PlayerSelf + waits.OtherSelf) +
					" of the time; a shortcut can only reach the player rows");
			}

			var churn = _shortWaits;
			if (churn != null && churn.Starts != 0)
			{
				var startCalls = buckets[(int)AiProbeBucket.StartJob].Calls;
				var total = churn.StartTicks + churn.AdvanceTicks + churn.EndTicks;
				sb.AppendLine("[YaOpt-Probe] JOB LIFE CYCLE CHURN (1-tick Wait_MaintainPosture inserted after a job):");
				sb.AppendLine("[YaOpt-Probe]   starts " + churn.Starts + " (" +
					Share(churn.Starts, startCalls) + " of StartJob calls)  construction " +
					Ms(churn.StartTicks) + " ms  advance " + Ms(churn.AdvanceTicks) +
					" ms  teardown " + Ms(churn.EndTicks) + " ms (self)");
				sb.AppendLine("[YaOpt-Probe]   -- total " + Ms(total) +
					" ms, " + Share(total, buckets[(int)AiProbeBucket.DriverTick].Inclusive) +
					" of DriverTick, for a job whose only effect is to keep the posture for one tick");
			}
		}

		private static void AppendEnemyRow(StringBuilder sb, string name, long ticks, long calls, long max)
		{
			sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(20) + " " + Ms(ticks).PadLeft(8) + " " +
				calls.ToString().PadLeft(7) + " " + Us(ticks, calls).PadLeft(8) +
				(max > 0 ? "  " + Us(max, 1).PadLeft(7) : "         "));
		}

		private static string Share(long part, long whole)
		{
			if (whole <= 0)
				return "0%";
			return (part * 100.0 / whole).ToString("F1") + "%";
		}

		private static void AppendHelperRow(StringBuilder sb, string name, Ledger ledger)
		{
			if (ledger.Calls == 0)
				return;
			sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(30) + " " + Ms(ledger.Self).PadLeft(8) +
				" ms  " + ledger.Calls.ToString().PadLeft(7) + " calls  " +
				Us(ledger.Self, ledger.Calls).PadLeft(7) + " us/call  max " +
				Us(ledger.Max, 1).PadLeft(9) + " us");
		}

		private static void AppendBudget(StringBuilder sb, Ledger[] buckets, double frameMs)
		{
			var think = buckets[(int)AiProbeBucket.ThinkDecision];
			var driver = buckets[(int)AiProbeBucket.DriverTick];
			var interval = buckets[(int)AiProbeBucket.DriverTickInterval];

			sb.AppendLine("[YaOpt-Probe] BUDGET (share of the window):");
			AppendRoot(sb, "ThinkTree", think, frameMs);
			AppendRoot(sb, "JobDriver", driver, frameMs);
			AppendRoot(sb, "DriverTickInterval", interval, frameMs);

			// Root frames do not nest inside each other, so they add. StartJob is separate from the
			// think tree (the caller starts the job after the think node returns) and may nest under
			// the constant/override entry points, which makes this a slight over-count.
			var total = think.Inclusive + driver.Inclusive + interval.Inclusive +
				buckets[(int)AiProbeBucket.StartJob].Inclusive +
				buckets[(int)AiProbeBucket.ThinkConstant].Inclusive +
				buckets[(int)AiProbeBucket.ThinkOverride].Inclusive;
			var totalMs = total / _perMs;
			sb.AppendLine("[YaOpt-Probe]   " + "AI TOTAL".PadRight(10) + " " +
				totalMs.ToString("F2").PadLeft(9) + " ms  " +
				(frameMs > 0 ? (totalMs / frameMs * 100.0).ToString("F1").PadLeft(5) : "  0.0") +
				"%  " + (totalMs / WindowTicks).ToString("F3").PadLeft(8) + " ms/tick");

			// The three entry points are a chain, not siblings: CheckForJobOverride opens a whole
			// DetermineNextJob, and DetermineNextJob starts with the constant tree. Adding all three
			// therefore charges part of the think twice. Every root frame that opened while another
			// root was already open recorded its inclusive time in Nested, and that is exactly the
			// amount counted twice, so the honest figure can be printed next to the raw one.
			var nested = buckets[(int)AiProbeBucket.ThinkDecision].Nested +
				buckets[(int)AiProbeBucket.ThinkConstant].Nested +
				buckets[(int)AiProbeBucket.ThinkOverride].Nested +
				buckets[(int)AiProbeBucket.StartJob].Nested +
				buckets[(int)AiProbeBucket.DriverTick].Nested +
				buckets[(int)AiProbeBucket.DriverTickInterval].Nested;
			if (nested > 0)
			{
				var uniqueMs = (total - nested) / _perMs;
				sb.AppendLine("[YaOpt-Probe]   " + "AI UNIQUE".PadRight(10) + " " +
					uniqueMs.ToString("F2").PadLeft(9) + " ms  " +
					(frameMs > 0 ? (uniqueMs / frameMs * 100.0).ToString("F1").PadLeft(5) : "  0.0") +
					"%  " + (uniqueMs / WindowTicks).ToString("F3").PadLeft(8) +
					" ms/tick  (minus " + Ms(nested) + " ms of nested roots)");
			}
		}

		// Everything that is not a root. Self time, so the rows add up: a row never contains another.
		private static void AppendLedger(StringBuilder sb, Ledger[] buckets)
		{
			sb.AppendLine("[YaOpt-Probe] DECISION LEDGER (self time, sorted):");
			var order = new List<int>(buckets.Length);
			for (var i = 0; i < buckets.Length; i++)
			{
				if (i == (int)AiProbeBucket.ThinkDecision || i == (int)AiProbeBucket.DriverTick ||
					i == (int)AiProbeBucket.DriverEndCheck || i == (int)AiProbeBucket.DriverToilAdvance ||
					i == (int)AiProbeBucket.DriverTickInterval ||
					// These have dedicated tables below; printing them here too reads as a duplicate.
					i == (int)AiProbeBucket.ThinkNode || i == (int)AiProbeBucket.ThinkPriority ||
					i == (int)AiProbeBucket.ToilPreTick || i == (int)AiProbeBucket.ToilTickAction ||
					// Split of StartJob, printed by AppendJobConstruction.
					i == (int)AiProbeBucket.MakeDriver || i == (int)AiProbeBucket.SetupToils ||
					i == (int)AiProbeBucket.PreToilReservations)
					continue;
				if (buckets[i].Calls > 0)
					order.Add(i);
			}
			order.Sort((a, b) => buckets[b].Self.CompareTo(buckets[a].Self));
			for (var i = 0; i < order.Count; i++)
			{
				var index = order[i];
				var ledger = buckets[index];
				var name = ((AiProbeBucket)index).ToString().PadRight(18);
				sb.AppendLine("[YaOpt-Probe]   " + name + " : " + Ms(ledger.Self) + " ms self, " +
					Ms(ledger.Inclusive) + " ms incl, " + ledger.Calls + " calls, " +
					Us(ledger.Self, ledger.Calls) + " us/call, max " + Us(ledger.Max, 1) + " us");
			}
			var think = buckets[(int)AiProbeBucket.ThinkDecision];
			sb.AppendLine("[YaOpt-Probe]   ResidualThink      : " + Ms(think.Self) +
				" ms (think tree minus probed work givers)");
		}

		// Which ThingRequestGroup the decision-side searches actually go after. A group plus the
		// "no giver" flag is enough to tell a work scan (giver present) from a think-node probe (no
		// giver), and those have completely different fixes.
		private static void AppendSearches(StringBuilder sb)
		{
			var table = _threadSearches;
			if (table == null)
				return;
			var total = 0L;
			var calls = 0L;
			for (var i = 0; i < table.Length; i++)
			{
				total += table[i].Self;
				calls += table[i].Calls;
			}
			if (calls == 0)
				return;
			var rows = new List<int>();
			for (var i = 0; i < table.Length; i++)
			{
				if (table[i].Calls != 0)
					rows.Add(i);
			}
			rows.Sort((a, b) => table[b].Self.CompareTo(table[a].Self));
			sb.AppendLine("[YaOpt-Probe] SEARCH BY THING GROUP (GenClosest, self, " + calls + " calls, " +
				Ms(total) + " ms):");
			sb.AppendLine("[YaOpt-Probe]   " + "thing group".PadRight(30) + "    self   calls  us/call" +
				"      max   no-giver      share");
			for (var i = 0; i < rows.Count && i < 8; i++)
			{
				var row = table[rows[i]];
				sb.AppendLine("[YaOpt-Probe]   " +
					((ThingRequestGroup)rows[i]).ToString().PadRight(30) + " " +
					Ms(row.Self).PadLeft(7) + " " + row.Calls.ToString().PadLeft(7) + " " +
					Us(row.Self, row.Calls).PadLeft(7) + " " + Us(row.Max, 1).PadLeft(8) + " " +
					Ms(row.FreeSelf).PadLeft(10) + " " +
					(total > 0 ? (row.Self * 100.0 / total).ToString("F1").PadLeft(7) + "%" : "      -"));
			}
			AppendSearchCallers(sb, calls);
		}

		// The group table says what was searched for, not who searched. 94% of the searches in the
		// 150-pawn window had no giver, so the caller is the only fact that decides whether the fix
		// is a chair lookup, a reading chair, a turret mount or a mod.
		private static void AppendSearchCallers(StringBuilder sb, long allCalls)
		{
			if (_callerCount == 0)
				return;
			var rows = new List<int>(_callerCount);
			for (var i = 0; i < _callerCount; i++)
				rows.Add(i);
			rows.Sort((a, b) => _callers[b].Ticks.CompareTo(_callers[a].Ticks));
			sb.AppendLine("[YaOpt-Probe] SEARCH CALLERS (sampled 1/" + CallerSampleRate + " of " +
				allCalls + " searches, first RimWorld/Verse frame above GenClosest):");
			sb.AppendLine("[YaOpt-Probe]   " + "caller".PadRight(46) + "  samples  us/call   est ms");
			for (var i = 0; i < rows.Count && i < 10; i++)
			{
				var row = _callers[rows[i]];
				if (row.Samples == 0)
					continue;
				// Extrapolating from one or two samples multiplies their noise by the sample rate.
				// Below five samples only the measured per-call figure is worth reading.
				var est = row.Samples >= 5
					? Ms(row.Ticks * CallerSampleRate)
					: "n<5";
				sb.AppendLine("[YaOpt-Probe]   " + _callerNames[rows[i]].PadRight(46) + " " +
					row.Samples.ToString().PadLeft(8) + " " +
					Us(row.Ticks, row.Samples).PadLeft(8) + " " + est.PadLeft(8));
			}
		}

		// One table per think-node phase. Rows are named by runtime type, so a mod giver that inherits
		// ThinkNode_JobGiver shows up under its own name instead of "ThinkNode_JobGiver".
		private static void AppendNodeTable(StringBuilder sb, NodeLedger[] nodes, string title, int patched)
		{
			if (nodes == null)
				return;
			var total = 0L;
			var calls = 0L;
			for (var i = 0; i < nodes.Length; i++)
			{
				total += nodes[i].Self;
				calls += nodes[i].Calls;
			}
			if (calls == 0)
				return;
			var rows = new List<int>();
			for (var i = 0; i < nodes.Length; i++)
			{
				if (nodes[i].Calls != 0)
					rows.Add(i);
			}
			rows.Sort((a, b) => nodes[b].Self.CompareTo(nodes[a].Self));
			sb.AppendLine("[YaOpt-Probe] " + title + " (" + calls + " calls, " + Ms(total) +
				" ms self, " + patched + " methods patched, " + _nodeNames.Count + " types seen):");
			sb.AppendLine("[YaOpt-Probe]   " + "node".PadRight(40) + "    self   calls  us/call      max   share");
			for (var i = 0; i < rows.Count && i < 14; i++)
			{
				var index = rows[i];
				var row = nodes[index];
				var name = index < _nodeNames.Count ? _nodeNames[index] : "node" + index;
				sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(40) + " " +
					Ms(row.Self).PadLeft(7) + " " + row.Calls.ToString().PadLeft(7) + " " +
					Us(row.Self, row.Calls).PadLeft(7) + " " + Us(row.Max, 1).PadLeft(8) + " " +
					(total > 0 ? (row.Self * 100.0 / total).ToString("F1").PadLeft(7) + "%" : "      -"));
			}
		}

		// The one tick a player feels. The window table is a 600-tick average and cannot explain a
		// 10 ms spike, so the worst tick keeps its own buckets and its own think-node rows.
		//
		// The bucket rows come first and are the authoritative split: on the 149-pawn window the
		// heaviest frame was a driver interval action, so a table titled "inside think" reported
		// 1.1 ms of a 8.9 ms spike and pointed at the wrong subsystem.
		private static void AppendWorstTickNodes(StringBuilder sb)
		{
			if (_worstTickAt == 0)
				return;
			var root = _worstTickBucket >= 0 && _worstTickBucket < (int)AiProbeBucket.Count
				? ((AiProbeBucket)_worstTickBucket).ToString()
				: "-";
			var all = DefDatabase<JobDef>.AllDefsListForReading;
			var job = _worstTickJob >= 0 && _worstTickJob < all.Count ? all[_worstTickJob].defName : "-";
			sb.AppendLine("[YaOpt-Probe] WORST TICK (tick " + _worstTickAt + ", " +
				Ms(_worstTickFrameTicks) + " ms in the heaviest frame: " + root + " / " + job + "):");

			var buckets = _worstBucketSelf;
			if (buckets != null)
			{
				var order = new List<int>();
				for (var i = 0; i < buckets.Length; i++)
				{
					if (buckets[i] != 0)
						order.Add(i);
				}
				order.Sort((a, b) => buckets[b].CompareTo(buckets[a]));
				for (var i = 0; i < order.Count && i < 6; i++)
				{
					sb.AppendLine("[YaOpt-Probe]   " + ((AiProbeBucket)order[i]).ToString().PadRight(34) +
						" " + Ms(buckets[order[i]]).PadLeft(8) + " ms self");
				}
			}

			var worst = _worstNodeSelf;
			if (worst == null)
				return;
			var rows = new List<int>();
			for (var i = 0; i < worst.Length; i++)
			{
				if (worst[i] != 0)
					rows.Add(i);
			}
			if (rows.Count == 0)
				return;
			rows.Sort((a, b) => worst[b].CompareTo(worst[a]));
			sb.AppendLine("[YaOpt-Probe]   -- think nodes in that tick --");
			for (var i = 0; i < rows.Count && i < 6; i++)
			{
				var index = rows[i];
				var name = index < _nodeNames.Count ? _nodeNames[index] : "node" + index;
				sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(40) + " " + Ms(worst[index]).PadLeft(8) + " ms");
			}
		}

		private static void AppendRoot(StringBuilder sb, string name, Ledger root, double frameMs)
		{
			var ms = root.Inclusive / _perMs;
			var share = frameMs > 0 ? ms / frameMs * 100.0 : 0.0;
			sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(10) + " " + ms.ToString("F2").PadLeft(9) + " ms  " +
				share.ToString("F1").PadLeft(5) + "%  " + (ms / WindowTicks).ToString("F3").PadLeft(8) +
				" ms/tick  " + root.Calls + " calls  " + Us(root.Inclusive, root.Calls) + " us/call");
		}

		private static void AppendDriverSection(StringBuilder sb, Ledger[] buckets, Ledger driver)
		{
			var endCheck = buckets[(int)AiProbeBucket.DriverEndCheck];
			var advance = buckets[(int)AiProbeBucket.DriverToilAdvance];
			var interval = buckets[(int)AiProbeBucket.DriverTickInterval];

			// Sum of every driver frame's own self time. This is the authoritative figure: the
			// subtraction below it looks exact but is not, because EndCheck and ToilAdvance also
			// run outside DriverTick (StartJob, ReadyForNextToil, the instant-toil cascade), so
			// their totals over-remove. On the 150-pawn window the subtraction said 6.85 ms while
			// the true sum was 18.81 ms -- it was eating 11.97 ms the driver never contained.
			var self = _driverExclusive;

			sb.AppendLine("[YaOpt-Probe] JOB DRIVER (per pawn-tick):");
			sb.AppendLine("[YaOpt-Probe]   DriverTick        : " + Ms(driver.Inclusive) + " ms incl, " +
				driver.Calls + " calls, " + Us(driver.Inclusive, driver.Calls) + " us/call, max " +
				Us(driver.Max, 1) + " us");
			sb.AppendLine("[YaOpt-Probe]   DriverSelf        : " + Ms(self) + " ms" +
				(driver.Inclusive > 0
					? " (" + (self * 100.0 / driver.Inclusive).ToString("F1") + "% of driver; " +
					  "framework + toil tickAction + preTickActions)"
					: ""));
			// How much of the end check and advance totals ran outside DriverTick. The two bucket
			// totals minus what the driver actually contained. Without this line the three rows
			// appear to add up to more than DriverTick and look like a measurement bug.
			var outside = endCheck.Inclusive + advance.Inclusive - (driver.Inclusive - self);
			if (outside > 0)
				sb.AppendLine("[YaOpt-Probe]   DriverOutside     : " + Ms(outside) +
					" ms (end check + advance that ran outside DriverTick: StartJob / ReadyForNextToil)");
			sb.AppendLine("[YaOpt-Probe]   EndCheck          : " + Ms(endCheck.Inclusive) + " ms incl, " +
				endCheck.Calls + " calls, " + Us(endCheck.Inclusive, endCheck.Calls) + " us/call, max " +
				Us(endCheck.Max, 1) + " us");
			sb.AppendLine("[YaOpt-Probe]   ToilAdvance       : " + Ms(advance.Inclusive) + " ms incl, " +
				advance.Calls + " calls, " + Us(advance.Inclusive, advance.Calls) + " us/call, max " +
				Us(advance.Max, 1) + " us");
			var preTick = buckets[(int)AiProbeBucket.ToilPreTick];
			var tickBody = buckets[(int)AiProbeBucket.ToilTickAction];
			if (preTick.Calls != 0 || tickBody.Calls != 0)
			{
				sb.AppendLine("[YaOpt-Probe]   BodyPreTick       : " + Ms(preTick.Self) + " ms wall, " +
					preTick.Calls + " calls, " + Us(preTick.Self, preTick.Calls) +
					" us/call (mod AddPreTickAction lands here)");
				sb.AppendLine("[YaOpt-Probe]   BodyTickAction    : " + Ms(tickBody.Self) + " ms wall, " +
					tickBody.Calls + " calls, " + Us(tickBody.Self, tickBody.Calls) +
					" us/call (wall clock, includes nested probes; do not add to DriverSelf)");
			}
			var autoAttack = buckets[(int)AiProbeBucket.WaitAutoAttack];
			var hostileQuery = buckets[(int)AiProbeBucket.HostileTargetQuery];
			if (autoAttack.Calls != 0)
			{
				sb.AppendLine("[YaOpt-Probe]   WaitAutoAttack    : " + Ms(autoAttack.Inclusive) +
					" ms incl, " + autoAttack.Calls + " calls, " +
					Us(autoAttack.Inclusive, autoAttack.Calls) + " us/call, max " +
					Us(autoAttack.Max, 1) + " us");
				if (hostileQuery.Calls != 0)
					sb.AppendLine("[YaOpt-Probe]     of which HostileQuery: " + Ms(hostileQuery.Inclusive) +
						" ms incl, " + hostileQuery.Calls + " calls, " +
						Us(hostileQuery.Inclusive, hostileQuery.Calls) + " us/call");
			}
			sb.AppendLine("[YaOpt-Probe]   DriverTickInterval: " + Ms(interval.Inclusive) + " ms incl, " +
				interval.Calls + " calls, " + Us(interval.Inclusive, interval.Calls) + " us/call, max " +
				Us(interval.Max, 1) + " us");
		}

		// The answer to "is the driver doing useless work". BareWait is a toil with no action and no
		// condition: the tick buys a countdown and nothing else.
		private static void AppendShapes(StringBuilder sb, Ledger driver)
		{
			var shapes = _threadShapes;
			if (shapes == null)
				return;
			sb.AppendLine("[YaOpt-Probe] DRIVER SELF BY TOIL SHAPE (excludes end check and advance):");
			var total = 0L;
			for (var i = 0; i < shapes.Length; i++)
				total += shapes[i].Self;
			for (var i = 0; i < shapes.Length; i++)
			{
				var shape = shapes[i];
				if (shape.Calls == 0)
					continue;
				var name = ((DriverShape)i).ToString().PadRight(20);
				var share = total > 0 ? shape.Self * 100.0 / total : 0.0;
				var ofDriver = driver.Inclusive > 0 ? shape.Self * 100.0 / driver.Inclusive : 0.0;
				sb.AppendLine("[YaOpt-Probe]   " + name + " " + Ms(shape.Self).PadLeft(8) + " ms  " +
					share.ToString("F1").PadLeft(5) + "% of self  " +
					ofDriver.ToString("F1").PadLeft(5) + "% of driver  " +
					shape.Calls + " calls  " + Us(shape.Self, shape.Calls) + " us/call");
			}
		}

		// The table the skip decision is actually made from. JobDriver.DriverTick is one non-virtual
		// method shared by every driver subclass, so a guard can only whitelist by exact type --
		// which makes "how much does each type cost, and how much of it is removable" the only
		// useful question. BareWait in the shape table answers a weaker version of it: it says the
		// toil has no action, not that the tick can be removed. A Delay toil also has no action and
		// still owns a countdown that only DriverTick advances, so the two are reported apart.
		private static void AppendSkipCandidates(StringBuilder sb, Ledger driver, double frameMs)
		{
			var table = _threadDriverTypes;
			if (table == null || _driverTypeCount == 0)
				return;

			var totalCalls = 0L;
			var totalSelf = 0L;
			var neverCalls = 0L;
			var arrivalCalls = 0L;
			var passiveCalls = 0L;
			var passiveSelf = 0L;
			var timerCalls = 0L;
			var timerSelf = 0L;
			var moteCalls = 0L;
			var preTickCalls = 0L;
			var noToilCalls = 0L;
			for (var i = 0; i < _driverTypeCount; i++)
			{
				totalCalls += table[i].Calls;
				totalSelf += table[i].Self;
				neverCalls += table[i].PassiveNever;
				arrivalCalls += table[i].PassiveArrival;
				passiveCalls += table[i].PassiveNever + table[i].PassiveArrival;
				passiveSelf += table[i].PassiveSelf;
				timerCalls += table[i].Timer;
				timerSelf += table[i].TimerSelf;
				moteCalls += table[i].HasMote;
				preTickCalls += table[i].HasPreTick;
				noToilCalls += table[i].NoToil;
			}
			if (totalCalls == 0)
				return;

			var order = new List<int>(_driverTypeCount);
			for (var i = 0; i < _driverTypeCount; i++)
			{
				if (table[i].Calls != 0)
					order.Add(i);
			}
			order.Sort((a, b) => table[b].Self.CompareTo(table[a].Self));

			sb.AppendLine("[YaOpt-Probe] SKIP CANDIDATE (removable tail by driver type, self time):");
			sb.AppendLine("[YaOpt-Probe]   " + "driver type".PadRight(32) + "  ticks     self  never" +
				"  arriv  timer   mote pretick notoil     skip  skip%");
			for (var i = 0; i < order.Count && i < 12; i++)
			{
				var row = table[order[i]];
				var share = driver.Inclusive > 0 ? row.PassiveSelf * 100.0 / driver.Inclusive : 0.0;
				sb.AppendLine("[YaOpt-Probe]   " + row.Type.Name.PadRight(32) + " " +
					row.Calls.ToString().PadLeft(6) + " " + Ms(row.Self).PadLeft(7) + " " +
					row.PassiveNever.ToString().PadLeft(6) + " " +
					row.PassiveArrival.ToString().PadLeft(6) + " " +
					row.Timer.ToString().PadLeft(6) + " " +
					row.HasMote.ToString().PadLeft(6) + " " +
					row.HasPreTick.ToString().PadLeft(7) + " " +
					row.NoToil.ToString().PadLeft(6) + " " + Ms(row.PassiveSelf).PadLeft(7) + " " +
					share.ToString("F1").PadLeft(6));
			}

			sb.AppendLine("[YaOpt-Probe]   " + "TOTAL".PadRight(32) + " " +
				totalCalls.ToString().PadLeft(6) + " " + Ms(totalSelf).PadLeft(7) + " " +
				neverCalls.ToString().PadLeft(6) + " " + arrivalCalls.ToString().PadLeft(6) + " " +
				timerCalls.ToString().PadLeft(6) + " " + moteCalls.ToString().PadLeft(6) + " " +
				preTickCalls.ToString().PadLeft(7) + " " + noToilCalls.ToString().PadLeft(6) + " " +
				Ms(passiveSelf).PadLeft(7) + " " +
				(driver.Inclusive > 0 ? (passiveSelf * 100.0 / driver.Inclusive).ToString("F1") : "0.0")
				.PadLeft(6));
			sb.AppendLine("[YaOpt-Probe]   => " + passiveCalls + " of " + totalCalls + " pawn-ticks (" +
				(passiveCalls * 100.0 / totalCalls).ToString("F1") + "%) are removable: " +
				Ms(passiveSelf) + " ms = " +
				(driver.Inclusive > 0 ? (passiveSelf * 100.0 / driver.Inclusive).ToString("F1") : "0.0") +
				"% of driver, " +
				(frameMs > 0 ? (passiveSelf / _perMs * 100.0 / frameMs).ToString("F2") : "0.00") +
				"% of frame");
			sb.AppendLine("[YaOpt-Probe]   TRAP " + timerCalls + " Delay ticks, " + Ms(timerSelf) +
				" ms: BareWait calls these skippable, but their countdown only advances inside " +
				"DriverTick. A guard without the Delay clause stretches them by the skip factor.");
			AppendGotoSkipEvidence(sb);
			AppendGuardDenominator(sb);
		}

		// JobDriver_Goto adds its exit-map preTickAction unconditionally, so the walk toil is never
		// passive no matter how the rest of the shape looks. Whether that gate can be dropped
		// depends on how often exitMapOnArrival is actually set and how often a facing duty
		// installs a real tickAction, which is a per-save fact and not a source fact.
		private static void AppendGotoSkipEvidence(StringBuilder sb)
		{
			if (_gotoTicks == 0)
				return;
			sb.AppendLine("[YaOpt-Probe]   Goto " + _gotoTicks + " ticks: exitMapOnArrival " +
				_gotoExitMapTicks + " (" +
				(_gotoExitMapTicks * 100.0 / _gotoTicks).ToString("F1") + "%), facing tickAction " +
				_gotoFacingTicks + " (" + (_gotoFacingTicks * 100.0 / _gotoTicks).ToString("F1") +
				"%)");
		}

		// A guard on Pawn_JobTracker.JobTrackerTick pays for every spawned pawn, including the ones
		// with no driver, so the cost is calls x nanoseconds while the saving only applies to the
		// sub-set that has one. On DriverTick instead the two sets are the same, but the method body
		// is inside a try region and cannot take an early ret.
		private static void AppendGuardDenominator(StringBuilder sb)
		{
			if (_jobTrackerTicks == 0)
				return;
			sb.AppendLine("[YaOpt-Probe]   JobTrackerTick " + _jobTrackerTicks + " calls, " +
				_jobTrackerWithDriver + " with a driver (" +
				(_jobTrackerWithDriver * 100.0 / _jobTrackerTicks).ToString("F1") + "%)");
		}

		// The v3 scheduler measured before it exists. Every pawn-tick is classified into one of the
		// four modes and, using the toil age and the deadline, the ticks a cadence would skip are
		// counted with the DriverTick inclusive time they carried. This is a ceiling on the saving:
		// a tick that would have ended the job here instead ends it on the next due tick, and the
		// job's own work moves with it rather than disappearing.
		private static void AppendShadow(StringBuilder sb, Ledger driver, double frameMs)
		{
			var table = _threadModes;
			if (table == null)
				return;
			var ticks = 0L;
			var self = 0L;
			var skippable = 0L;
			var skippableSelf = 0L;
			var endCheck = 0L;
			var conditionSaved = 0L;
			for (var i = 0; i < table.Length; i++)
			{
				ticks += table[i].Ticks;
				self += table[i].Self;
				skippable += table[i].Skippable;
				skippableSelf += table[i].SkippableSelf;
				endCheck += table[i].EndCheck;
				if (table[i].Ticks == 0)
					continue;
				var avg = table[i].KSum / (double)table[i].Ticks;
				if (avg > 1.0)
					conditionSaved += (long)(table[i].EndCheck * (1.0 - 1.0 / avg));
			}
			if (ticks == 0)
				return;

			sb.AppendLine("[YaOpt-Probe] V3 SHADOW (cadence simulation, K from UpdateRateTicks):");
			sb.AppendLine("[YaOpt-Probe]   " + "mode".PadRight(16) + "  ticks   share  skippable  skip%"
				+ "   avgK  sentinel  deadline   endchk  condsave     saved   of driver");
			for (var i = 0; i < table.Length; i++)
			{
				var row = table[i];
				if (row.Ticks == 0)
					continue;
				var share = ticks > 0 ? row.Ticks * 100.0 / ticks : 0.0;
				var skipShare = row.Ticks > 0 ? row.Skippable * 100.0 / row.Ticks : 0.0;
				var avgK = row.Ticks > 0 ? row.KSum / (double)row.Ticks : 0.0;
				var ofDriver = driver.Inclusive > 0 ? row.SkippableSelf * 100.0 / driver.Inclusive : 0.0;
				var modeCondSaved = avgK > 1.0 ? (long)(row.EndCheck * (1.0 - 1.0 / avgK)) : 0L;
				sb.AppendLine("[YaOpt-Probe]   " + ((DriverMode)i).ToString().PadRight(16) + " " +
					row.Ticks.ToString().PadLeft(6) + " " + share.ToString("F1").PadLeft(6) + "%  " +
					row.Skippable.ToString().PadLeft(9) + " " + skipShare.ToString("F1").PadLeft(6) + "%  " +
					avgK.ToString("F1").PadLeft(5) + " " + row.SentinelWakes.ToString().PadLeft(8) + " " +
					row.DeadlineTicks.ToString().PadLeft(9) + " " + Ms(row.EndCheck).PadLeft(8) + " " +
					Ms(modeCondSaved).PadLeft(9) + " " + Ms(row.SkippableSelf).PadLeft(8) + " " +
					ofDriver.ToString("F1").PadLeft(8) + "%");
			}
			sb.AppendLine("[YaOpt-Probe]   TOTAL " + ticks + " ticks, " + skippable + " skippable (" +
				(ticks > 0 ? (skippable * 100.0 / ticks).ToString("F1") : "0.0") + "%), " +
				Ms(skippableSelf) + " ms incl saved = " +
				(driver.Inclusive > 0 ? (skippableSelf * 100.0 / driver.Inclusive).ToString("F1") : "0.0") +
				"% of driver, " +
				(frameMs > 0 ? (skippableSelf / _perMs * 100.0 / frameMs).ToString("F2") : "0.00") +
				"% of frame; condition cadence removes about " + Ms(conditionSaved) +
				" ms of end check (gross; " + Ms(endCheck) + " ms total, 1/K still runs; skipped " +
				"ticks' end check is already inside the frame saving)");

			var types = _threadDriverTypes;
			if (types == null || _driverTypeCount == 0)
				return;
			var order = new List<int>(_driverTypeCount);
			for (var i = 0; i < _driverTypeCount; i++)
			{
				if (types[i].Skippable != 0)
					order.Add(i);
			}
			if (order.Count == 0)
				return;
			order.Sort((a, b) => types[b].SkippableSelf.CompareTo(types[a].SkippableSelf));
			sb.AppendLine("[YaOpt-Probe]   " + "driver type".PadRight(32) + "  skippable   saved ms   of driver");
			for (var i = 0; i < order.Count && i < 10; i++)
			{
				var row = types[order[i]];
				var ofDriver = driver.Inclusive > 0 ? row.SkippableSelf * 100.0 / driver.Inclusive : 0.0;
				sb.AppendLine("[YaOpt-Probe]   " + row.Type.Name.PadRight(32) + " " +
					row.Skippable.ToString().PadLeft(10) + " " + Ms(row.SkippableSelf).PadLeft(10) + " " +
					ofDriver.ToString("F1").PadLeft(9) + "%");
			}
		}

		// StartJob is one number that four unrelated things add up to. "Pool the driver, the job
		// costs 15 us" only holds if MakeDriver and SetupToils are the bulk; the cleanup of the
		// previous job and the reservations are paid either way, and a pool cannot touch them.
		private static void AppendJobConstruction(StringBuilder sb, Ledger[] buckets, double frameMs)
		{
			var start = buckets[(int)AiProbeBucket.StartJob];
			if (start.Calls == 0)
				return;
			var cleanup = buckets[(int)AiProbeBucket.JobCleanup];
			var make = buckets[(int)AiProbeBucket.MakeDriver];
			var toils = buckets[(int)AiProbeBucket.SetupToils];
			var reserve = buckets[(int)AiProbeBucket.PreToilReservations];

			sb.AppendLine("[YaOpt-Probe] JOB CONSTRUCTION (StartJob " + Ms(start.Inclusive) +
				" ms incl, " + start.Calls + " calls, " + Us(start.Inclusive, start.Calls) + " us/call):");
			AppendConstructionRow(sb, "previous job cleanup", cleanup, start.Inclusive);
			AppendConstructionRow(sb, "MakeDriver (Activator)", make, start.Inclusive);
			AppendConstructionRow(sb, "SetupToils (MakeNewToils)", toils, start.Inclusive);
			AppendConstructionRow(sb, "TryMakePreToilReservations", reserve, start.Inclusive);
			var residual = start.Inclusive - cleanup.Inclusive - make.Inclusive - toils.Inclusive -
				reserve.Inclusive;
			if (residual < 0)
				residual = 0;
			sb.AppendLine("[YaOpt-Probe]   " + "residual (queue, notify, stance)".PadRight(30) + " " +
				Ms(residual).PadLeft(8) + " ms  " +
				Us(residual, start.Calls).PadLeft(7) + " us/call  " +
				(start.Inclusive > 0 ? (residual * 100.0 / start.Inclusive).ToString("F1") : "0.0")
				.PadLeft(5) + "% of StartJob");
			var poolable = make.Inclusive + toils.Inclusive;
			sb.AppendLine("[YaOpt-Probe]   reusing the driver would remove MakeDriver + SetupToils = " +
				Ms(poolable) + " ms (" +
				(start.Inclusive > 0 ? (poolable * 100.0 / start.Inclusive).ToString("F1") : "0.0") +
				"% of StartJob, " +
				(frameMs > 0 ? (poolable / _perMs * 100.0 / frameMs).ToString("F2") : "0.00") +
				"% of frame)");
		}

		private static void AppendConstructionRow(StringBuilder sb, string name, Ledger ledger,
			long startInclusive)
		{
			if (ledger.Calls == 0)
				return;
			sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(30) + " " + Ms(ledger.Inclusive).PadLeft(8) +
				" ms  " + Us(ledger.Inclusive, ledger.Calls).PadLeft(7) + " us/call  " +
				(startInclusive > 0 ? (ledger.Inclusive * 100.0 / startInclusive).ToString("F1") : "0.0")
				.PadLeft(5) + "% of StartJob");
		}


		private static void AppendGivers(StringBuilder sb)
		{
			var givers = _threadGivers;
			if (givers == null)
				return;
			var all = DefDatabase<WorkGiverDef>.AllDefsListForReading;
			var rows = new List<int>();
			for (var i = 0; i < givers.Length; i++)
			{
				if (givers[i].Calls != 0 || givers[i].Self != 0 || givers[i].Search != 0 ||
					givers[i].Enum != 0)
					rows.Add(i);
			}
			// Sorted by total attributable cost, so a giver that costs a lot and offers no job is
			// visible. An earlier version only recorded the ones that produced a job, which hid
			// exactly the expensive failures.
			rows.Sort((a, b) => Total(b, givers).CompareTo(Total(a, givers)));
			sb.AppendLine("[YaOpt-Probe] TOP GIVERS (self + search + enum, top 15):");
			sb.AppendLine("[YaOpt-Probe]   " + "giver".PadRight(34) + "   self    search     enum" +
				"   calls  offers   total");
			for (var i = 0; i < rows.Count && i < 15; i++)
			{
				var row = givers[rows[i]];
				var name = rows[i] < all.Count ? all[rows[i]].defName : "index" + rows[i];
				sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(34) + " " +
					Ms(row.Self).PadLeft(6) + " " + Ms(row.Search).PadLeft(9) + " " +
					Ms(row.Enum).PadLeft(8) + " " + row.Calls.ToString().PadLeft(7) + " " +
					row.Offers.ToString().PadLeft(7) + " " + Ms(Total(rows[i], givers)).PadLeft(7));
			}
		}

		private static long Total(int index, GiverLedger[] givers)
		{
			return givers[index].Self + givers[index].Search + givers[index].Enum;
		}

		// TOP GIVERS keyed by WorkGiverDef splits one worktype across its givers (Firefighter alone
		// has several). A per-(pawn, worktype) scan cooldown would see the worktype total, so the
		// aggregate is what decides whether the cooldown skips anything useful: a worktype with
		// thousands of scans and a 0% offer rate is pure scan tax.
		private static void AppendWorkScans(StringBuilder sb)
		{
			var givers = _threadGivers;
			if (givers == null)
				return;
			var allGivers = DefDatabase<WorkGiverDef>.AllDefsListForReading;
			var allTypes = DefDatabase<WorkTypeDef>.AllDefsListForReading;
			if (allTypes.Count == 0)
				return;

			var scans = new int[allTypes.Count];
			var offers = new int[allTypes.Count];
			var self = new long[allTypes.Count];
			var search = new long[allTypes.Count];
			var enumeration = new long[allTypes.Count];
			for (var i = 0; i < givers.Length && i < allGivers.Count; i++)
			{
				var row = givers[i];
				if (row.Calls == 0 && row.Self == 0 && row.Search == 0 && row.Enum == 0)
					continue;
				var workType = allGivers[i].workType;
				if (workType == null || workType.index < 0 || workType.index >= allTypes.Count)
					continue;
				var index = workType.index;
				scans[index] += (int)row.Calls;
				offers[index] += (int)row.Offers;
				self[index] += row.Self;
				search[index] += row.Search;
				enumeration[index] += row.Enum;
			}

			var rows = new List<int>();
			for (var i = 0; i < allTypes.Count; i++)
			{
				if (scans[i] != 0)
					rows.Add(i);
			}
			if (rows.Count == 0)
				return;
			rows.Sort((a, b) => scans[b].CompareTo(scans[a]));
			sb.AppendLine("[YaOpt-Probe] WORK SCAN BY WORKTYPE (all givers of the type summed):");
			sb.AppendLine("[YaOpt-Probe]   " + "worktype".PadRight(26) + "   scans  offers  offer%"
				+ "      self    search      enum");
			for (var i = 0; i < rows.Count && i < 12; i++)
			{
				var index = rows[i];
				var rate = scans[index] > 0 ? offers[index] * 100.0 / scans[index] : 0.0;
				sb.AppendLine("[YaOpt-Probe]   " + allTypes[index].defName.PadRight(26) + " " +
					scans[index].ToString().PadLeft(7) + " " + offers[index].ToString().PadLeft(7) + " " +
					rate.ToString("F1").PadLeft(6) + "% " + Ms(self[index]).PadLeft(8) + " " +
					Ms(search[index]).PadLeft(9) + " " + Ms(enumeration[index]).PadLeft(9));
			}
		}

		private static void AppendJobs(StringBuilder sb, Ledger driver)
		{
			var jobs = _threadJobs;
			if (jobs == null)
				return;
			var all = DefDatabase<JobDef>.AllDefsListForReading;
			var endChecks = _threadEndChecks;
			var advances = _threadToilAdvances;
			var rows = new List<int>();
			for (var i = 0; i < jobs.Length; i++)
			{
				if (jobs[i].Calls != 0)
					rows.Add(i);
			}
			rows.Sort((a, b) => jobs[b].Inclusive.CompareTo(jobs[a].Inclusive));
			sb.AppendLine("[YaOpt-Probe] TOP JOBS (driver inclusive, top 15):");
			sb.AppendLine("[YaOpt-Probe]   " + "job def".PadRight(34) + "   incl  share   calls" +
				"   us/call      self   selfmax  toil");
			for (var i = 0; i < rows.Count && i < 15; i++)
			{
				var index = rows[i];
				var ledger = jobs[index];
				var name = index < all.Count ? all[index].defName : "index" + index;
				var share = driver.Inclusive > 0 ? ledger.Inclusive * 100.0 / driver.Inclusive : 0.0;
				// Self answers "how much is this def's own tickAction", so the framework share is not
				// charged to it. Interval actions are a separate root and never part of DriverTick.
				var self = ledger.Inclusive;
				if (endChecks != null && index < endChecks.Length)
					self -= endChecks[index].Inclusive;
				if (advances != null && index < advances.Length)
					self -= advances[index].Inclusive;
				if (self < 0)
					self = 0;
				sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(34) + " " + Ms(ledger.Inclusive).PadLeft(6) +
					" " + share.ToString("F1").PadLeft(5) + "% " + ledger.Calls.ToString().PadLeft(8) +
					" " + Us(ledger.Inclusive, ledger.Calls).PadLeft(8) + " " + Ms(self).PadLeft(8) + " ms" +
					" " + Us(ledger.SelfMax, 1).PadLeft(8) + " " +
					(ledger.SelfMax > 0 ? ledger.WorstToil.ToString() : "-").PadLeft(5));
			}
		}

		// Which job defs pay for a per-tick cost that is not the driver body itself: the fail
		// conditions of the current toil, or an expensive toil transition. A high per-call number
		// here next to a cheap row in TOP JOBS means the def spends its ticks checking whether it
		// may continue instead of doing work.
		private static void AppendJobTable(StringBuilder sb, string title, string shareLabel,
			JobLedger[] ledger, int rowsToPrint)
		{
			if (ledger == null)
				return;
			var all = DefDatabase<JobDef>.AllDefsListForReading;
			var rows = new List<int>();
			var total = 0L;
			for (var i = 0; i < ledger.Length; i++)
			{
				if (ledger[i].Calls == 0)
					continue;
				rows.Add(i);
				total += ledger[i].Inclusive;
			}
			if (rows.Count == 0)
				return;
			rows.Sort((a, b) => ledger[b].Inclusive.CompareTo(ledger[a].Inclusive));
			sb.AppendLine("[YaOpt-Probe] " + title + " (job def, " + shareLabel + "):");
			for (var i = 0; i < rows.Count && i < rowsToPrint; i++)
			{
				var row = ledger[rows[i]];
				var name = rows[i] < all.Count ? all[rows[i]].defName : "index" + rows[i];
				var share = total > 0 ? row.Inclusive * 100.0 / total : 0.0;
				sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(34) + " " + Ms(row.Inclusive).PadLeft(8) +
					" ms  " + share.ToString("F1").PadLeft(5) + "%  " + row.Calls + " calls  " +
					Us(row.Inclusive, row.Calls) + " us/call, max " + Us(row.Max, 1) + " us");
			}
		}

		// EndCurrentJob's inclusive time contains TryFindAndStartJob, i.e. the whole follow-up think
		// tree. Sorted by inclusive the table named Wait_MaintainPosture as an 87.8% cleanup cost
		// when its self was 1.4 ms for the entire window and the 40 ms was the next decision. Sort
		// by self so the table answers the question its title asks.
		private static void AppendJobEnds(StringBuilder sb)
		{
			var ledger = _threadEndJobs;
			if (ledger == null)
				return;
			var all = DefDatabase<JobDef>.AllDefsListForReading;
			var rows = new List<int>();
			var totalSelf = 0L;
			var totalIncl = 0L;
			for (var i = 0; i < ledger.Length; i++)
			{
				if (ledger[i].Calls == 0)
					continue;
				rows.Add(i);
				totalSelf += ledger[i].Self;
				totalIncl += ledger[i].Inclusive;
			}
			if (rows.Count == 0)
				return;
			rows.Sort((a, b) => ledger[b].Self.CompareTo(ledger[a].Self));
			sb.AppendLine("[YaOpt-Probe] JOB END (self = EndCurrentJob body only; incl adds the follow-up " +
				"think + StartJob. " + Ms(totalIncl) + " ms incl, " + Ms(totalSelf) + " ms self):");
			sb.AppendLine("[YaOpt-Probe]   " + "job def".PadRight(34) +
				"     self   share     incl   calls   us/call      max");
			for (var i = 0; i < rows.Count && i < 8; i++)
			{
				var row = ledger[rows[i]];
				var name = rows[i] < all.Count ? all[rows[i]].defName : "index" + rows[i];
				sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(34) + " " + Ms(row.Self).PadLeft(8) + " ms" +
					" " + (totalSelf > 0 ? (row.Self * 100.0 / totalSelf).ToString("F1").PadLeft(5) + "%" : "     -") +
					" " + Ms(row.Inclusive).PadLeft(8) + " " + row.Calls.ToString().PadLeft(7) +
					" " + Us(row.Inclusive, row.Calls).PadLeft(8) + " " + Us(row.Max, 1).PadLeft(8) + " us");
			}
		}

		// Per condition, not per def. The end check table says HaulToCell spends 3.0 us a tick there;
		// this says whether that is four cheap conditions or one expensive one, and how much is
		// neither: the try/catch, the CurToil getter, the loop and the debugLog branch.
		private static void AppendConditionDetail(StringBuilder sb, Ledger endCheck)
		{
			var table = _threadConditions;
			if (table == null || endCheck.Calls == 0)
				return;
			var all = DefDatabase<JobDef>.AllDefsListForReading;
			var rows = new List<int>();
			for (var i = 0; i < table.Length; i++)
			{
				if (table[i].Samples != 0)
					rows.Add(i);
			}
			if (rows.Count == 0)
				return;

			rows.Sort((a, b) => PerCall(b, table).CompareTo(PerCall(a, table)));
			var sampleFactor = ConditionSampleMask + 1;
			var attributed = 0L;
			for (var i = 0; i < table.Length; i++)
				attributed += table[i].Ticks * sampleFactor;

			sb.AppendLine("[YaOpt-Probe] END CONDITIONS BY SLOT (self time, sampled 1/" + sampleFactor + "):");
			sb.AppendLine("[YaOpt-Probe]   " + "job def".PadRight(34) + " side  slot    us/call" +
				"  samples      max  condition");
			for (var i = 0; i < rows.Count && i < 12; i++)
			{
				var index = rows[i];
				var row = table[index];
				var def = index / ConditionStride;
				var slot = index % ConditionStride;
				var name = def < all.Count ? all[def].defName : "index" + def;
				var isToil = slot >= ConditionToilBase;
				var displaySlot = isToil ? slot - ConditionToilBase : slot;
				var label = "?";
				if (_conditionNames != null)
					_conditionNames.TryGetValue(index, out label);
				sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(34) + " " +
					(isToil ? "toil" : "glob") + "  " + displaySlot.ToString().PadLeft(4) + " " +
					Us(row.Ticks, row.Samples).PadLeft(10) + " " + row.Samples.ToString().PadLeft(8) +
					" " + Us(row.Max, 1).PadLeft(9) + " us  " + label);
			}

			// The subtraction is the point of the section. A def whose conditions account for only a
			// fraction of its end check is not paying for its fail conditions, and PredictFail cannot
			// help it no matter which conditions get skipped.
			//
			// The scaled sum is an estimate, not a measurement: it multiplies ~15k samples by 16, so
			// the sampling error of the expensive slots is scaled with it. When the estimate
			// overshoots the measured total the remainder is negative, and clamping that to zero
			// would report a confident "framework is free" on the strength of noise. Report the sign.
			var totalMs = endCheck.Inclusive / _perMs;
			var attributedMs = attributed / _perMs;
			var frameworkMs = totalMs - attributedMs;
			var samples = 0L;
			for (var i = 0; i < table.Length; i++)
				samples += table[i].Samples;
			sb.AppendLine("[YaOpt-Probe]   COVERAGE: conditions " + attributedMs.ToString("F2") +
				" ms (estimated from " + samples + " samples, +/-" +
				(Math.Abs(frameworkMs) < totalMs * 0.05 ? "5" : "10") + "%), framework " +
				frameworkMs.ToString("F2") + " ms of " + totalMs.ToString("F2") + " ms end check" +
				(frameworkMs < 0 ? " (negative = the estimate overshot, framework is ~0)" : ""));
		}

		private static double PerCall(int index, ConditionLedger[] table)
		{
			return table[index].Samples > 0 ? table[index].Ticks / (double)table[index].Samples : 0;
		}

		// The projection a K has to be justified by. A job ends when one condition stops returning
		// Ongoing, and that result was recorded with the toil age at which it happened. Under a
		// cadence the check happens on due ticks (multiples of K from the toil start plus the forced
		// toil-start check), so an event at age a is delayed by (K - a mod K) mod K. Age 0 is the
		// forced toil-start check, which the scheduler must keep exact, so it is never delayed.
		//
		// This is an upper bound on correctness, not on saving: the state that failed here may have
		// recovered by the due tick. Read it as "the ending could have been seen this much later".
		private static void AppendConditionCadence(StringBuilder sb)
		{
			var ages = _conditionEndAge;
			var conditions = _threadConditions;
			if (ages == null)
				return;
			var total = 0L;
			for (var i = 0; i < ages.Length; i++)
				total += ages[i];
			if (total == 0)
				return;

			sb.AppendLine("[YaOpt-Probe] COND CADENCE SIM (" + total +
				" non-Ongoing results; delay an ending would see for a given K):");
			var ks = new[] { 2, 3, 4, 6, 8, 12, 15, 30 };
			for (var k = 0; k < ks.Length; k++)
			{
				var cand = ks[k];
				var delayed = 0L;
				var delaySum = 0L;
				var worst = 0;
				for (var age = 1; age < ages.Length; age++)
				{
					var count = ages[age];
					if (count == 0)
						continue;
					var delay = (cand - age % cand) % cand;
					if (delay == 0)
						continue;
					delayed += count;
					delaySum += delay * count;
					if (delay > worst)
						worst = delay;
				}
				sb.AppendLine("[YaOpt-Probe]   K=" + cand.ToString().PadLeft(2) + "  delayed " +
					delayed.ToString().PadLeft(5) + " / " + total + " (" +
					(delayed * 100.0 / total).ToString("F1") + "%), avg " +
					(delayed > 0 ? (delaySum / (double)delayed).ToString("F1") : "0.0") +
					" ticks, worst " + worst + " ticks");
			}

			if (conditions == null)
				return;
			var all = DefDatabase<JobDef>.AllDefsListForReading;
			var rows = new List<int>();
			for (var i = 0; i < conditions.Length; i++)
			{
				if (conditions[i].NonOngoing != 0)
					rows.Add(i);
			}
			if (rows.Count == 0)
				return;
			rows.Sort((a, b) => conditions[b].NonOngoing.CompareTo(conditions[a].NonOngoing));
			sb.AppendLine("[YaOpt-Probe] CONDITIONS THAT ENDED A JOB (non-Ongoing results, exact count):");
			for (var i = 0; i < rows.Count && i < 10; i++)
			{
				var index = rows[i];
				var def = index / ConditionStride;
				var slot = index % ConditionStride;
				var isToil = slot >= ConditionToilBase;
				var displaySlot = isToil ? slot - ConditionToilBase : slot;
				var label = "?";
				if (_conditionNames != null)
					_conditionNames.TryGetValue(index, out label);
				sb.AppendLine("[YaOpt-Probe]   " +
					(def < all.Count ? all[def].defName : "index" + def).PadRight(34) + " " +
					(isToil ? "toil" : "glob") + " " + displaySlot.ToString().PadLeft(3) + "  " +
					conditions[index].NonOngoing.ToString().PadLeft(6) + " ends  " + label);
			}
		}

		// The delta distribution DriverTickInterval sees. A cadence may scale a linear job's progress
		// by delta instead of running every tick; that is only safe when the delta shape here matches
		// the interval the job was written against.
		private static void AppendIntervalDeltas(StringBuilder sb)
		{
			var buckets = _intervalDeltaBuckets;
			if (buckets == null)
				return;
			var total = 0L;
			for (var i = 0; i < buckets.Length; i++)
				total += buckets[i];
			if (total == 0)
				return;

			var parts = new StringBuilder();
			for (var i = 0; i < buckets.Length; i++)
			{
				if (buckets[i] == 0)
					continue;
				if (parts.Length > 0)
					parts.Append(", ");
				parts.Append(_intervalDeltaLabels[i]).Append('=').Append(buckets[i]);
			}
			sb.AppendLine("[YaOpt-Probe] INTERVAL DELTA (" + total + " calls): " + parts);

			var table = _threadIntervalDeltas;
			if (table == null)
				return;
			var all = DefDatabase<JobDef>.AllDefsListForReading;
			var rows = new List<int>();
			for (var i = 0; i < table.Length; i++)
			{
				if (table[i].Calls != 0)
					rows.Add(i);
			}
			if (rows.Count == 0)
				return;
			rows.Sort((a, b) => table[b].Calls.CompareTo(table[a].Calls));
			sb.AppendLine("[YaOpt-Probe]   " + "job def".PadRight(34) + "   calls   avg-delta  with-action");
			for (var i = 0; i < rows.Count && i < 8; i++)
			{
				var row = table[rows[i]];
				var name = rows[i] < all.Count ? all[rows[i]].defName : "index" + rows[i];
				var avg = row.Calls > 0 ? row.DeltaSum / (double)row.Calls : 0.0;
				sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(34) + " " +
					row.Calls.ToString().PadLeft(7) + " " + avg.ToString("F1").PadLeft(10) + " " +
					(row.Calls > 0 ? (row.WithAction * 100.0 / row.Calls).ToString("F0") : "0")
					.PadLeft(9) + "%");
			}
		}

		// The adaptive-demotion input. A def that produced an error recovery while its conditions
		// were being skipped is the case that must fall back to K=1, and this is where the probe
		// counts it. DuringCondition is 0 until the scheduler exists; the column is here so the
		// capture that tunes the scheduler can already show the baseline rate.
		private static void AppendErrorRecovers(StringBuilder sb)
		{
			var table = _threadErrors;
			if (table == null)
				return;
			var all = DefDatabase<JobDef>.AllDefsListForReading;
			var rows = new List<int>();
			var total = 0L;
			var during = 0L;
			for (var i = 0; i < table.Length; i++)
			{
				if (table[i].Total == 0)
					continue;
				rows.Add(i);
				total += table[i].Total;
				during += table[i].DuringCondition;
			}
			if (rows.Count == 0)
				return;
			rows.Sort((a, b) => table[b].Total.CompareTo(table[a].Total));
			sb.AppendLine("[YaOpt-Probe] ERROR RECOVER (" + total + " total, " + during +
				" during a condition check):");
			for (var i = 0; i < rows.Count && i < 8; i++)
			{
				var row = table[rows[i]];
				var name = rows[i] < all.Count ? all[rows[i]].defName : "index" + rows[i];
				sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(34) + " " + row.Total.ToString().PadLeft(6) +
					" total  " + row.DuringCondition.ToString().PadLeft(6) + " during condition");
			}
		}

		// A per-pawn leaderboard. Averages hide the single pawn that holds a heavy toil; this does
		// not. Ticks is driver inclusive time, so it includes that pawn's end checks and advances.
		private static void AppendPawns(StringBuilder sb, double frameMs)
		{
			var pawns = _threadPawns;
			if (pawns == null || pawns.Count == 0)
				return;
			var rows = new List<KeyValuePair<Pawn, PawnCost>>(pawns);
			rows.Sort((a, b) => b.Value.Ticks.CompareTo(a.Value.Ticks));
			var all = DefDatabase<JobDef>.AllDefsListForReading;
			sb.AppendLine("[YaOpt-Probe] TOP PAWNS (driver inclusive, top 8):");
			for (var i = 0; i < rows.Count && i < 8; i++)
			{
				var pawn = rows[i].Key;
				var cost = rows[i].Value;
				var label = pawn == null || pawn.Destroyed ? "(gone)" : pawn.LabelShort;
				var job = cost.JobDefIndex >= 0 && cost.JobDefIndex < all.Count
					? all[cost.JobDefIndex].defName
					: "-";
				var ms = cost.Ticks / _perMs;
				sb.AppendLine("[YaOpt-Probe]   " + label.PadRight(22) + " " + ms.ToString("F2").PadLeft(8) +
					" ms  " + (frameMs > 0 ? (ms / frameMs * 100.0).ToString("F1").PadLeft(5) : "  0.0") +
					"%  " + cost.Calls + " ticks  " + Us(cost.Ticks, cost.Calls) + " us/tick  " + job);
			}
		}

		private static string Ms(long ticks)
		{
			return (ticks / _perMs).ToString("F2");
		}
		private static string Us(long ticks, long calls)
		{
			return calls > 0 ? (ticks / _perMs * 1000.0 / calls).ToString("F1") : "0";
		}
	}

	// Advances the aggregate window and accumulates total frame time, so every root bucket can be
	// reported as a share of the tick instead of a number without a denominator. DoSingleTick is
	// the game's single global tick entry point, so the window advances only while the simulation
	// actually runs.
	[HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
	internal static class Probe_TickWindow
	{
		static void Prefix(out long __state)
		{
			__state = Stopwatch.GetTimestamp();
			// A prefix that returns false skips this one too, so guard the close below on state.
			if (__state != 0)
				AiTickProbe.EnterTick();
		}

		static void Postfix(long __state)
		{
			if (__state == 0)
				return;
			AiTickProbe.ExitTick(__state);
		}
	}

	// Root decision inclusive time. The residual against JobGiverWork is the cost of the rest of the
	// think tree (conditionals, need givers, priority sorting).
	[HarmonyPatch(typeof(Pawn_JobTracker), "DetermineNextJob")]
	internal static class Probe_DetermineNextJob
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.ThinkDecision);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			AiTickProbe.End(AiProbeBucket.ThinkDecision, __state);
		}
	}

	// ThinkNode_PrioritySorter is intentionally not probed here. The snapshot patch owns that method
	// and short-circuits it with a false prefix; stacking a second stateful patch on the same method
	// risks unbalanced frames. sorter cost stays visible in ResidualThink instead.

	[HarmonyPatch(typeof(JobGiver_Work), nameof(JobGiver_Work.TryIssueJobPackage))]
	internal static class Probe_JobGiverWork
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			AiTickProbe.End(AiProbeBucket.JobGiverWork, __state);
		}
	}

	// Patching the base slot and every declared override: most expensive givers (Repair, CleanFilth,
	// DoBill subclasses) override these methods, so a base-only patch would miss them entirely.
	[HarmonyPatch]
	internal static class Probe_WorkGiverMethods
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			var names = new[]
			{
				nameof(WorkGiver.ShouldSkip),
				nameof(WorkGiver.NonScanJob),
				nameof(WorkGiver_Scanner.HasJobOnThing),
				nameof(WorkGiver_Scanner.JobOnThing),
				nameof(WorkGiver_Scanner.HasJobOnCell),
				nameof(WorkGiver_Scanner.JobOnCell)
			};
			yield return AccessTools.Method(typeof(WorkGiver), names[0]);
			yield return AccessTools.Method(typeof(WorkGiver), names[1]);
			for (var i = 2; i < names.Length; i++)
				yield return AccessTools.Method(typeof(WorkGiver_Scanner), names[i]);

			foreach (var type in typeof(WorkGiver).AllSubclasses())
			{
				for (var i = 0; i < names.Length; i++)
				{
					var method = AccessTools.DeclaredMethod(type, names[i]);
					if (method != null && method.DeclaringType == type)
						yield return method;
				}
			}
		}

		static void Prefix(object __instance, MethodBase __originalMethod, out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
			var giver = __instance as WorkGiver;
			AiTickProbe.EnterGiver(ref __state, giver?.def != null ? giver.def.index : -1);
		}

		static void Postfix(object __instance, MethodBase __originalMethod, AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			var name = __originalMethod?.Name;
			AiProbeBucket bucket;
			if (name == nameof(WorkGiver.ShouldSkip))
				bucket = AiProbeBucket.GiverGate;
			else if (name == nameof(WorkGiver.NonScanJob))
				bucket = AiProbeBucket.NonScan;
			else if (name == nameof(WorkGiver_Scanner.HasJobOnThing))
				bucket = AiProbeBucket.ThingCheck;
			else if (name == nameof(WorkGiver_Scanner.JobOnThing))
				bucket = AiProbeBucket.ThingJob;
			else if (name == nameof(WorkGiver_Scanner.HasJobOnCell))
				bucket = AiProbeBucket.CellCheck;
			else
				bucket = AiProbeBucket.CellJob;

			AiTickProbe.End(bucket, __state);
			// Entry frames count the thing/cell decision once; ShouldSkip and the job producers are
			// inner steps of the same decision and would inflate the count.
			var entry = bucket == AiProbeBucket.ThingCheck || bucket == AiProbeBucket.CellCheck ||
				bucket == AiProbeBucket.NonScan;
			var offer = bucket == AiProbeBucket.ThingJob || bucket == AiProbeBucket.CellJob ||
				bucket == AiProbeBucket.NonScan;
			AiTickProbe.RecordGiver(__state.GiverIndex, AiTickProbe.LastSelf(), entry, offer);
		}
	}

	[HarmonyPatch(typeof(GenClosest), nameof(GenClosest.ClosestThingReachable))]
	internal static class Probe_ClosestThingReachable
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.EnterSearch();
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state, ThingRequest thingReq)
		{
			// A prefix installed ahead of ours that returns false skips our prefix but still runs
			// this postfix, which then receives the default frame. Decrementing the search depth
			// there would corrupt an enclosing search, so the guard has to come first.
			if (!AiTickProbe.IsOpen(__state))
				return;
			var inclusive = AiTickProbe.End(AiProbeBucket.ClosestSearch, __state);
			// SavedGiver is the giver that was innermost when the search started, so a search issued
			// from inside a validator is charged to that validator's giver, not to the caller.
			// SearchGiver adds the case this used to miss: a search issued from JobGiver_Work's own
			// loop, whose giver is only known from the validator the search itself runs.
			var giver = AiTickProbe.SearchGiver(__state.SavedGiver);
			AiTickProbe.ExitSearch();
			AiTickProbe.RecordGiverSearch(giver, inclusive);
			// A negative giver means the search came from a think node, a toil or a mod, not
			// from a work scan. Grouping by request group says which target it was hunting for.
			AiTickProbe.RecordSearchGroup(thingReq.group, AiTickProbe.LastSelf(), giver < 0);
			if (giver < 0)
				AiTickProbe.RecordSearchCaller();
		}
	}

	// Called once per work giver per scan, before ShouldSkip and before any candidate is touched.
	// This is the "am I allowed to do this at all" charge, 70-odd times per scan, and it was the
	// largest unprobed part of JobGiverWork self time.
	[HarmonyPatch(typeof(JobGiver_Work), "PawnCanUseWorkGiver")]
	internal static class Probe_PawnCanUseWorkGiver
	{
		static void Prefix(WorkGiver giver, out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
			AiTickProbe.EnterGiver(ref __state, giver?.def != null ? giver.def.index : -1);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.GiverUsable, __state);
			AiTickProbe.RecordGiver(__state.GiverIndex, AiTickProbe.LastSelf(), false, false);
		}
	}

	// The constant think tree runs on the interval tick, so it is a separate root: folding it into
	// DetermineNextJob would make the decision side look cheaper than it is.
	[HarmonyPatch(typeof(Pawn_JobTracker), "DetermineNextConstantThinkTreeJob")]
	internal static class Probe_DetermineNextConstantThinkTreeJob
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.ThinkConstant);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			AiTickProbe.End(AiProbeBucket.ThinkConstant, __state);
		}
	}

	// "Is there something better to do" while the pawn is already busy. On a sleeping pawn this is
	// the only decision-side cost it pays.
	[HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.CheckForJobOverride))]
	internal static class Probe_CheckForJobOverride
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.ThinkOverride);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			AiTickProbe.End(AiProbeBucket.ThinkOverride, __state);
		}
	}

	// Candidate enumeration. Often a lazy iterator, in which case this measures construction only
	// and the filtering is charged to the giver's own frame -- see the header.
	[HarmonyPatch]
	internal static class Probe_CandidateEnum
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			var names = new[]
			{
				nameof(WorkGiver_Scanner.PotentialWorkThingsGlobal),
				nameof(WorkGiver_Scanner.PotentialWorkCellsGlobal)
			};
			for (var i = 0; i < names.Length; i++)
				yield return AccessTools.Method(typeof(WorkGiver_Scanner), names[i]);

			foreach (var type in typeof(WorkGiver_Scanner).AllSubclasses())
			{
				for (var i = 0; i < names.Length; i++)
				{
					var method = AccessTools.DeclaredMethod(type, names[i]);
					if (method != null && method.DeclaringType == type)
						yield return method;
				}
			}
		}

		// The caller is JobGiver_Work, so SavedGiver is JobGiver_Work for every enumeration and
		// every scanner row showed 0.00. The instance is the scanner whose list is being built, so
		// the frame has to open as that giver.
		static void Prefix(WorkGiver_Scanner __instance, out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
			AiTickProbe.EnterGiver(ref __state, __instance?.def != null ? __instance.def.index : -1);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			var inclusive = AiTickProbe.End(AiProbeBucket.CandidateEnum, __state);
			AiTickProbe.RecordGiverEnum(__state.GiverIndex, inclusive);
		}
	}

	[HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob))]
	internal static class Probe_StartJob
	{
		static void Prefix(Job newJob, out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.StartJob);
			__state.JobDefIndex = AiTickProbe.DefIndex(newJob);
			__state.ShortWait = AiTickProbe.IsShortWait(newJob);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			var inclusive = AiTickProbe.End(AiProbeBucket.StartJob, __state);
			AiTickProbe.RecordStart(__state.JobDefIndex, inclusive);
			if (__state.ShortWait)
				AiTickProbe.RecordShortWaitStart(inclusive);
		}

		// JobDriver.TryMakePreToilReservations is abstract in 1.7 (243 overrides), so patching the
		// base method is impossible: Harmony tries to build a body for an abstract slot and the CLR
		// rejects it with InvalidProgramException. Bracket the single StartJob call site instead.
		//
		// Begin is a void static call inserted before the callvirt: it leaves the receiver and the
		// bool argument untouched. End runs after the callvirt and pushes nothing, so the returned
		// bool stays on the stack for the branch that consumes it. Labels move with the frame so a
		// branch to either instruction still opens/closes it; exception blocks stay where they are.
		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var list = new List<CodeInstruction>(instructions);
			var target = AccessTools.Method(typeof(JobDriver),
				nameof(JobDriver.TryMakePreToilReservations), new[] { typeof(bool) });
			var begin = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.BeginReservations));
			var end = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.EndReservations));
			if (target == null || begin == null || end == null)
				return list;

			var at = -1;
			for (var i = 0; i < list.Count; i++)
			{
				if (list[i].opcode != OpCodes.Callvirt || !Equals(list[i].operand, target))
					continue;
				if (at >= 0)
				{
					// More than one call site means the shape changed; measuring one of them and
					// pretending it is the whole reservation cost would be a silently wrong row.
					AiTickProbe.WarnUnmatched("Pawn_JobTracker.StartJob (multiple reservation calls)");
					return list;
				}
				at = i;
			}
			if (at < 0)
			{
				AiTickProbe.WarnUnmatched("Pawn_JobTracker.StartJob (no TryMakePreToilReservations call)");
				return list;
			}

			var beginIns = new CodeInstruction(OpCodes.Call, begin);
			beginIns.labels.AddRange(list[at].labels);
			list[at].labels.Clear();

			var endIns = new CodeInstruction(OpCodes.Call, end);
			if (at + 1 < list.Count)
			{
				endIns.labels.AddRange(list[at + 1].labels);
				list[at + 1].labels.Clear();
			}

			list.Insert(at, beginIns);
			list.Insert(at + 2, endIns);
			return list;
		}
	}

	// StartJob is the one number that "pool the driver, it costs 15 us" was based on, and it is a
	// sum of four unrelated things: tearing down the previous job, constructing the driver by
	// reflection, enumerating MakeNewToils into closures, and reserving the targets. Pooling only
	// removes the middle two, and only when the def is a known vanilla driver. These two frames and
	// the reservation frame in Probe_StartJob split the total so the decision is made on the part
	// that is actually addressable.
	[HarmonyPatch(typeof(Job), nameof(Job.MakeDriver))]
	internal static class Probe_MakeDriver
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.MakeDriver, __state);
		}
	}

	[HarmonyPatch(typeof(JobDriver), "SetupToils")]
	internal static class Probe_SetupToils
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.SetupToils, __state);
		}
	}

	// Counting the entry point a guard would actually sit on. JobTrackerTick runs for every spawned
	// pawn, driver or not, so a guard there pays for pawns that have nothing to skip; the two
	// counters give the ratio the cost has to be multiplied by.
	[HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.JobTrackerTick))]
	internal static class Probe_JobTrackerTick
	{
		static void Prefix(Pawn_JobTracker __instance)
		{
			AiTickProbe.RecordJobTrackerTick(__instance.curDriver != null);
		}
	}

	// DriverTick is the per-pawn per-tick entry point: one call for every spawned pawn on every
	// tick, whether or not the pawn is doing anything useful. Bounded by pawn count, not by job
	// activity, so it is the first number to look at when the AI share of a tick surprises you.
	[HarmonyPatch(typeof(JobDriver), nameof(JobDriver.DriverTick))]
	internal static class Probe_DriverTick
	{
		static void Prefix(JobDriver __instance, out AiTickProbe.Frame __state)
		{
			// Classify before the frame opens. ClassifyToil and ClassifySkip both read CurToil,
			// which is a 211-byte getter that CoreCLR never inlines; running them after Begin
			// charged that work to the driver and inflated every per-tick number in the dump by
			// roughly the cost of the very thing the probe was measuring.
			var defIndex = AiTickProbe.DefIndex(__instance.job);
			var shape = AiTickProbe.ClassifyToil(__instance);
			var skip = AiTickProbe.ClassifySkip(__instance);
			var toilIndex = AiTickProbe.ToilIndexOf(__instance);
			// The v3 shadow reads the toil age and the deadline, both still untouched at prefix time.
			var tick = AiTickProbe.ClassifyTick(__instance);
			AiTickProbe.ResetTickEndCheck();

			AiTickProbe.Begin(out __state, AiProbeBucket.DriverTick);
			__state.JobDefIndex = defIndex;
			AiTickProbe.SetDriverJob(defIndex);
			__state.Shape = shape;
			__state.Skip = skip;
			__state.ToilIndex = toilIndex;
			__state.Tick = tick;
		}

		static void Postfix(JobDriver __instance, AiTickProbe.Frame __state)
		{
			// DriverTick carries a skipping prefix from other mods; when it fires our prefix never ran.
			if (!AiTickProbe.IsOpen(__state))
				return;
			var inclusive = AiTickProbe.End(AiProbeBucket.DriverTick, __state);
			var self = AiTickProbe.LastSelf();
			AiTickProbe.RecordDriverExclusive(self);
			AiTickProbe.RecordShape(__state.Shape, self);
			AiTickProbe.RecordDriverType(__instance, __state.Skip, self, __state.Tick.Skippable, inclusive);
			AiTickProbe.RecordMode(__state.Tick.Mode, __state.Tick, inclusive, AiTickProbe.TickEndCheck());
			AiTickProbe.RecordJob(__state.JobDefIndex, inclusive, self, __state.ToilIndex);
			AiTickProbe.RecordPawn(__instance.pawn, __state.JobDefIndex, inclusive);
		}
	}

	// The delta-compressed driver tick. Kept as a sibling root rather than nested inside DriverTick
	// so a hot interval action cannot hide inside the per-tick numbers.
	[HarmonyPatch(typeof(JobDriver), nameof(JobDriver.DriverTickInterval))]
	internal static class Probe_DriverTickInterval
	{
		static void Prefix(JobDriver __instance, int delta, out AiTickProbe.Frame __state)
		{
			// Same ordering rule as DriverTick: read the def before the frame opens.
			var defIndex = AiTickProbe.DefIndex(__instance.job);
			var toil = __instance.CurToil;
			var hasAction = toil != null && (toil.tickIntervalAction != null ||
				(toil.preTickIntervalActions != null && toil.preTickIntervalActions.Count > 0));
			AiTickProbe.Begin(out __state, AiProbeBucket.DriverTickInterval);
			__state.JobDefIndex = defIndex;
			__state.IntervalDelta = delta;
			__state.IntervalAction = hasAction;
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			var inclusive = AiTickProbe.End(AiProbeBucket.DriverTickInterval, __state);
			AiTickProbe.RecordInterval(__state.JobDefIndex, inclusive);
			AiTickProbe.RecordIntervalDelta(__state.JobDefIndex, __state.IntervalDelta, __state.IntervalAction);
		}
	}

	// OperateScanner's tickAction is three lines and yet one pawn held a whole window at 26 us per
	// tick in some windows and 2 us in others, with DriverTick max still under 130 us: the cost is
	// spread over every tick, not one spike. `Used` is the only non-trivial call in that action, so
	// measuring it turns "OperateScanner is expensive" into "this part of it is".
	[HarmonyPatch(typeof(CompScanner), nameof(CompScanner.Used))]
	internal static class Probe_ScannerUsed
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.CompScannerUsed, __state);
		}
	}

	// Toils_LayDown.LayDown's tickAction is the whole body of a sleeping pawn's driver tick. Splitting
	// it into its three calls says whether the 3.0 us/tick that LayDown measured is the bed effects,
	// the sleep/wake judgement, or neither (in which case it is the toil's preTickActions or a mod).
	[HarmonyPatch(typeof(Toils_LayDown), "ApplyBedRelatedEffects")]
	internal static class Probe_BedRelatedEffects
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.BedRelatedEffects, __state);
		}
	}

	[HarmonyPatch(typeof(RestUtility), nameof(RestUtility.ShouldWakeUp))]
	internal static class Probe_ShouldWakeUp
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.RestShouldWakeUp, __state);
		}
	}

	[HarmonyPatch(typeof(RestUtility), nameof(RestUtility.CanFallAsleep))]
	internal static class Probe_CanFallAsleep
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.RestCanFallAsleep, __state);
		}
	}

	// HarvestDesignated spends 16.3 us per interval action and its vanilla body is two lines:
	// skills.Learn (already probed) and WorkDonePerTick, which is one GetStatValue(PlantWorkSpeed).
	// The stat is not cacheable in vanilla, so every call walks traits, hediffs, precepts, genes and
	// apparel. Probing the helper instead of StatWorker.GetValue keeps this affordable: one call
	// per harvest tick (~1000 per window) versus a stat getter the whole game calls thousands of
	// times per tick.
	[HarmonyPatch(typeof(JobDriver_PlantWork), nameof(JobDriver_PlantWork.WorkDonePerTick))]
	internal static class Probe_PlantWorkDonePerTick
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.PlantWorkSpeed, __state);
		}
	}

	// "Is an enemy near me", 18-24 regions of breadth-first traversal, once per 100 ticks per
	// spawned pawn. It runs from Pawn_MindState, outside every root frame the ledger has, so an
	// optimisation that answers it in O(1) had no measured size. MindStateTickInterval is also the
	// caller that runs for every pawn regardless of state, which is why it is tagged separately.
	[HarmonyPatch(typeof(PawnUtility), nameof(PawnUtility.EnemiesAreNearby))]
	internal static class Probe_EnemiesAreNearby
	{
		static void Prefix()
		{
			AiTickProbe.BeginEnemyScan();
		}

		static void Postfix(Pawn pawn, bool __result)
		{
			AiTickProbe.EndEnemyScan(pawn, __result);
		}
	}

	// Tags the 100-tick refresh so Probe_EnemiesAreNearby can split its own bucket by caller. The
	// method also ticks mental state and inspiration, which is why this is a depth counter around
	// the whole body rather than a name check: the enemy call is the only EnemiesAreNearby inside
	// it, so anything recorded while the counter is open came from here.
	[HarmonyPatch(typeof(Pawn_MindState), nameof(Pawn_MindState.MindStateTickInterval))]
	internal static class Probe_MindStateTick
	{
		static void Prefix()
		{
			AiTickProbe.EnterMindStateTick();
		}

		static void Postfix()
		{
			AiTickProbe.ExitMindStateTick();
		}
	}

	// Every toil that declares an activeSkill pays for this once per tick, and four mods patch
	// SkillRecord.Learn inside it. If the scanner cost is not in Used, it is here.	[HarmonyPatch(typeof(Pawn_SkillTracker), nameof(Pawn_SkillTracker.Learn))]
	internal static class Probe_SkillLearn
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.SkillTrackerLearn, __state);
		}
	}

	// Iterates globalFailConditions and the current toil's endConditions on every tick. Mod-added
	// fail conditions live here, and a condition that scans the map shows up as driver cost even
	// though the driver body is innocent.
	[HarmonyPatch(typeof(JobDriver), "CheckCurrentToilEndOrFail")]
	internal static class Probe_ToilEndCheck
	{
		static void Prefix(JobDriver __instance, out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
			var def = __instance.job?.def;
			__state.JobDefIndex = def != null ? def.index : -1;
			AiTickProbe.ConditionDetailEnter(__state.JobDefIndex);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			// Unconditional: a condition that threw between Start and End must not leave a start
			// value behind for the next window to charge against.
			AiTickProbe.ConditionDetailLeave();
			if (!AiTickProbe.IsOpen(__state))
				return;
			var inclusive = AiTickProbe.End(AiProbeBucket.DriverEndCheck, __state);
			AiTickProbe.AddTickEndCheck(inclusive);
			AiTickProbe.RecordJobEndCheck(__state.JobDefIndex, inclusive);
		}

		// Brackets every fail-condition delegate, so the dump can split the end check into its
		// conditions and the framework around them. The shape is fixed by the compiler:
		//
		//   ldloc <i>                                  loop index
		//   callvirt List<Func<JobCondition>>::get_Item(int32)
		//   callvirt Func<JobCondition>::Invoke()
		//   stloc <condition>
		//
		// Only seven instructions are added per site. `dup` copies the loop index that get_Item is
		// about to consume, ConditionStart* consumes the copy, so the stack is unchanged for
		// get_Item. After Invoke the JobCondition is duplicated once for the result recorder and the
		// driver (`ldarg.0`) is pushed for the toil age; the recorder consumes both, leaving the
		// JobCondition for the following stloc. ConditionEnd is a void call. Both loop operands are
		// matched by MethodInfo, never by name.
		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var list = new List<CodeInstruction>(instructions);
			var getItem = AccessTools.Method(typeof(List<Func<JobCondition>>), "get_Item",
				new[] { typeof(int) });
			var invoke = AccessTools.Method(typeof(Func<JobCondition>), "Invoke");
			var globalStart = AccessTools.Method(typeof(AiTickProbe),
				nameof(AiTickProbe.ConditionStartGlobal));
			var toilStart = AccessTools.Method(typeof(AiTickProbe),
				nameof(AiTickProbe.ConditionStartToil));
			var end = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.ConditionEnd));
			var nameCall = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.ConditionName));
			var record = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.RecordConditionResult));
			if (getItem == null || invoke == null || globalStart == null || toilStart == null || end == null ||
				nameCall == null || record == null)
			{
				YaOptMod.Warning("[YaOpt-Probe] Condition detail: Func<JobCondition> members or probe " +
					"entry points were not found; leaving CheckCurrentToilEndOrFail unchanged.");
				return list;
			}

			// Locate every site before mutating anything: a partial match must leave the method as
			// it was, not half-instrumented.
			var sites = new List<int>(2);
			for (var i = 2; i < list.Count; i++)
			{
				if (list[i].opcode != OpCodes.Callvirt || !Equals(list[i].operand, invoke))
					continue;
				if (list[i - 1].opcode != OpCodes.Callvirt || !Equals(list[i - 1].operand, getItem))
					continue;
				if (!IsLdloc(list[i - 2].opcode))
					continue;
				sites.Add(i - 1);
			}

			if (sites.Count == 0)
			{
				YaOptMod.Warning("[YaOpt-Probe] Condition detail: no List<Func<JobCondition>>.get_Item " +
					"site precedes an Invoke in CheckCurrentToilEndOrFail; leaving it unchanged.");
				return list;
			}

			// Back to front, so inserting does not shift a site that is still pending. Vanilla checks
			// globalFailConditions first and the current toil's endConditions second, so site order
			// is the side.
			for (var s = sites.Count - 1; s >= 0; s--)
			{
				var at = sites[s];
				var invokeAt = at + 1;
				var isToil = s > 0;

				// After Invoke: the JobCondition is on the stack and stays there. The recorder gets
				// its own copy via dup, and ldarg.0 supplies the driver so the toil age can be read.
				// Stack: JC -> JC,JC -> JC,JC,driver -> JC (recorder consumes the last two).
				list.Insert(invokeAt + 1, new CodeInstruction(OpCodes.Call, end));
				list.InsertRange(invokeAt + 1, new[]
				{
					new CodeInstruction(OpCodes.Dup),
					new CodeInstruction(OpCodes.Ldarg_0),
					new CodeInstruction(OpCodes.Call, record)
				});

				// Between get_Item and Invoke: duplicate the delegate so it can be named without
				// consuming it. The stack goes Func -> Func,Func -> Func, so Invoke still sees one
				// and the verifier is happy. Labels on Invoke move to the dup, which is now the
				// first instruction of that position.
				var dupFunc = new CodeInstruction(OpCodes.Dup);
				dupFunc.labels.AddRange(list[invokeAt].labels);
				dupFunc.blocks.AddRange(list[invokeAt].blocks);
				list[invokeAt].labels.Clear();
				list[invokeAt].blocks.Clear();
				list.Insert(invokeAt, new CodeInstruction(OpCodes.Call, nameCall));
				list.Insert(invokeAt, dupFunc);

				// Before get_Item: duplicate the index, record the slot and the start timestamp.
				// `dup` inherits the labels and exception blocks, because it becomes the first
				// instruction of whatever previously started at get_Item.
				var startCall = new CodeInstruction(OpCodes.Call, isToil ? toilStart : globalStart);
				var dup = new CodeInstruction(OpCodes.Dup);
				dup.labels.AddRange(list[at].labels);
				dup.blocks.AddRange(list[at].blocks);
				list[at].labels.Clear();
				list[at].blocks.Clear();
				list.Insert(at, startCall);
				list.Insert(at, dup);
			}

			return list;
		}

		private static bool IsLdloc(OpCode op)
		{
			return op == OpCodes.Ldloc || op == OpCodes.Ldloc_S || op == OpCodes.Ldloc_0 ||
				op == OpCodes.Ldloc_1 || op == OpCodes.Ldloc_2 || op == OpCodes.Ldloc_3;
		}
	}

	// Toil transitions: cleanup, preInitActions, initAction and the recursion into an instantly
	// completing toil. Instant-toil cascades all land in this one frame, which is why the per-call
	// number matters more than the count.
	[HarmonyPatch(typeof(JobDriver), "TryActuallyStartNextToil")]
	internal static class Probe_ToilAdvance
	{
		// The def is read before the transition. A cascade that ends the job inside this frame is
		// still charged to the job that was running, which is the one whose initAction ran.
		static void Prefix(JobDriver __instance, out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state);
			var def = __instance.job?.def;
			__state.JobDefIndex = def != null ? def.index : -1;
			__state.ShortWait = AiTickProbe.IsShortWait(__instance.job);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			var inclusive = AiTickProbe.End(AiProbeBucket.DriverToilAdvance, __state);
			AiTickProbe.RecordJobToilAdvance(__state.JobDefIndex, inclusive);
			if (__state.ShortWait)
				AiTickProbe.RecordShortWaitAdvance(inclusive);
		}
	}

	// The think tree above JobGiver_Work. Every concrete override of TryIssueJobPackage is patched
	// and named by its runtime type, because a mod giver inherits ThinkNode_JobGiver without
	// overriding it: the declaring method would print the base class and hide the mod.
	[HarmonyPatch]
	internal static class Probe_ThinkNodes
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			return AiTickProbe.NodeMethods("TryIssueJobPackage");
		}

		static void Prefix(ThinkNode __instance, out AiTickProbe.Frame __state)
		{
			AiTickProbe.BeginNode(out __state, __instance.GetType(), AiProbeBucket.ThinkNode);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.EndNode(AiProbeBucket.ThinkNode, __state);
		}
	}

	// Priority is a separate pass: ThinkNode_PrioritySorter calls GetPriority on every child before
	// any of them runs. A getter that scans the map costs nothing in TryIssueJobPackage and
	// everything here, which is why it needs its own rows.
	[HarmonyPatch]
	internal static class Probe_ThinkPriorities
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			return AiTickProbe.NodeMethods("GetPriority");
		}

		static void Prefix(ThinkNode __instance, out AiTickProbe.Frame __state)
		{
			AiTickProbe.BeginNode(out __state, __instance.GetType(), AiProbeBucket.ThinkPriority);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.EndNode(AiProbeBucket.ThinkPriority, __state);
		}
	}

	// Job teardown. StartJob was measured from the beginning; the chain that mirrors it was not.
	// EndCurrentJob reads the def before cleanup so a job that ends and immediately starts another
	// is still charged to the one being torn down.
	[HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob))]
	internal static class Probe_EndCurrentJob
	{
		static void Prefix(Pawn_JobTracker __instance, out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.JobEnd);
			__state.JobDefIndex = AiTickProbe.DefIndex(__instance.curJob);
			__state.ShortWait = AiTickProbe.IsShortWait(__instance.curJob);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			var inclusive = AiTickProbe.End(AiProbeBucket.JobEnd, __state);
			AiTickProbe.RecordJobEnd(__state.JobDefIndex, inclusive, AiTickProbe.LastSelf());
			if (__state.ShortWait)
				AiTickProbe.RecordShortWaitEnd(AiTickProbe.LastSelf());
		}
	}

	// Inside EndCurrentJob: lord notification, reservation release, driver cleanup, stance cancel,
	// carried-thing drop. Nested under JobEnd, so its self is the part EndCurrentJob does not do
	// itself and its inclusive is what the driver's own Cleanup costs.
	[HarmonyPatch(typeof(Pawn_JobTracker), "CleanupCurrentJob")]
	internal static class Probe_CleanupCurrentJob
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.JobCleanup);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.JobCleanup, __state);
		}
	}

	// JobDriver.Cleanup is virtual. Only the base body is patched, so a subclass that overrides it
	// without calling base is not measured here -- treat the number as a lower bound.
	[HarmonyPatch(typeof(JobDriver), nameof(JobDriver.Cleanup))]
	internal static class Probe_DriverCleanup
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.DriverCleanup);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.DriverCleanup, __state);
		}
	}

	// DriverTick's body is a straight line: preTickActions, tickAction, mote. Neither the first nor
	// the second has a frame, so both were folded into DriverSelf and a mod's AddPreTickAction was
	// indistinguishable from a vanilla tickAction. The two call sites differ only in the field that
	// supplied the delegate, so the transpiler classifies each callvirt Action::Invoke by walking
	// back to the nearest Toil field. A site that cannot be classified is left untouched, and a
	// method that matches nothing at all is returned unchanged.
	[HarmonyPatch(typeof(JobDriver), nameof(JobDriver.DriverTick))]
	internal static class Probe_DriverTickBody
	{
		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var list = new List<CodeInstruction>(instructions);
			var beginPre = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.BeginPreTick));
			var endPre = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.EndPreTick));
			var beginTick = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.BeginTickAction));
			var endTick = AccessTools.Method(typeof(AiTickProbe), nameof(AiTickProbe.EndTickAction));
			if (beginPre == null || endPre == null || beginTick == null || endTick == null)
				return list;

			var result = new List<CodeInstruction>(list.Count + 4);
			var matched = 0;
			for (var i = 0; i < list.Count; i++)
			{
				var ins = list[i];
				var kind = IsActionInvoke(ins) ? ClassifyInvoke(list, i) : 0;
				if (kind == 1)
					result.Add(new CodeInstruction(OpCodes.Call, beginPre));
				else if (kind == 2)
					result.Add(new CodeInstruction(OpCodes.Call, beginTick));
				if (kind != 0)
					matched++;
				result.Add(ins);
				if (kind == 1)
					result.Add(new CodeInstruction(OpCodes.Call, endPre));
				else if (kind == 2)
					result.Add(new CodeInstruction(OpCodes.Call, endTick));
			}
			// No anchor means the body is not the shape this probe understands. Keep vanilla and say
			// so, instead of inserting a begin without an end.
			if (matched == 0)
			{
				AiTickProbe.WarnUnmatched("JobDriver.DriverTick");
				return list;
			}
			return result;
		}

		private static bool IsActionInvoke(CodeInstruction ins)
		{
			return ins.opcode == OpCodes.Callvirt && ins.operand is MethodInfo method &&
				method.DeclaringType == typeof(Action) && method.Name == "Invoke";
		}

		// 1 = preTickActions, 2 = tickAction, 0 = unknown. Walking back stops at a branch because
		// the field and the call then belong to different basic blocks.
		private static int ClassifyInvoke(List<CodeInstruction> list, int index)
		{
			var floor = index - 24;
			if (floor < 0)
				floor = 0;
			for (var i = index - 1; i >= floor; i--)
			{
				var ins = list[i];
				if (ins.opcode == OpCodes.Ldfld && ins.operand is FieldInfo field &&
					field.DeclaringType == typeof(Toil))
				{
					if (field.Name == "preTickActions")
						return 1;
					if (field.Name == "tickAction")
						return 2;
					return 0;
				}
				var flow = ins.opcode.FlowControl;
				if (flow == FlowControl.Branch || flow == FlowControl.Cond_Branch)
					return 0;
			}
			return 0;
		}
	}

	// The wait interval action. BestAttackTarget was the only part this probe could see, and it
	// turned out to be 1.1% of all searches: the 3.9 us per call must be the nine-cell fire scan
	// and the faction query, not the target search.
	[HarmonyPatch(typeof(JobDriver_Wait), "CheckForAutoAttack")]
	internal static class Probe_WaitAutoAttack
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.WaitAutoAttack);
		}

		static void Postfix(JobDriver_Wait __instance, AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.WaitAutoAttack, __state);
			// A hostile-presence shortcut can only answer this scan for player-faction pawns, so
			// the split decides how much of the bucket a shortcut could ever reach. Without it the
			// size depends on how many wild animals happen to be wandering that window.
			var pawn = __instance?.pawn;
			AiTickProbe.RecordWaitAutoAttack(pawn != null && pawn.Faction == Faction.OfPlayer,
				AiTickProbe.LastSelf());
		}
	}

	// The faction target query CheckForAutoAttack runs every time. Nested under WaitAutoAttack, so
	// it splits that bucket instead of adding to it.
	[HarmonyPatch(typeof(AttackTargetsCache), nameof(AttackTargetsCache.TargetsHostileToFaction))]
	internal static class Probe_HostileTargetQuery
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.HostileTargetQuery);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.HostileTargetQuery, __state);
		}
	}

	// Vanilla's catch-all for a driver that threw. Every DriverTick, condition, toil advance and
	// setup path funnels through here, so a per-def count is the baseline the adaptive K=1 demotion
	// is measured against. The concrete driver is passed by the vanilla callers that have one; the
	// pawn's current job is the fallback.
	[HarmonyPatch(typeof(JobUtility), nameof(JobUtility.TryStartErrorRecoverJob))]
	internal static class Probe_ErrorRecover
	{
		static void Prefix(Pawn pawn, JobDriver concreteDriver)
		{
			AiTickProbe.RecordErrorRecover(concreteDriver, pawn);
		}
	}
}
#endif
