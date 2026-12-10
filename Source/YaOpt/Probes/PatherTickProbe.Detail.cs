#if YAOPT_AI_PROBE
// Second layer of the pather probe. Kept in a separate partial file so the core timing frame and
// the per-site transpiler in PatherTickProbe.cs stay readable. Everything here reuses AiTickProbe's
// existing ledgers, Frame fields and wall-clock pattern; no new timing framework is introduced.
//
// What this adds, and the question each row answers:
//   ENTRY SHAPES   - is pather paid by moving pawns or by arrivals? Frame.Shape was already set in
//                    the root prefix but never consumed.
//   BY JOB DEF     - which job makes the pawn path? CurJobDef is snapshotted in the prefix because
//                    PatherArrived/Failed can start a different job before the postfix runs.
//   OUTCOMES       - arrived / failed / reset counts, gated by root depth so StartPath's out-of-tick
//                    exits do not pollute the tick-boundary figures.
//   REQUESTS       - TryGetPath outcomes split into pending/ready-found/ready-failed/invalid, from
//                    __result plus PathRequest.Found. A request is polled every tick, so only
//                    ready results count as completed requests.
//   REPLAN SITES   - which NeedNewPath predicates get evaluated. A transpiler tags representative
//                    calls per predicate group; the marker increments a counter without timing.
//                    Counts are checks reached, not true returns: some groups match a call that
//                    runs on both outcomes.
//   ENTER SEGMENTS - where EnterCell's 12 us goes. Transpiler markers close the previous segment
//                    at each call entry. These are wall-clock splits of EnterCell self and must
//                    not be added to it.
//   COLLISION PHASE- the 0.05 us/collision broken into ShouldCollideWithPawns (early gate) and
//                    AnyPawnBlockingPathAt (real grid lookup).
//   DANGER         - Lookahead's KnownDangerAt call count and hit rate, paired with the existing
//                    collision site row.
//
// All transpilers preflight every anchor and return the original list on any mismatch. Segment
// state is kept per kind: EnterCell calls SetupMoveIntoNextCell, which calls WillCollideWithPawnAt,
// so a single shared start/id pair would let the inner method clobber the outer one's segment.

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
	internal enum PatherEntryShape : byte
	{
		IdleNoJob = 0,
		IdleWithJob = 1,
		MovingNoJob = 2,
		MovingWithJob = 3,
		Count = 4
	}

	internal enum PatherOutcome : byte
	{
		Arrived = 0,
		Failed = 1,
		Reset = 2,
		Count = 3
	}

	internal enum PatherRequestOutcome : byte
	{
		Pending = 0,
		ReadyFound = 1,
		ReadyFailed = 2,
		InvalidPath = 3,
		Count = 4
	}

	internal enum PatherReplanSite : byte
	{
		AlreadyReachable = 0,
		NoDestination = 1,
		NoPath = 2,
		TargetMoved = 3,
		LoopChecks = 4,
		Count = 5
	}

	internal enum PatherEnterSite : byte
	{
		BlockingBuilding = 0,
		DoorWait = 1,
		ClamorFilth = 2,
		OldDoorRope = 3,
		Arrival = 4,
		SetupNext = 5,
		Count = 6
	}

	internal enum PatherCollidePhase : byte
	{
		Gate = 0,
		Lookup = 1,
		Outside = 2,
		Count = 3
	}

	// Segment kinds are namespace-level so Harmony patch classes can reference them directly
	// without a closure. Values double as indices into the per-kind state arrays.
	internal static class PatherSegKind
	{
		internal const byte Enter = 0;
		internal const byte Collide = 1;
		internal const int Count = 2;
	}

	internal static partial class AiTickProbe
	{
		private struct PatherCountRow
		{
			public long Calls;
			public long Self;
			public long Max;
		}

		[ThreadStatic] private static PatherCountRow[] _patherEntryShapes;
		[ThreadStatic] private static JobLedger[] _threadPatherJobs;
		[ThreadStatic] private static Dictionary<Pawn, PawnCost> _threadPatherPawns;
		[ThreadStatic] private static long[] _patherOutcomes;
		[ThreadStatic] private static long[] _patherRequestOutcomes;
		[ThreadStatic] private static long[] _patherReplanSites;
		[ThreadStatic] private static PatherCountRow[] _patherEnterSegments;
		[ThreadStatic] private static PatherCountRow[] _patherCollideSegments;
		[ThreadStatic] private static long[] _patherDangerCalls;
		[ThreadStatic] private static long[] _patherDangerHits;
		[ThreadStatic] private static long[] _patherStepCosts;
		[ThreadStatic] private static long[] _patherMoveSpeedLatency;

		// Latency edges in microseconds for the TicksPerMove body. A cached MoveSpeed read returns
		// in a fraction of a microsecond; an uncached one runs the whole StatWorker pipeline, which
		// profile13 priced at 11.2 us per cell entry. The split says whether a time-windowed cache
		// option is actually hitting, which no total-per-call figure can: an average of 5 us is
		// equally consistent with "all hits" and "half misses".
		private static readonly double[] _moveSpeedLatencyEdges = { 1.0, 2.0, 4.0, 8.0, 16.0 };
		private const int MoveSpeedLatencyBuckets = 6;

		// Step-cost edges in ticks per cell. They bracket the vanilla locomotion floors: Jog has no
		// floor (a 4.6 c/s pawn costs 13), Walk clamps to 50 and Amble to 60. Anything at or above
		// the window used by a stat cache can never hit that cache, so the <=20 column is the one
		// to read against MoveSpeedInterval.
		private const int StepCostBuckets = 6;

		// Per-kind segment state. The id encodes site: the low 8 bits are the site index, the high
		// 8 bits are unused. Keeping separate arrays is what makes nested calls safe.
		[ThreadStatic] private static long[] _patherSegmentStarts;
		[ThreadStatic] private static int[] _patherSegmentIds;

		private static PatherCountRow[] PatherRows(ref PatherCountRow[] table, int size)
		{
			if (table == null || table.Length < size)
				table = new PatherCountRow[size];
			return table;
		}

		private static long[] PatherCounters(ref long[] table, int size)
		{
			if (table == null || table.Length < size)
				table = new long[size];
			return table;
		}

		internal static void ResetPatherDetails()
		{
			_patherEntryShapes = null;
			_threadPatherJobs = null;
			_threadPatherPawns = null;
			_patherOutcomes = null;
			_patherRequestOutcomes = null;
			_patherReplanSites = null;
			_patherEnterSegments = null;
			_patherCollideSegments = null;
			_patherDangerCalls = null;
			_patherDangerHits = null;
			_patherStepCosts = null;
			_patherMoveSpeedLatency = null;
			_patherSegmentStarts = null;
			_patherSegmentIds = null;
		}

		// Buckets the TicksPerMove body. Called from RecordPatherMoveSpeed, so the wall-clock row
		// and the distribution always describe the same calls.
		internal static void RecordPatherMoveSpeedLatency(long ticks)
		{
			var table = PatherCounters(ref _patherMoveSpeedLatency, MoveSpeedLatencyBuckets);
			var us = ticks / _perMs * 1000.0;
			var index = 0;
			while (index < _moveSpeedLatencyEdges.Length && us >= _moveSpeedLatencyEdges[index])
				index++;
			table[index]++;
		}

		internal static void RecordPatherStepCost(float costTicks)
		{
			var table = PatherCounters(ref _patherStepCosts, StepCostBuckets);
			var index = costTicks <= 13f ? 0
				: costTicks <= 20f ? 1
				: costTicks <= 30f ? 2
				: costTicks <= 50f ? 3
				: costTicks <= 60f ? 4 : 5;
			table[index]++;
		}

		// Called from the root postfix after End() has set LastSelf().
		internal static void RecordPatherEntry(Pawn pawn, int jobDefIndex, byte moving, long self, long inclusive)
		{
			var shape = moving != 0
				? (jobDefIndex >= 0 ? PatherEntryShape.MovingWithJob : PatherEntryShape.MovingNoJob)
				: (jobDefIndex >= 0 ? PatherEntryShape.IdleWithJob : PatherEntryShape.IdleNoJob);
			var rows = PatherRows(ref _patherEntryShapes, (int)PatherEntryShape.Count);
			var row = rows[(int)shape];
			row.Calls++;
			row.Self += self;
			if (self > row.Max)
				row.Max = self;
			rows[(int)shape] = row;

			if (jobDefIndex >= 0)
			{
				var jobs = Table(ref _threadPatherJobs);
				if (jobDefIndex < jobs.Length)
				{
					var job = jobs[jobDefIndex];
					job.Calls++;
					job.Inclusive += inclusive;
					job.Self += self;
					if (self > job.SelfMax)
						job.SelfMax = self;
					if (inclusive > job.Max)
						job.Max = inclusive;
					jobs[jobDefIndex] = job;
				}
			}

			if (pawn != null)
			{
				var pawns = _threadPatherPawns;
				if (pawns == null)
				{
					pawns = new Dictionary<Pawn, PawnCost>(256);
					_threadPatherPawns = pawns;
				}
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
		}

		internal static void RecordPatherOutcome(PatherOutcome outcome)
		{
			var counters = PatherCounters(ref _patherOutcomes, (int)PatherOutcome.Count);
			counters[(int)outcome]++;
		}

		internal static void RecordPatherRequest(PatherRequestOutcome outcome)
		{
			var counters = PatherCounters(ref _patherRequestOutcomes, (int)PatherRequestOutcome.Count);
			counters[(int)outcome]++;
		}

		internal static void RecordPatherReplan(int site)
		{
			if (site < 0 || site >= (int)PatherReplanSite.Count)
				return;
			var counters = PatherCounters(ref _patherReplanSites, (int)PatherReplanSite.Count);
			counters[site]++;
		}

		// Void marker inserted by the NeedNewPath transpiler. Pure counter, no timestamps.
		internal static void PatherReplanMarker(int site)
		{
			RecordPatherReplan(site);
		}

		internal static void RecordPatherDanger(bool hit)
		{
			var calls = PatherCounters(ref _patherDangerCalls, 1);
			calls[0]++;
			if (hit)
			{
				var hits = PatherCounters(ref _patherDangerHits, 1);
				hits[0]++;
			}
		}

		internal static void BeginPatherSegments(byte kind)
		{
			if (kind >= PatherSegKind.Count)
				return;
			var starts = _patherSegmentStarts;
			if (starts == null || starts.Length < PatherSegKind.Count)
			{
				starts = new long[PatherSegKind.Count];
				_patherSegmentStarts = starts;
			}
			var ids = _patherSegmentIds;
			if (ids == null || ids.Length < PatherSegKind.Count)
			{
				ids = new int[PatherSegKind.Count];
				_patherSegmentIds = ids;
			}
			starts[kind] = Stopwatch.GetTimestamp();
			ids[kind] = -1;
		}

		internal static void EndPatherSegments(byte kind)
		{
			if (kind >= PatherSegKind.Count)
				return;
			ClosePatherSegment(kind);
			var ids = _patherSegmentIds;
			var starts = _patherSegmentStarts;
			if (ids != null)
				ids[kind] = -1;
			if (starts != null)
				starts[kind] = 0;
		}

		private static void ClosePatherSegment(byte kind)
		{
			var starts = _patherSegmentStarts;
			var ids = _patherSegmentIds;
			if (starts == null || ids == null || kind >= starts.Length || kind >= ids.Length)
				return;
			if (starts[kind] == 0 || ids[kind] < 0)
				return;
			var ticks = Stopwatch.GetTimestamp() - starts[kind];
			PatherCountRow[] table;
			switch (kind)
			{
				case PatherSegKind.Enter:
					table = PatherRows(ref _patherEnterSegments, (int)PatherEnterSite.Count);
					break;
				case PatherSegKind.Collide:
					table = PatherRows(ref _patherCollideSegments, (int)PatherCollidePhase.Count);
					break;
				default:
					return;
			}
			if (ids[kind] >= table.Length)
				return;
			var row = table[ids[kind]];
			row.Calls++;
			row.Self += ticks;
			if (ticks > row.Max)
				row.Max = ticks;
			table[ids[kind]] = row;
		}

		// Set by the collision patch for out-of-tick calls. Those calls still pass through the
		// injected markers, so the markers themselves must decline to record them.
		[ThreadStatic] private static bool _patherCollideSkipped;

		internal static void SetPatherCollideSkipped(bool value)
		{
			_patherCollideSkipped = value;
		}

		internal static void RecordPatherCollideOutside(long ticks)
		{
			var table = PatherRows(ref _patherCollideSegments, (int)PatherCollidePhase.Count);
			var row = table[(int)PatherCollidePhase.Outside];
			row.Calls++;
			row.Self += ticks;
			if (ticks > row.Max)
				row.Max = ticks;
			table[(int)PatherCollidePhase.Outside] = row;
		}

		// Void marker inserted by segment transpilers. The encoded int carries kind in the high
		// byte and site in the low byte, so one method serves all nested segment kinds.
		internal static void PatherSegmentMarker(int encoded)
		{
			if (_patherCollideSkipped)
				return;
			var kind = (byte)(encoded >> 8);
			var site = encoded & 0xFF;
			if (kind >= PatherSegKind.Count)
				return;
			ClosePatherSegment(kind);
			var ids = _patherSegmentIds;
			var starts = _patherSegmentStarts;
			if (ids != null && kind < ids.Length)
				ids[kind] = site;
			if (starts != null && kind < starts.Length)
				starts[kind] = Stopwatch.GetTimestamp();
		}

		private static int PatherSegCode(byte kind, int site)
		{
			return (kind << 8) | site;
		}

		// Shared transpiler for void markers. Each target group must match at least once; a miss
		// returns the untouched instruction list and warns. Labels and blocks move to the first
		// inserted instruction so branch targets (loop heads) remain intact.
		internal static IEnumerable<CodeInstruction> PatherMarkerTranspiler(
			IEnumerable<CodeInstruction> instructions, string label, MethodBase marker,
			MethodBase[] targets, int[] codes)
		{
			var list = new List<CodeInstruction>(instructions);
			if (marker == null || targets == null || codes == null || targets.Length != codes.Length)
			{
				WarnPather(label + " marker could not resolve or site count differs");
				return list;
			}

			var at = new List<int>[targets.Length];
			for (var g = 0; g < targets.Length; g++)
				at[g] = new List<int>(4);

			for (var i = 0; i < list.Count; i++)
			{
				var code = list[i];
				if (code.opcode != OpCodes.Call && code.opcode != OpCodes.Callvirt)
					continue;
				for (var g = 0; g < targets.Length; g++)
				{
					if (targets[g] != null && Equals(code.operand, targets[g]))
						at[g].Add(i);
				}
			}

			for (var g = 0; g < at.Length; g++)
			{
				if (at[g].Count == 0)
				{
					WarnPather(label + " marker found no anchor for group " + g);
					return list;
				}
			}

			var inserts = new List<KeyValuePair<int, int>>();
			for (var g = 0; g < at.Length; g++)
			{
				for (var j = 0; j < at[g].Count; j++)
					inserts.Add(new KeyValuePair<int, int>(at[g][j], codes[g]));
			}
			inserts.Sort((a, b) => b.Key.CompareTo(a.Key));
			for (var i = 0; i < inserts.Count; i++)
			{
				var index = inserts[i].Key;
				var original = list[index];
				var ldc = new CodeInstruction(OpCodes.Ldc_I4, inserts[i].Value);
				ldc.labels.AddRange(original.labels);
				ldc.blocks.AddRange(original.blocks);
				original.labels.Clear();
				original.blocks.Clear();
				list.Insert(index, new CodeInstruction(OpCodes.Call, marker));
				list.Insert(index, ldc);
			}
			return list;
		}

		internal static IEnumerable<CodeInstruction> PatherReplanTranspiler(IEnumerable<CodeInstruction> instructions)
		{
			var marker = AccessTools.Method(typeof(AiTickProbe), nameof(PatherReplanMarker));
			var reachPawn = AccessTools.Method(typeof(ReachabilityImmediate), nameof(ReachabilityImmediate.CanReachImmediate),
				new[] { typeof(Pawn), typeof(LocalTargetInfo), typeof(PathEndMode) });
			var isValid = AccessTools.Method(typeof(LocalTargetInfo), "get_IsValid", Type.EmptyTypes);
			var getFound = AccessTools.Method(typeof(PawnPath), "get_Found", Type.EmptyTypes);
			var lengthSq = AccessTools.Method(typeof(IntVec3), "get_LengthHorizontalSquared", Type.EmptyTypes);
			// Two overloads exist (int,int,PathingContext,bool) and (int,PathingContext,bool);
			// NeedNewPath uses the coordinate form. Name-only lookup throws AmbiguousMatchException.
			var blocksDiagonal = AccessTools.Method(typeof(PathUtility), "BlocksDiagonalMovement",
				new[] { typeof(int), typeof(int), typeof(PathingContext), typeof(bool) });
			return PatherMarkerTranspiler(instructions, "replan", marker,
				new[] { reachPawn, isValid, getFound, lengthSq, blocksDiagonal },
				new[]
				{
					(int)PatherReplanSite.AlreadyReachable,
					(int)PatherReplanSite.NoDestination,
					(int)PatherReplanSite.NoPath,
					(int)PatherReplanSite.TargetMoved,
					(int)PatherReplanSite.LoopChecks
				});
		}

		internal static IEnumerable<CodeInstruction> PatherEnterTranspiler(IEnumerable<CodeInstruction> instructions)
		{
			var marker = AccessTools.Method(typeof(AiTickProbe), nameof(PatherSegmentMarker));
			var building = AccessTools.Method(typeof(Pawn_PathFollower), "BuildingBlockingNextPathCell");
			var door = AccessTools.Method(typeof(Pawn_PathFollower), "NextCellDoorToWaitForOrManuallyOpen");
			// Four DoClamor overloads exist; EnterCell calls the (Thing,float,ClamorDef) form.
			var clamor = AccessTools.Method(typeof(GenClamor), "DoClamor",
				new[] { typeof(Thing), typeof(float), typeof(ClamorDef) });
			var arrival = AccessTools.Method(typeof(Pawn_PathFollower), "AtDestinationPosition");
			var setup = AccessTools.Method(typeof(Pawn_PathFollower), "SetupMoveIntoNextCell");
			var oldDoor = AccessTools.Method(typeof(GridsUtility), nameof(GridsUtility.GetDoor),
				new[] { typeof(IntVec3), typeof(Map) });
			return PatherMarkerTranspiler(instructions, "enter", marker,
				new[] { building, door, clamor, oldDoor, arrival, setup },
				new[]
				{
					PatherSegCode(PatherSegKind.Enter, (int)PatherEnterSite.BlockingBuilding),
					PatherSegCode(PatherSegKind.Enter, (int)PatherEnterSite.DoorWait),
					PatherSegCode(PatherSegKind.Enter, (int)PatherEnterSite.ClamorFilth),
					PatherSegCode(PatherSegKind.Enter, (int)PatherEnterSite.OldDoorRope),
					PatherSegCode(PatherSegKind.Enter, (int)PatherEnterSite.Arrival),
					PatherSegCode(PatherSegKind.Enter, (int)PatherEnterSite.SetupNext)
				});
		}

		internal static IEnumerable<CodeInstruction> PatherCollideTranspiler(IEnumerable<CodeInstruction> instructions)
		{
			var marker = AccessTools.Method(typeof(AiTickProbe), nameof(PatherSegmentMarker));
			var gate = AccessTools.Method(typeof(PawnUtility), nameof(PawnUtility.ShouldCollideWithPawns));
			var lookup = AccessTools.Method(typeof(PawnUtility), nameof(PawnUtility.AnyPawnBlockingPathAt));
			return PatherMarkerTranspiler(instructions, "collide gate", marker,
				new[] { gate, lookup },
				new[]
				{
					PatherSegCode(PatherSegKind.Collide, (int)PatherCollidePhase.Gate),
					PatherSegCode(PatherSegKind.Collide, (int)PatherCollidePhase.Lookup)
				});
		}

		// Count-only histogram. No timings: the point is the shape, not a split of anyone's self.
		private static void AppendPatherBuckets(StringBuilder sb, string title, long[] table, string[] names)
		{
			if (table == null)
				return;
			long total = 0;
			for (var i = 0; i < table.Length; i++)
				total += table[i];
			if (total == 0)
				return;
			sb.AppendLine("[YaOpt-Probe] " + title + ":");
			for (var i = 0; i < table.Length && i < names.Length; i++)
			{
				if (table[i] == 0)
					continue;
				sb.AppendLine("[YaOpt-Probe]   " + names[i].PadRight(12) +
					table[i].ToString().PadLeft(10) + "  " + Share(table[i], total).PadLeft(6));
			}
		}

		private static void AppendPatherCountTable(StringBuilder sb, string title,
			PatherCountRow[] rows, string[] names, int limit)
		{
			if (rows == null)
				return;
			var indices = new List<int>();
			long total = 0;
			for (var i = 0; i < rows.Length && i < names.Length; i++)
			{
				if (rows[i].Calls == 0)
					continue;
				indices.Add(i);
				total += rows[i].Self;
			}
			if (indices.Count == 0)
				return;
			indices.Sort((a, b) => rows[b].Self.CompareTo(rows[a].Self));
			sb.AppendLine("[YaOpt-Probe] " + title + " (wall-clock split, " + names.Length + " sites):");
			for (var i = 0; i < indices.Count && i < limit; i++)
			{
				var index = indices[i];
				var row = rows[index];
				var share = total > 0 ? row.Self * 100.0 / total : 0.0;
				sb.AppendLine("[YaOpt-Probe]   " + names[index].PadRight(20) +
					Ms(row.Self).PadLeft(8) + " ms  " + row.Calls.ToString().PadLeft(8) + " calls  " +
					Us(row.Self, row.Calls).PadLeft(8) + " us/call  " + share.ToString("F1").PadLeft(5) + "%");
			}
		}

		internal static void AppendPatherDetails(StringBuilder sb, int pawnCount)
		{
			var shapes = _patherEntryShapes;
			if (shapes != null)
			{
				var names = new[] { "IdleNoJob", "IdleWithJob", "MovingNoJob", "MovingWithJob" };
				long total = 0;
				for (var i = 0; i < shapes.Length; i++)
					total += shapes[i].Self;
				sb.AppendLine("[YaOpt-Probe] PATHER ENTRY SHAPES (moving x has-job, self):");
				for (var i = 0; i < shapes.Length && i < names.Length; i++)
				{
					var row = shapes[i];
					if (row.Calls == 0)
						continue;
					var share = total > 0 ? row.Self * 100.0 / total : 0.0;
					sb.AppendLine("[YaOpt-Probe]   " + names[i].PadRight(16) +
						Ms(row.Self).PadLeft(8) + " ms  " + row.Calls.ToString().PadLeft(8) + " calls  " +
						Us(row.Self, row.Calls).PadLeft(8) + " us/call  " + share.ToString("F1").PadLeft(5) + "%  max " +
						(row.Max / _perMs * 1000.0).ToString("F1") + " us");
				}
			}

			var jobs = _threadPatherJobs;
			if (jobs != null)
			{
				var all = DefDatabase<JobDef>.AllDefsListForReading;
				var indices = new List<int>();
				long total = 0;
				for (var i = 0; i < jobs.Length; i++)
				{
					if (jobs[i].Calls == 0)
						continue;
					indices.Add(i);
					total += jobs[i].Self;
				}
				indices.Sort((a, b) => jobs[b].Self.CompareTo(jobs[a].Self));
				if (indices.Count > 0)
				{
					sb.AppendLine("[YaOpt-Probe] PATHER BY JOB DEF (self time, top 10):");
					sb.AppendLine("[YaOpt-Probe]   job def                       self   calls  us/call  selfmax   share");
					for (var i = 0; i < indices.Count && i < 10; i++)
					{
						var index = indices[i];
						var row = jobs[index];
						var name = index < all.Count ? all[index].defName : "index" + index;
						var share = total > 0 ? row.Self * 100.0 / total : 0.0;
						sb.AppendLine("[YaOpt-Probe]   " + name.PadRight(26) + Ms(row.Self).PadLeft(8) +
							row.Calls.ToString().PadLeft(8) + Us(row.Self, row.Calls).PadLeft(9) +
							(row.SelfMax / _perMs * 1000.0).ToString("F1").PadLeft(9) +
							share.ToString("F1").PadLeft(8) + "%");
					}
				}
			}

			var pawns = _threadPatherPawns;
			if (pawns != null && pawns.Count > 0)
			{
				var rows = new List<KeyValuePair<Pawn, PawnCost>>(pawns);
				rows.Sort((a, b) => b.Value.Ticks.CompareTo(a.Value.Ticks));
				sb.AppendLine("[YaOpt-Probe] TOP PATHING PAWNS (pather inclusive, top 8):");
				for (var i = 0; i < rows.Count && i < 8; i++)
				{
					var pawn = rows[i].Key;
					var cost = rows[i].Value;
					var label = pawn == null || pawn.Destroyed ? "(gone)" : pawn.LabelShort;
					sb.AppendLine("[YaOpt-Probe]   " + label.PadRight(22) +
						Ms(cost.Ticks).PadLeft(8) + " ms  " + cost.Calls.ToString().PadLeft(8) + " ticks  " +
						Us(cost.Ticks, cost.Calls).PadLeft(8) + " us/tick");
				}
			}

			var outcomes = _patherOutcomes;
			if (outcomes != null)
			{
				sb.AppendLine("[YaOpt-Probe] PATHER OUTCOMES (exits inside PatherTick): arrived=" +
					outcomes[(int)PatherOutcome.Arrived] + " failed=" + outcomes[(int)PatherOutcome.Failed] +
					" reset=" + outcomes[(int)PatherOutcome.Reset]);
			}

			var requests = _patherRequestOutcomes;
			if (requests != null)
			{
				sb.AppendLine("[YaOpt-Probe] PATHER REQUEST STATES (poll outcomes): pending=" +
					requests[(int)PatherRequestOutcome.Pending] + " ready-found=" +
					requests[(int)PatherRequestOutcome.ReadyFound] + " ready-failed=" +
					requests[(int)PatherRequestOutcome.ReadyFailed] + " invalid=" +
					requests[(int)PatherRequestOutcome.InvalidPath]);
			}

			var replan = _patherReplanSites;
			if (replan != null)
			{
				var names = new[] { "AlreadyReachable", "NoDestination", "NoPath", "TargetMoved", "LoopChecks" };
				sb.AppendLine("[YaOpt-Probe] PATHER REPLAN SITES (predicate checks reached):");
				for (var i = 0; i < replan.Length && i < names.Length; i++)
				{
					if (replan[i] == 0)
						continue;
					sb.AppendLine("[YaOpt-Probe]   " + names[i].PadRight(20) +
						replan[i].ToString().PadLeft(10) + " hits");
				}
			}

			AppendPatherCountTable(sb, "PATHER ENTER SEGMENTS", _patherEnterSegments,
				new[] { "BlockingBuilding", "DoorWait", "ClamorFilth", "OldDoorRope", "Arrival", "SetupNext" }, 6);
			AppendPatherCountTable(sb, "PATHER COLLISION PHASES", _patherCollideSegments,
				new[] { "Gate", "Lookup", "Outside" }, 3);

			AppendPatherBuckets(sb, "PATHER STEP COST (nextCellCostTotal, ticks per cell)",
				_patherStepCosts, new[] { "<=13 jog", "<=20", "<=30", "<=50 walk", "<=60 amble", ">60" });
			AppendPatherBuckets(sb, "PATHER MOVESPEED LATENCY (TicksPerMove body)",
				_patherMoveSpeedLatency, new[] { "<1us", "1-2us", "2-4us", "4-8us", "8-16us", ">=16us" });

			var latency = _patherMoveSpeedLatency;
			if (latency != null)
			{
				long total = 0;
				long fast = 0;
				for (var i = 0; i < latency.Length; i++)
				{
					total += latency[i];
					if (i < 2)
						fast += latency[i];
				}
				if (total > 0)
				{
					sb.AppendLine("[YaOpt-Probe]   -- under 2us: " + Share(fast, total) + " of " +
						total + " reads (a cache hit returns here; a miss lands in the upper rows)");
				}
			}

			var steps = _patherStepCosts;
			if (steps != null)
			{
				long total = 0;
				long shortSteps = 0;
				for (var i = 0; i < steps.Length; i++)
				{
					total += steps[i];
					if (i < 2)
						shortSteps += steps[i];
				}
				if (total > 0)
				{
					sb.AppendLine("[YaOpt-Probe]   -- <=20 ticks: " + Share(shortSteps, total) + " of " +
						total + " cells (only these can hit a 20-tick stat window)");
				}
			}

			var dangerCalls = _patherDangerCalls;
			if (dangerCalls != null && dangerCalls[0] > 0)
			{
				var hits = _patherDangerHits;
				sb.AppendLine("[YaOpt-Probe] PATHER LOOKAHEAD DANGER: " + dangerCalls[0] +
					" calls, " + (hits == null ? 0 : hits[0]) + " hit (" +
					(hits == null ? "0.0" : (hits[0] * 100.0 / dangerCalls[0]).ToString("F1")) + "%)");
			}
		}
	}

	// Outcome counters, gated on PatherTick being on the stack so StartPath's PatherFailed and the
	// gravship controller's ResetToCurrentPosition stay out of the tick-boundary figures.

	[HarmonyPatch(typeof(Pawn_PathFollower), "PatherArrived")]
	internal static class Probe_PatherArrived
	{
		static void Prefix()
		{
			if (AiTickProbe.InPatherTick())
				AiTickProbe.RecordPatherOutcome(PatherOutcome.Arrived);
		}
	}

	[HarmonyPatch(typeof(Pawn_PathFollower), "PatherFailed")]
	internal static class Probe_PatherFailed
	{
		static void Prefix()
		{
			if (AiTickProbe.InPatherTick())
				AiTickProbe.RecordPatherOutcome(PatherOutcome.Failed);
		}
	}

	[HarmonyPatch(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.ResetToCurrentPosition))]
	internal static class Probe_PatherReset
	{
		static void Prefix()
		{
			if (AiTickProbe.InPatherTick())
				AiTickProbe.RecordPatherOutcome(PatherOutcome.Reset);
		}
	}

	[HarmonyPatch(typeof(Pawn_PathFollower), "NeedNewPath")]
	internal static class Probe_PatherReplanSites
	{
		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			return AiTickProbe.PatherReplanTranspiler(instructions);
		}
	}

	[HarmonyPatch(typeof(Pawn_PathFollower), "TryEnterNextPathCell")]
	internal static class Probe_PatherEnterSegments
	{
		static void Prefix()
		{
			AiTickProbe.BeginPatherSegments(PatherSegKind.Enter);
		}

		static void Postfix()
		{
			AiTickProbe.EndPatherSegments(PatherSegKind.Enter);
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			return AiTickProbe.PatherEnterTranspiler(instructions);
		}
	}

	[HarmonyPatch(typeof(Pawn_PathFollower), "WillCollideWithPawnAt")]
	internal static class Probe_PatherCollidePhases
	{
		// The transpiler tags both call sites unconditionally, so an out-of-tick call would
		// otherwise be split into Gate/Lookup and become indistinguishable from the tick-boundary
		// rows. Mark those calls as skipped so the injected markers do nothing, then time the
		// whole call as a single Outside row.
		[ThreadStatic] private static long _outsideStart;

		static void Prefix()
		{
			var outside = !AiTickProbe.InPatherTick();
			AiTickProbe.SetPatherCollideSkipped(outside);
			if (outside)
				_outsideStart = Stopwatch.GetTimestamp();
			else
				AiTickProbe.BeginPatherSegments(PatherSegKind.Collide);
		}

		static void Postfix()
		{
			if (_outsideStart != 0)
			{
				AiTickProbe.RecordPatherCollideOutside(Stopwatch.GetTimestamp() - _outsideStart);
				_outsideStart = 0;
			}
			else
			{
				AiTickProbe.EndPatherSegments(PatherSegKind.Collide);
			}
			AiTickProbe.SetPatherCollideSkipped(false);
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			return AiTickProbe.PatherCollideTranspiler(instructions);
		}
	}

	[HarmonyPatch(typeof(PawnUtility), nameof(PawnUtility.KnownDangerAt))]
	internal static class Probe_PatherDanger
	{
		static void Postfix(bool __result)
		{
			if (AiTickProbe.InPatherTick())
				AiTickProbe.RecordPatherDanger(__result);
		}
	}

	// Arrival is split from entry because it is the one place where the pather does job-system work.
	// profile13 showed the pair as 28% of everything the game profiler charged to
	// TryEnterNextPathCell, and a total is all it can show: the parent row cannot say whether the
	// time was the arrival bookkeeping or the toil that started behind it.
	[HarmonyPatch(typeof(Pawn_PathFollower), "PatherArrived")]
	internal static class Probe_PatherArrivedFrame
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.PatherArrived);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.PatherArrived, __state);
		}
	}

	// Notify_PatherArrived is virtual but has no vanilla override, so patching the base catches every
	// vanilla driver. A mod override would callvirt its own copy and be missed; that is left as a
	// known limit rather than patching every JobDriver subclass in the save.
	[HarmonyPatch(typeof(JobDriver), nameof(JobDriver.Notify_PatherArrived))]
	internal static class Probe_PatherToilStart
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.PatherToilStart);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.PatherToilStart, __state);
		}
	}
}
#endif
