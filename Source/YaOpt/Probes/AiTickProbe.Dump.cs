﻿#if YAOPT_AI_PROBE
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
	internal static partial class AiTickProbe
	{
		public static void Reset()
		{
			// Before the buckets == null early return: a pather-only run still has its own ledger.
			ResetPather();
			DriverConditionCadence.ResetProbe();
			LayDownSleepGate.ResetProbe();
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
			_inlineProbeDepth = 0;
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
				buckets[i].InclusiveMax = 0;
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
			var toilCleanup = _threadToilCleanup;
			if (toilCleanup != null)
				Array.Clear(toilCleanup, 0, toilCleanup.Length);
			var toilPreInit = _threadToilPreInit;
			if (toilPreInit != null)
				Array.Clear(toilPreInit, 0, toilPreInit.Length);
			var toilInit = _threadToilInit;
			if (toilInit != null)
				Array.Clear(toilInit, 0, toilInit.Length);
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
			var tickActions = _threadTickActions;
			if (tickActions != null)
				Array.Clear(tickActions, 0, tickActions.Length);
			var motes = _threadMotes;
			if (motes != null)
				Array.Clear(motes, 0, motes.Length);
			// Delegate rows keep their slot in the global name registry, only the counters restart.
			var delegates = _threadDelegateBodies;
			if (delegates != null)
				Array.Clear(delegates, 0, delegates.Length);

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
			ResetMaintainPosture();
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
				var pather = buckets[(int)AiProbeBucket.PatherTick];
				if (think.Calls == 0 && driver.Calls == 0 && pather.Calls == 0)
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
				// One line, so an A/B round can prove which switches were in force without the
				// settings file. The MoveSpeedStatCache prefix is kept verbatim because probe_agg.py
				// keys on it; everything after it is new.
				var settings = YaOptGlobal.Settings;
				sb.AppendLine("[YaOpt-Probe] CONFIG: OptMoveSpeedStatCache=" +
					(settings?.OptMoveSpeedStatCache?.Enabled == true ? "on" : "off") +
					" | WaitAutoAttack=" + Flag(settings?.OptWaitAutoAttackShortCircuit) +
					" EnemyPresence=" + Flag(settings?.OptEnemyPresenceShortCircuit) +
					" SkipMaintainPosture=" + Flag(settings?.OptSkipMaintainPosture) +
					" MaintainPostureAnyFaction=" + Flag(settings?.OptMaintainPostureAnyFaction) +
					" ClosestValidatorFirst=" + Flag(settings?.OptClosestValidatorFirst) +
					" ClosestEarlyOutIterator=" + Flag(settings?.OptClosestEarlyOutIteratorCheck) +
					" CondCadence=" + Flag(settings?.OptDriverConditionCadence) +
					" LyingPather=" + Flag(settings?.OptLyingPatherSkip) +
					" IdlePather=" + Flag(settings?.OptIdlePatherSkip) +
					" BedRestStat=" + Flag(settings?.OptBedRestStatCache) +
					" SleepHediff=" + Flag(settings?.OptSleepHediffCache) +
					" SleepGate=" + Flag(settings?.OptLayDownSleepGate) +
					" MakeDriver=" + Flag(settings?.OptMakeDriverFactory) +
					" WorkSpeedStat=" + Flag(settings?.OptWorkSpeedStatCache));
				sb.AppendLine("[YaOpt-Probe] FRAME: " + Ms(_frameTicks) + " ms = " +
					(frameMs / WindowTicks).ToString("F3") + " ms/tick" +
					" | max " + Ms(_frameMax) + " ms at tick " + _frameMaxAt);
				AppendHitches(sb);
				AppendHeap(sb, frameMs);

				AppendBudget(sb, buckets, frameMs);
				AppendLedger(sb, buckets);
				AppendSearches(sb);
				AppendGlobalSearches(sb, buckets);
				AppendSearchPhases(sb, buckets);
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
				AppendOptimizationEffect(sb, buckets);
				AppendProbeV2(sb, buckets);
				AppendGivers(sb);
				AppendJoy(sb);
				AppendWorkScans(sb);
				AppendJobs(sb, driver);
				AppendJobTable(sb, "TOP END CHECKS", "share of all end check time", _threadEndChecks, 10);
				AppendConditionDetail(sb, buckets[(int)AiProbeBucket.DriverEndCheck]);
				AppendConditionCadence(sb);
				AppendCadenceEffectiveness(sb);
				AppendJobTable(sb, "TOP TOIL ADVANCES", "share of all advance time", _threadToilAdvances, 8);
				AppendToilAdvancePhases(sb, buckets);
				AppendJobTable(sb, "TOIL CLEANUP by job def", "share of cleanup time",
					_threadToilCleanup, 6);
				AppendJobTable(sb, "TOIL PREINIT by job def", "share of preInit time",
					_threadToilPreInit, 6);
				AppendJobTable(sb, "TOIL INIT by job def", "share of initAction time",
					_threadToilInit, 8);
				AppendToilPhaseDelegates(sb, "TOIL PREINIT DELEGATE METHOD", true);
				AppendToilPhaseDelegates(sb, "TOIL INIT DELEGATE METHOD", false);
				AppendToilInitHelpers(sb, buckets);
				AppendIntervalActions(sb);
				AppendIntervalDeltas(sb);
				AppendJobTable(sb, "TOP JOB CONSTRUCTION", "share of all StartJob time",
					_threadStarts, 8);
				AppendJobConstruction(sb, buckets, frameMs);

				AppendJobTable(sb, "TOP PRETICK (mod preTickAction, wall clock)",
					"share of all preTick wall time", _threadPreTicks, 6);
				AppendJobTable(sb, "TOP TICK ACTIONS (tickAction, wall clock)",
					"share of all tickAction wall time", _threadTickActions, 8);
				AppendDelegateBodies(sb);
				AppendJobTable(sb, "TOP MOTE MAINTAIN (job.mote.Maintain, wall clock)",
					"share of all mote wall time", _threadMotes, 6);
				AppendJobEnds(sb);
				AppendErrorRecovers(sb);
				AppendPawns(sb, frameMs);
				AppendPather(sb, buckets, pather, pawnCount);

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

		// Direct evidence that an enabled optimization is both installed and doing work, independent of
		// comparing two windows with different colony states. The sleep gate owns its own counters, so
		// skipped calls are exactly the vanilla RestUtility calls the gate avoided; the helper buckets
		// supply the current us/call to turn those skipped calls into an estimated time saved. The gate
		// check itself is timed under the probe build only and includes the stopwatch read, so the net
		// figure is deliberately conservative.
		private static void AppendOptimizationEffect(StringBuilder sb, Ledger[] buckets)
		{
			var option = YaOptGlobal.Settings?.OptLayDownSleepGate;
			var wakeCalls = LayDownSleepGate.ProbeWakeCalls;
			var wakePassed = LayDownSleepGate.ProbeWakePassed;
			var fallCalls = LayDownSleepGate.ProbeFallCalls;
			var fallPassed = LayDownSleepGate.ProbeFallPassed;
			if (option?.Enabled != true && wakeCalls + fallCalls == 0)
				return;

			var totalCalls = wakeCalls + fallCalls;
			var totalPassed = wakePassed + fallPassed;
			var totalSkipped = totalCalls - totalPassed;
			var wakeBucket = buckets[(int)AiProbeBucket.RestShouldWakeUp];
			var fallBucket = buckets[(int)AiProbeBucket.RestCanFallAsleep];
			sb.AppendLine("[YaOpt-Probe] OPTIMIZATION EFFECT:");
			sb.AppendLine("[YaOpt-Probe]   LayDownSleepGate  option=" +
				(option?.Enabled == true ? "on" : "off") + "  interval=" + LayDownSleepGate.Interval +
				"  calls=" + totalCalls + "  passed=" + totalPassed + " (" +
				Share(totalPassed, totalCalls) + ")  skipped=" + totalSkipped + " (" +
				Share(totalSkipped, totalCalls) + ")");
			if (totalCalls == 0)
			{
				sb.AppendLine("[YaOpt-Probe]   -- no LayDown tickAction reached the gate this window " +
					"(option off, patch inactive, or no sleeping pawns)");
				return;
			}

			AppendGateEffectRow(sb, "ShouldWakeUp", wakeCalls, wakePassed, wakeBucket);
			AppendGateEffectRow(sb, "CanFallAsleep", fallCalls, fallPassed, fallBucket);

			var saved = SavedTicks(wakeCalls - wakePassed, wakeBucket) +
				SavedTicks(fallCalls - fallPassed, fallBucket);
			var guard = LayDownSleepGate.ProbeGuardTicks;
			sb.AppendLine("[YaOpt-Probe]     vanilla now " +
				Ms(wakeBucket.Self + fallBucket.Self) + " ms  |  gate check " + Ms(guard) +
				" ms (probe)  |  est saved " + Ms(saved) + " ms  |  est net " + Ms(saved - guard) + " ms" +
				"  (expected skip ~" +
				((LayDownSleepGate.Interval - 1) * 100.0 / LayDownSleepGate.Interval).ToString("F0") + "%)");
		}

		private static void AppendGateEffectRow(StringBuilder sb, string name, long calls, long passed,
			Ledger vanilla)
		{
			if (calls == 0)
				return;
			var skipped = calls - passed;
			var saved = SavedTicks(skipped, vanilla);
			sb.AppendLine("[YaOpt-Probe]     " + name.PadRight(16) + " calls " + calls.ToString().PadLeft(7) +
				"  passed " + passed.ToString().PadLeft(7) + "  skipped " + skipped.ToString().PadLeft(7) +
				" (" + Share(skipped, calls) + ")  vanilla " + Us(vanilla.Self, vanilla.Calls) +
				" us/call" + (vanilla.Calls > 0 ? "  est saved " + Ms(saved) + " ms" : string.Empty));
		}

		private static long SavedTicks(long skipped, Ledger vanilla)
		{
			if (skipped <= 0 || vanilla.Calls <= 0)
				return 0;
			return (long)(skipped * (vanilla.Self / (double)vanilla.Calls));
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
			sb.AppendLine("[YaOpt-Probe] VANILLA HELPERS CALLED FROM TICK ACTIONS (nested; BedEffects is " +
				"total incl, the rest is self time):");
			AppendHelperRow(sb, "CompScanner.Used", used);
			AppendHelperRow(sb, "Pawn_SkillTracker.Learn", learn);
			// The total is the inclusive time; the sub-rows are the calls inside it. Their self
			// times sum with BedEffects.self (its residual) back to the total.
			AppendHelperRow(sb, "Toils_LayDown.BedEffects", bed, true);
			AppendHelperRow(sb, "Toils_LayDown.BedEffects.self", bed);
			AppendHelperRow(sb, "LayDown.GainComfort",
				buckets[(int)AiProbeBucket.LayDownComfort]);
			AppendHelperRow(sb, "LayDown.RestStat",
				buckets[(int)AiProbeBucket.LayDownRestStat]);
			AppendHelperRow(sb, "LayDown.RestTick",
				buckets[(int)AiProbeBucket.LayDownRestTick]);
			AppendHelperRow(sb, "LayDown.MetaIcon",
				buckets[(int)AiProbeBucket.LayDownMetaIcon]);
			AppendHelperRow(sb, "LayDown.BedThoughts",
				buckets[(int)AiProbeBucket.LayDownBedThoughts]);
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

			// The churn block above counts the jobs that were built. This one counts the decision
			// that decided not to build them, which is the only way to see whether the skip is
			// reaching most of the branch or a corner of it.
			var posture = _maintainPosture;
			var reached = posture[0] + posture[1] + posture[2] + posture[3] + posture[4] +
				posture[5] + posture[6];
			if (reached != 0)
			{
				var skipped = posture[6];
				var eligible = reached - posture[0];
				sb.AppendLine("[YaOpt-Probe] MAINTAIN-POSTURE BRANCH (the vanilla test, before the job exists):");
				sb.AppendLine("[YaOpt-Probe]   reached " + reached + "  moving " + posture[0] +
					" (vanilla skip)  yaopt-skip " + skipped + " (" + Share(skipped, eligible) +
					" of the " + eligible + " it could reach)  kept " + (eligible - skipped));
				sb.AppendLine("[YaOpt-Probe]   -- kept: not-player " + posture[1] + ", drafted " +
					posture[2] + ", mental " + posture[3] + ", hostiles " + posture[4] +
					", fire " + posture[5]);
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

		private static void AppendHelperRow(StringBuilder sb, string name, Ledger ledger, bool inclusive = false)
		{
			if (ledger.Calls == 0)
				return;
			var time = inclusive ? ledger.Inclusive : ledger.Self;
			var max = inclusive ? ledger.InclusiveMax : ledger.Max;
			sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(30) + " " + Ms(time).PadLeft(8) +
				" ms  " + ledger.Calls.ToString().PadLeft(7) + " calls  " +
				Us(time, ledger.Calls).PadLeft(7) + " us/call  max " +
				Us(max, 1).PadLeft(9) + " us");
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
					i == (int)AiProbeBucket.ToilMote ||
					// Split of StartJob, printed by AppendJobConstruction.
					i == (int)AiProbeBucket.MakeDriver || i == (int)AiProbeBucket.SetupToils ||
					i == (int)AiProbeBucket.PreToilReservations ||
					// Split by JoyGiverDef in AppendJoy.
					i == (int)AiProbeBucket.JoyAttempt ||
					// Pather frames have their own table; here they would read as decision rows.
					(i >= (int)AiProbeBucket.PatherTick &&
					 i <= (int)AiProbeBucket.PatherMoveSpeed))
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

		// The other search primitive. ClosestThingReachable walks 30 regions first and falls back to
		// the whole map; ClosestThing_Global_Reachable always walks the caller's IEnumerable, and it
		// is what JobGiver_Haul, the AllowUnreachable work scanners and three joy givers call. The
		// regional table could not see any of it, so a giver whose target search went global looked
		// like a giver with expensive logic.
		private static void AppendGlobalSearches(StringBuilder sb, Ledger[] buckets)
		{
			var bucket = buckets[(int)AiProbeBucket.GlobalSearch];
			if (bucket.Calls == 0)
				return;
			sb.AppendLine("[YaOpt-Probe] GLOBAL SEARCH (ClosestThing_Global_Reachable, " + bucket.Calls +
				" calls): " + Ms(bucket.Inclusive) + " ms incl, " + Ms(bucket.Self) + " ms self, " +
				Us(bucket.Inclusive, bucket.Calls) + " us/call, max " + Us(bucket.Max, 1) + " us");
			var table = _nodeSearch;
			var calls = _nodeSearchCalls;
			if (table == null || calls == null)
				return;
			var rows = new List<int>();
			for (var i = 0; i < table.Length; i++)
			{
				if (calls[i] != 0)
					rows.Add(i);
			}
			if (rows.Count == 0)
				return;
			rows.Sort((a, b) => table[b].CompareTo(table[a]));
			sb.AppendLine("[YaOpt-Probe]   -- issued by think node --");
			for (var i = 0; i < rows.Count && i < 8; i++)
			{
				var index = rows[i];
				var name = index < _nodeNames.Count ? _nodeNames[index] : "node" + index;
				sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(40) + " " + Ms(table[index]).PadLeft(8) +
					" ms  " + calls[index].ToString().PadLeft(6) + " calls  " +
					Us(table[index], calls[index]) + " us/call");
			}
		}

		// The outer ClosestThingReachable row was still one number: early-out check, 30-region BFS
		// and the global list fallback all sat inside its self time. These nested rows say which
		// half owns it; a high region BFS points at reachability, a high ClosestThing_Global points
		// at validator/list work.
		private static void AppendSearchPhases(StringBuilder sb, Ledger[] buckets)
		{
			var early = buckets[(int)AiProbeBucket.ClosestEarlyOut];
			var bfs = buckets[(int)AiProbeBucket.ClosestRegionBfs];
			var list = buckets[(int)AiProbeBucket.ClosestGlobalList];
			if (early.Calls == 0 && bfs.Calls == 0 && list.Calls == 0)
				return;
			sb.AppendLine("[YaOpt-Probe] SEARCH PHASES (nested inside ClosestThingReachable; wall clock, " +
				"do not add):");
			AppendHelperRow(sb, "EarlyOutSearch", early, true);
			AppendHelperRow(sb, "RegionwiseBFSWorker", bfs, true);
			AppendHelperRow(sb, "ClosestThing_Global", list, true);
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
			var moteBody = buckets[(int)AiProbeBucket.ToilMote];
			if (preTick.Calls != 0 || tickBody.Calls != 0 || moteBody.Calls != 0)
			{
				sb.AppendLine("[YaOpt-Probe]   BodyPreTick       : " + Ms(preTick.Self) + " ms wall, " +
					preTick.Calls + " calls, " + Us(preTick.Self, preTick.Calls) +
					" us/call (mod AddPreTickAction lands here)");
				sb.AppendLine("[YaOpt-Probe]   BodyTickAction    : " + Ms(tickBody.Self) + " ms wall, " +
					tickBody.Calls + " calls, " + Us(tickBody.Self, tickBody.Calls) +
					" us/call (wall clock, includes nested probes; do not add to DriverSelf)");
				if (moteBody.Calls != 0)
					sb.AppendLine("[YaOpt-Probe]   BodyMote          : " + Ms(moteBody.Self) + " ms wall, " +
						moteBody.Calls + " calls, " + Us(moteBody.Self, moteBody.Calls) +
						" us/call (job.mote.Maintain; wall clock)");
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

			sb.AppendLine("[YaOpt-Probe] V3 SHADOW (whole-DriverTick skip projection; NOT the shipped condition cadence):");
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
				"% of frame; the end-check slice of that projection is about " + Ms(conditionSaved) +
				" ms over " + Ms(endCheck) + " ms of measured end check at the modes' avg K. This is a" +
				" ceiling, not a measurement: the shipped condition cadence already skips part of it," +
				" so read its real effect from DRIVER CONDITION CADENCE above instead of adding the two.");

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
				"   calls   jobOK   total");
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

		// Joy, split by giver def, which is the table that did not exist. JobGiver_GetJoy has a
		// think-node row, but that row is the whole retry loop: vanilla draws a giver by weight, asks
		// it, zeroes its weight and draws again. So "9 ms per call" is compatible with one expensive
		// giver and with five cheap ones in a row, and those need opposite fixes -- the first is a
		// search rewrite, the second is a retry cap or a cheaper rejection path.
		//
		// Inclusive and self are printed side by side on purpose. A giver whose inclusive is far above
		// its self did not spend the time in its own logic, it spent it in GenClosest; the search
		// frames already priced that, and the gap is the part that is still unaccounted for.
		private static void AppendJoy(StringBuilder sb)
		{
			var rows = _threadJoy;
			var defs = DefDatabase<JoyGiverDef>.AllDefsListForReading;
			if (rows == null || defs.Count == 0)
				return;
			var calls = 0L;
			var self = 0L;
			var inclusive = 0L;
			for (var i = 0; i < rows.Length && i < defs.Count; i++)
			{
				calls += rows[i].Calls;
				self += rows[i].Self;
				inclusive += rows[i].Inclusive;
			}
			if (calls == 0)
				return;
			// The four vanilla types that own this loop. Their think-node call count is the only
			// denominator that turns "N attempts" into "attempts per call", which is the number that
			// decides whether the fix is a cheaper giver or fewer draws.
			var getJoyCalls = NodeCalls(typeof(JobGiver_GetJoy)) +
				NodeCalls(typeof(JobGiver_IdleJoy)) +
				NodeCalls(typeof(JobGiver_GetJoyInBed)) +
				NodeCalls(typeof(JobGiver_GetJoyInGatheringArea));
			sb.AppendLine("[YaOpt-Probe] JOY (per JoyGiverDef attempt, " + calls + " attempts, " +
				Ms(inclusive) + " ms incl / " + Ms(self) + " ms self, " +
				(getJoyCalls > 0
					? "avg " + (calls / (double)getJoyCalls).ToString("F2") + " attempts per GetJoy call"
					: "GetJoy call count unavailable") +
				", " + PatchedJoyAttempts + " attempt methods patched):");
			sb.AppendLine("[YaOpt-Probe]   " + "joy giver".PadRight(34) + "   calls   incl ms   self ms" +
				"   us/call      max");
			var order = new List<int>();
			for (var i = 0; i < rows.Length && i < defs.Count; i++)
			{
				if (rows[i].Calls != 0)
					order.Add(i);
			}
			order.Sort((a, b) => rows[b].Inclusive.CompareTo(rows[a].Inclusive));
			for (var i = 0; i < order.Count && i < 12; i++)
			{
				var row = rows[order[i]];
				sb.AppendLine("[YaOpt-Probe]   " + defs[order[i]].defName.PadRight(34) + " " +
					row.Calls.ToString().PadLeft(7) + " " + Ms(row.Inclusive).PadLeft(9) + " " +
					Ms(row.Self).PadLeft(9) + " " + Us(row.Inclusive, row.Calls).PadLeft(9) + " " +
					Us(row.Max, 1).PadLeft(8));
			}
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
			sb.AppendLine("[YaOpt-Probe]   " + "worktype".PadRight(26) + "   scans   jobOK  jobOK%"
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

		// TryActuallyStartNextToil was one opaque frame: a rare 16 ms advance could be old-toil cleanup,
// a preInitActions delegate or an initAction scanning the map, and the per-def table could only
// name the job. These rows split the frame into its three call sites. All are nested inside the
// advance, so their times are wall clock and must not be added to the advance total.
		private static void AppendToilAdvancePhases(StringBuilder sb, Ledger[] buckets)
		{
			var cleanup = buckets[(int)AiProbeBucket.ToilCleanup];
			var preInit = buckets[(int)AiProbeBucket.ToilPreInit];
			var init = buckets[(int)AiProbeBucket.ToilInit];
			if (cleanup.Calls == 0 && preInit.Calls == 0 && init.Calls == 0)
				return;
			sb.AppendLine("[YaOpt-Probe] TOIL ADVANCE PHASES (nested inside ToilAdvance; wall clock, do not add):");
			AppendHelperRow(sb, "  Cleanup (old Toil.Cleanup)", cleanup, true);
			AppendHelperRow(sb, "  PreInit (preInitActions)", preInit, true);
			AppendHelperRow(sb, "  Init (initAction)", init, true);
			// A nested TryActuallyStartNextToil cascade runs inside Init; its inclusive time is the
			// recursive advance, not the initAction. Self strips every nested probe frame, so the
			// lambda's own work is readable without chasing the cascade.
			AppendHelperRow(sb, "  Init.self", init);
			sb.AppendLine("[YaOpt-Probe]   -- residual stays in ToilAdvance self (guards, index move, " +
				"CheckCurrentToilEndOrFail, ReadyForNextToil cascade)");
		}

		private static void AppendToilPhaseDelegates(StringBuilder sb, string title, bool preInit)
		{
			var rows = _threadDelegateBodies;
			var names = _delegateNames;
			if (rows == null || names.Count == 0)
				return;
			var indices = new List<int>();
			var total = 0L;
			var max = rows.Length < names.Count ? rows.Length : names.Count;
			for (var i = 0; i < max; i++)
			{
				var calls = preInit ? rows[i].PreInitCalls : rows[i].InitCalls;
				if (calls == 0)
					continue;
				indices.Add(i);
				total += preInit ? rows[i].PreInitTicks : rows[i].InitTicks;
			}
			if (indices.Count == 0)
				return;
			indices.Sort((a, b) =>
			{
				var at = preInit ? rows[a].PreInitTicks : rows[a].InitTicks;
				var bt = preInit ? rows[b].PreInitTicks : rows[b].InitTicks;
				return bt.CompareTo(at);
			});
			var defs = DefDatabase<JobDef>.AllDefsListForReading;
			sb.AppendLine("[YaOpt-Probe] " + title + " (nested in ToilAdvance, wall clock, " +
				Ms(total) + " ms total):");
			sb.AppendLine("[YaOpt-Probe]   " + "delegate".PadRight(58) +
				"     ms  self ms   calls  us/call  max us | job def");
			for (var i = 0; i < indices.Count && i < 10; i++)
			{
				var idx = indices[i];
				var row = rows[idx];
				var name = idx < names.Count ? names[idx] : "delegate" + idx;
				if (name.Length > 58)
					name = name.Substring(0, 55) + "...";
				var calls = preInit ? row.PreInitCalls : row.InitCalls;
				var ticks = preInit ? row.PreInitTicks : row.InitTicks;
				var selfTicks = preInit ? row.PreInitSelfTicks : row.InitSelfTicks;
				var job = row.JobDefIndex >= 0 && row.JobDefIndex < defs.Count
					? defs[row.JobDefIndex].defName
					: "?";
				sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(58) + " " +
					Ms(ticks).PadLeft(7) + " " + Ms(selfTicks).PadLeft(7) + " " +
					calls.ToString().PadLeft(7) + " " +
					Us(ticks, calls).PadLeft(8) + " " + Us(row.Max, 1).PadLeft(7) + " | " + job);
			}
		}

		// The helpers behind the top initAction delegates. PlaceHauledThingInCell and Slaughter
		// dominated ToilInit; without these rows their cost had no line of code to point at.
		private static void AppendToilInitHelpers(StringBuilder sb, Ledger[] buckets)
		{
			var search = buckets[(int)AiProbeBucket.StoreCellSearch];
			var searchIn = buckets[(int)AiProbeBucket.StoreCellSearchIn];
			var worker = buckets[(int)AiProbeBucket.StoreCellWorker];
			var execution = buckets[(int)AiProbeBucket.ExecutionCut];
			if (search.Calls == 0 && searchIn.Calls == 0 && worker.Calls == 0 &&
				execution.Calls == 0)
				return;
			sb.AppendLine("[YaOpt-Probe] TOIL INIT HELPERS (nested; store-cell search and execution cut, " +
				"wall clock):");
			AppendHelperRow(sb, "StoreCell.TryFindBestBetter", search, true);
			AppendHelperRow(sb, "StoreCell.TryFindBestBetterIn", searchIn, true);
			AppendHelperRow(sb, "StoreCell.Worker", worker, true);
			AppendHelperRow(sb, "Execution.DoExecutionByCut", execution, true);
		}

		// DriverTick's Action.Invoke sites attributed to the delegate method itself. The whole-body
			// rows (BodyTickAction / BodyPreTick) say how much time the delegates take; a profiler sees
			// only Action.Invoke or a compiler-generated <MakeNewToils>b__N and cannot map that back to
			// the Toil factory or the mod's AddPreTickAction. The name stored here keeps the full
			// synthesized method name, so the row points at exactly one lambda.
			private static void AppendDelegateBodies(StringBuilder sb)
			{
				var rows = _threadDelegateBodies;
				var names = _delegateNames;
				if (rows == null || names.Count == 0)
					return;
				var indices = new List<int>();
				var total = 0L;
				var max = rows.Length < names.Count ? rows.Length : names.Count;
				for (var i = 0; i < max; i++)
				{
					var row = rows[i];
					if (row.TickCalls == 0 && row.PreCalls == 0)
						continue;
					indices.Add(i);
					total += row.TickTicks + row.PreTicks;
				}
				if (indices.Count == 0)
					return;
				indices.Sort((a, b) => (rows[b].TickTicks + rows[b].PreTicks)
					.CompareTo(rows[a].TickTicks + rows[a].PreTicks));
				var defs = DefDatabase<JobDef>.AllDefsListForReading;
				sb.AppendLine("[YaOpt-Probe] DELEGATE BODY BY METHOD (tickAction / preTickActions, wall clock, " +
					Ms(total) + " ms total):");
				sb.AppendLine("[YaOpt-Probe]   " + "delegate".PadRight(58) +
					" tick ms  calls  us/call  max us | pre ms  calls  us/call | job def");
				for (var i = 0; i < indices.Count && i < 12; i++)
				{
					var idx = indices[i];
					var row = rows[idx];
					var name = idx < names.Count ? names[idx] : "delegate" + idx;
					if (name.Length > 58)
						name = name.Substring(0, 55) + "...";
					var job = row.JobDefIndex >= 0 && row.JobDefIndex < defs.Count
						? defs[row.JobDefIndex].defName
						: "?";
					sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(58) + " " +
						Ms(row.TickTicks).PadLeft(8) +
						row.TickCalls.ToString().PadLeft(7) + " " +
						Us(row.TickTicks, row.TickCalls).PadLeft(8) + " " +
						Us(row.Max, 1).PadLeft(8) + " | " +
						Ms(row.PreTicks).PadLeft(7) +
						row.PreCalls.ToString().PadLeft(7) + " " +
						Us(row.PreTicks, row.PreCalls).PadLeft(8) + " | " + job);
				}
			}

		// The interval frame is one number that two unrelated shapes reach. A reading toil runs
		// CheckForJobOverride on a 600-tick hash window (a whole think tree inside the frame); a chase
		// toil calls StartPath every time the target moved (a full reachability query and a fresh path
		// request). Printing only the total made both look like "the interval action is expensive",
		// which is why the earlier analysis could not tell a vanilla reading job from a mod one.
		//
		// self + think + path + everything else = inclusive. The three printed splits are therefore
		// read as shares of the same row, never added to the table total.
		private static void AppendIntervalActions(StringBuilder sb)
		{
			var ledger = _threadIntervals;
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
			sb.AppendLine("[YaOpt-Probe] TOP INTERVAL ACTIONS (job def, share of all interval action time; " +
				"self/think/path split the same frame):");
			for (var i = 0; i < rows.Count && i < 8; i++)
			{
				var row = ledger[rows[i]];
				var name = rows[i] < all.Count ? all[rows[i]].defName : "index" + rows[i];
				var share = total > 0 ? row.Inclusive * 100.0 / total : 0.0;
				sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(34) + " " + Ms(row.Inclusive).PadLeft(8) +
					" ms  " + share.ToString("F1").PadLeft(5) + "%  " + row.Calls + " calls  " +
					Us(row.Inclusive, row.Calls) + " us/call, max " + Us(row.Max, 1) + " us" +
					"  self " + Us(row.Self, row.Calls) + " us" +
					", think " + Us(row.Think, row.Calls) + " us in " + row.ThinkCalls + " calls" +
					", path " + Us(row.Path, row.Calls) + " us in " + row.PathCalls + " calls");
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

		// TOP END CHECKS counts invocations of CheckCurrentToilEndOrFail, and a skipped invocation
		// still pays this probe's prefix and postfix, so its call count and us/call are identical
		// whether K is 1 or 30. That table therefore cannot accept or reject the cadence, which is
		// why a window with the cadence on and one with it off looked the same. These rows come from
		// the cadence itself: evals is how often the condition list was actually walked, skipped is
		// how often the prefix returned false, and us/eval is the only comparable unit.
		//
		// avgK is the mean of the K in force on the walked ticks, so a def pinned to 1 (critical,
		// demoted, or a toil that failed classification) shows avgK 1.00 and skip% 0.0.
		private static void AppendCadenceEffectiveness(StringBuilder sb)
		{
			var evals = DriverConditionCadence.ProbeEvals;
			var skips = DriverConditionCadence.ProbeSkips;
			var kSum = DriverConditionCadence.ProbeKSum;
			var histogram = DriverConditionCadence.ProbeKHistogram;
			if (evals == null || skips == null)
				return;

			var totalEvals = 0L;
			var totalSkips = 0L;
			for (var i = 0; i < evals.Length; i++)
			{
				totalEvals += evals[i];
				totalSkips += skips[i];
			}

			var total = totalEvals + totalSkips;
			if (total == 0)
				return;

			// Index 0 is unclassified (also every-tick), 1 is the forced every-tick path. Keeping
			// them apart is what tells "K is working" from "something pinned this def to 1".
			var unclassified = histogram[0];
			var everyTick = histogram[1];
			sb.AppendLine("[YaOpt-Probe] DRIVER CONDITION CADENCE (K in force; evals = condition list walked):");
			sb.AppendLine("[YaOpt-Probe]   checks " + total + ", walked " + totalEvals + " (" +
				(totalEvals * 100.0 / total).ToString("F1") + "%), skipped " + totalSkips + " (" +
				(totalSkips * 100.0 / total).ToString("F1") + "%), of the walked: K=0 " + unclassified +
				" (" + (unclassified * 100.0 / totalEvals).ToString("F1") + "%), K=1 " + everyTick +
				" (" + (everyTick * 100.0 / totalEvals).ToString("F1") + "%)");

			// Classifications, not ticks: one per toil advance. A def reading avgK 1.00 is
			// explained here, so the reader does not have to guess between "critical", "demoted"
			// and "the toil classification bailed out".
			var stride = PinLabels.Length;
			var pins = DriverConditionCadence.ProbePins;
			if (pins != null && evals.Length > 0 && pins.Length >= evals.Length * stride)
			{
				var tally = new int[stride];
				for (var i = 0; i < evals.Length; i++)
				{
					for (var r = 1; r < stride; r++)
						tally[r] += pins[i * stride + r];
				}
				var line = "[YaOpt-Probe]   pins:";
				for (var r = 1; r < stride; r++)
					line += " " + PinLabels[r] + "=" + tally[r];
				sb.AppendLine(line);
			}

			var checks = _threadEndChecks;
			var all = DefDatabase<JobDef>.AllDefsListForReading;
			var rows = new List<int>();
			for (var i = 0; i < evals.Length; i++)
			{
				if (evals[i] != 0 || skips[i] != 0)
					rows.Add(i);
			}
			if (rows.Count == 0)
				return;

			// Anything with walks but no K at all is an anomaly (Classify never ran) and is worth
			// seeing before the volume leaders, which are always the same three defs.
			rows.Sort((a, b) =>
			{
				var aAnomaly = evals[a] > 0 && kSum[a] == 0;
				var bAnomaly = evals[b] > 0 && kSum[b] == 0;
				if (aAnomaly != bAnomaly)
					return aAnomaly ? -1 : 1;
				return (evals[b] + skips[b]).CompareTo(evals[a] + skips[a]);
			});
			sb.AppendLine("[YaOpt-Probe]   " + "job def".PadRight(32) + "   checks   walked  skip%" +
				"    avgK   us/eval  us/check");
			for (var i = 0; i < rows.Count && i < 12; i++)
			{
				var index = rows[i];
				var walked = evals[index];
				var skipped = skips[index];
				var n = walked + skipped;
				var name = index < all.Count ? all[index].defName : "index" + index;
				var calls = checks != null && index < checks.Length ? checks[index].Calls : 0L;
				var time = checks != null && index < checks.Length ? checks[index].Inclusive : 0L;
				var avgK = walked > 0 ? kSum[index] / (double)walked : 0.0;
				var tag = avgK <= 1.0 && pins != null && pins.Length >= (index + 1) * stride
					? DominantPin(pins, index * stride)
					: string.Empty;
				sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(32) + " " + n.ToString().PadLeft(8) +
					" " + walked.ToString().PadLeft(8) + " " +
					(n > 0 ? (skipped * 100.0 / n).ToString("F1") : "0.0").PadLeft(5) + "% " +
					avgK.ToString("F2").PadLeft(6) + " " + Us(time, walked).PadLeft(8) + " " +
					Us(time, calls).PadLeft(9) + tag);
			}
		}

		private static readonly string[] PinLabels =
		{
			"ok", "critical", "demoted", "soft-demoted", "stale-job", "no-cur-toil", "no-toil", "modded",
			"deferred", "unclassified", "empty"
		};

		private static string DominantPin(int[] pins, int at)
		{
			var best = 0;
			var bestCount = 0;
			for (var r = 1; r < PinLabels.Length; r++)
			{
				if (pins[at + r] <= bestCount)
					continue;
				bestCount = pins[at + r];
				best = r;
			}
			return bestCount == 0 ? "  [k=1]" : "  [" + PinLabels[best] + "]";
		}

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

		private static string Flag(YaOpt.Settings.OptimizationOption option)
		{
			return option == null ? "?" : option.Enabled ? "on" : "off";
		}
		private static string Us(long ticks, long calls)
		{
			return calls > 0 ? (ticks / _perMs * 1000.0 / calls).ToString("F1") : "0";
		}

	}
}
#endif
