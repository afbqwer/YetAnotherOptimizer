#if YAOPT_AI_PROBE
// PathFinder wait probe: splits the per-tick main-thread stall at ForceCompleteScheduledJobs into
// its grid half and its path half, and measures the overlap window that any parallel schedule would
// need in order to hide either half.
//
//   dotnet build Source/YaOpt.sln -c Release -p:YaOptAiProbe=true
//
// Why this exists. The flame graph reports one blocked call worth ~17% of the frame and cannot see
// worker threads, so it cannot say whether the money is a full-map grid rebuild or the per-request
// A*, and it cannot say why a job that runs on every worker still costs the main thread its full
// duration. Three numbers per tick answer both questions at once:
//
//   SLACK   host time between the end of tick N-1's scheduling and tick N's first Complete. A job
//           scheduled at the end of a tick only has that tail to run in. SLACK near zero means
//           there was never an overlap window, so job wall time becomes main-thread wall time no
//           matter how many workers ran it. This is the "why parallel, yet heavy" answer.
//   WAIT    how long each half then blocked. grid and path are completed separately by the
//           OptPathJobCompletion prefix, so the split is free.
//   COUNT   how many jobs of each kind exist. Parallelism is min(workers, jobs), so a stage with
//           1.4 jobs per tick is not parallel at all regardless of worker count.
//
// It also records the lag-1 pairing: the wait at the head of tick N belongs to the jobs tick N-1
// scheduled, so the correlation table pairs wait with the previous record of the same map instead
// of the same record.
//
// Requirement: OptPathJobCompletion must be on; the split is taken inside that prefix. The CONFIG
// line prints the flag, and with it off both halves read zero rather than lying.
//
// Not probed here: PathFinderJob.Execute and PathGridDoorsBlockedJob.Execute run on worker threads
// and are already replaced by optimised job structs, so the path half is reported whole, doors plus
// A*. Splitting those two would need instrumentation inside the job bodies themselves, which
// changes the thing being measured.
//
// Overhead: two Stopwatch reads per PathFinderTick plus one per grid schedule, on the main thread.
// Nothing on worker threads, no allocation inside the tick.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Verse;
using Verse.AI;
using YaOpt.Patches;
using YaOpt.Settings;

namespace YaOpt.Helpers
{
	internal static class PathfinderWaitProbe
	{
		/// <summary>Ticks per dump window, matching the AI, precept and tick-list probes.</summary>
		internal const int WindowTicks = 600;

		/// <summary>Upper bound on PathFinderTick calls in one window. >1 map means >1 call per tick.</summary>
		private const int maxRecords = WindowTicks * 4;

		/// <summary>Thresholds used by the correlation table, in milliseconds.</summary>
		private const double stallMs = 4.0;
		private const double idleMs = 0.5;

		private static readonly double perMs = Stopwatch.Frequency / 1000.0;

		internal static bool Enabled = true;

		private struct Record
		{
			internal int MapId;
			// State inherited from the tick that scheduled the jobs being completed right now.
			internal int PathJobs;
			internal int GridJobs;
			internal int Lookup;
			internal int Deltas;
			// What this tick produced.
			internal int Requests;
			internal int NewGrid;
			internal int Recycle;
			// Timing, in Stopwatch ticks.
			internal int Slack;
			internal int GridWait;
			internal int PathWait;
			internal int Total;
			// What the tick resolved. A blocked tick resolves the jobs it just finished waiting for,
			// so nodes and wait belong to the same record.
			internal int Resolved;
			internal int Found;
			internal int Nodes;
			internal int MaxNodes;
		}

		internal sealed class FinderState
		{
			internal long LastPost;
			internal bool HasPost;
		}

		private static readonly ConditionalWeakTable<PathFinder, FinderState> states =
			new ConditionalWeakTable<PathFinder, FinderState>();

		private static readonly Record[] records = new Record[maxRecords];
		private static int count;
		private static int windowTicks;
		private static long frameTicks;
		private static long frameMax;
		private static int frameMaxAt;

		// The open tick. PathFinderTick is called from the main thread only, but each map has its own
		// finder, so everything that must survive to EndTick lives in these statics rather than a
		// stack frame (Harmony prefix and postfix cannot share a local).
		private static bool open;
		private static long openStart;
		private static int openMapId;
		private static int openPathJobs;
		private static int openGridJobs;
		private static int openLookup;
		private static int openDeltas;
		private static int openSlack;
		private static int curNewGrid;
		private static int curRecycle;
		private static long completeStart;
		private static long pathDone;
		private static int curPathWait;
		private static int curGridWait;
		private static int curResolved;
		private static int curFound;
		private static int curNodes;
		private static int curMaxNodes;

		internal static void BeginTick(PathFinder finder)
		{
			if (!Enabled)
				return;

			var now = Stopwatch.GetTimestamp();
			var state = states.GetOrCreateValue(finder);
			var map = finder.map;
			var mapData = finder.mapData;

			openStart = now;
			openMapId = map != null ? map.uniqueID : -1;
			openPathJobs = finder.scheduledPathJobs.Count;
			openGridJobs = finder.scheduledGridJobs.Count;
			openLookup = finder.gridJobLookup.Count;
			openDeltas = mapData.cellDeltas.Count + mapData.cellRectDeltas.Count;
			openSlack = state.HasPost ? (int)(now - state.LastPost) : -1;
			curNewGrid = 0;
			curRecycle = 0;
			curPathWait = 0;
			curGridWait = 0;
			curResolved = 0;
			curFound = 0;
			curNodes = 0;
			curMaxNodes = 0;
			completeStart = 0;
			pathDone = 0;
			open = true;
		}

		internal static void EndTick(PathFinder finder)
		{
			if (!open)
				return;
			open = false;
			if (finder.disposed)
				return;

			var now = Stopwatch.GetTimestamp();
			var state = states.GetOrCreateValue(finder);
			state.LastPost = now;
			state.HasPost = true;

			if (count >= records.Length)
				return;

			Record record;
			record.MapId = openMapId;
			record.PathJobs = openPathJobs;
			record.GridJobs = openGridJobs;
			record.Lookup = openLookup;
			record.Deltas = openDeltas;
			record.Requests = finder.scheduledPathJobs.Count;
			record.NewGrid = curNewGrid;
			record.Recycle = curRecycle;
			record.Slack = openSlack;
			record.GridWait = curGridWait;
			record.PathWait = curPathWait;
			record.Total = (int)(now - openStart);
			record.Resolved = curResolved;
			record.Found = curFound;
			record.Nodes = curNodes;
			record.MaxNodes = curMaxNodes;
			records[count++] = record;
		}

		// Resolution happens on the main thread inside FinalizeRecyclePathJobData, i.e. in the same
		// tick that paid the wait. Nodes are the returned path length: a 90k-node result means the A*
		// walked the whole map and still found a path, a 0-node result means it walked it and failed.
		internal static void OnResolved(PawnPath path)
		{
			if (!open)
				return;
			curResolved++;
			if (path == null || !path.Found)
				return;
			curFound++;
			var nodes = path.NodesLeftCount;
			curNodes += nodes;
			if (nodes > curMaxNodes)
				curMaxNodes = nodes;
		}

		// Called from the OptPathJobCompletion prefix around each half, in that patch's own order.
		internal static void CompleteBegin()
		{
			if (open)
				completeStart = Stopwatch.GetTimestamp();
		}

		internal static void CompletePathDone()
		{
			if (open && completeStart != 0)
				pathDone = Stopwatch.GetTimestamp();
		}

		internal static void CompleteGridDone()
		{
			if (!open || completeStart == 0)
				return;
			var end = Stopwatch.GetTimestamp();
			var split = pathDone != 0 ? pathDone : completeStart;
			curPathWait = (int)(split - completeStart);
			curGridWait = (int)(end - split);
		}

		internal static void OnGridScheduled()
		{
			if (open)
				curNewGrid++;
		}

		internal static void OnGridRecycle()
		{
			if (open)
				curRecycle++;
		}

		internal static void FrameBegin(out long state)
		{
			state = Enabled ? Stopwatch.GetTimestamp() : 0;
		}

		internal static void FrameEnd(long state)
		{
			if (!Enabled || state == 0)
				return;

			var elapsed = Stopwatch.GetTimestamp() - state;
			frameTicks += elapsed;
			windowTicks++;
			if (elapsed > frameMax)
			{
				frameMax = elapsed;
				frameMaxAt = windowTicks;
			}

			if (windowTicks < WindowTicks)
				return;

			Dump();
			Reset();
		}

		private static void Reset()
		{
			count = 0;
			windowTicks = 0;
			frameTicks = 0;
			frameMax = 0;
			frameMaxAt = 0;
			open = false;
		}

		private static void Dump()
		{
			if (count == 0 || frameTicks == 0)
				return;

			try
			{
				var sb = new StringBuilder();
				var settings = YaOptGlobal.Settings;
				var mapCount = Find.Maps?.Count ?? 0;
				var pawnCount = 0;
				if (Find.Maps != null)
				{
					for (var i = 0; i < Find.Maps.Count; i++)
						pawnCount += Find.Maps[i].mapPawns?.AllPawnsCount ?? 0;
				}

				var cells = 0;
				if (Find.CurrentMap != null)
					cells = Find.CurrentMap.cellIndices.NumGridCells;
				var workers = UnityData.MaxJobWorkerCount;
				var batchVanilla = cells > 0 ? UnityData.GetIdealBatchCount(cells) : 0;
				var batchOurs = cells > 0 ? Verse_PathFinder_ScheduleGridJob.BatchCount(cells) : 0;

				sb.AppendLine("[YaOpt-Probe] ===== pf window " + windowTicks + " ticks | " + mapCount +
					" maps | " + pawnCount + " pawns =====");
				sb.AppendLine("[YaOpt-Probe] PFCONFIG: JobCompletion=" +
					Flag(settings?.OptPathJobCompletion) + " GridBatch=" + Flag(settings?.OptPathGridBatch) +
					" GatherFast=" + Flag(settings?.OptPathGatherFast) + " DoorsFast=" +
					Flag(settings?.OptPathDoorsJobFast) + " | workers=" + workers + " workerThreads=" +
					UnityData.MaxJobWorkerThreadCount + " | cells=" + cells + " | batches vanilla=" +
					batchVanilla + " ours=" + batchOurs + " | cells/batch ours=" +
					(batchOurs > 0 ? cells / batchOurs : 0));

				var frameMs = frameTicks / perMs;
				sb.AppendLine("[YaOpt-Probe] PFRAME: " + frameMs.ToString("F1") + " ms = " +
					(frameMs / windowTicks).ToString("F3") + " ms/tick | max " + Ms(frameMax) +
					" ms at tick " + frameMaxAt + " | PathFinderTick calls " + count);

				var total = new int[count];
				var gridWait = new int[count];
				var pathWait = new int[count];
				var slack = new int[count];
				var gridJobs = new int[count];
				for (var i = 0; i < count; i++)
				{
					total[i] = records[i].Total;
					gridWait[i] = records[i].GridWait;
					pathWait[i] = records[i].PathWait;
					slack[i] = records[i].Slack;
					gridJobs[i] = records[i].GridJobs;
				}

				long totalSum = 0, gridSum = 0, pathSum = 0;
				for (var i = 0; i < count; i++)
				{
					totalSum += total[i];
					gridSum += gridWait[i];
					pathSum += pathWait[i];
				}

				sb.AppendLine("[YaOpt-Probe] PFTICK: " + Ms(totalSum) + " ms (" +
					(totalSum * 100.0 / frameTicks).ToString("F1") + "% of frame) = " +
					(totalSum / perMs / windowTicks).ToString("F3") + " ms/tick | p50 " +
					Pct(total, 0.50) + " p90 " + Pct(total, 0.90) + " max " + Pct(total, 1.00) + " ms");

				AppendWait(sb, "grid", gridWait, gridSum, frameTicks);
				AppendWait(sb, "path", pathWait, pathSum, frameTicks);
				AppendSlack(sb, slack);

				// Wall time of each stage is slack plus the block that followed it. Slack is the tail
				// of the previous tick, so it is shared by both stages; report it once, not per stage.
				var gridWall = new long[count];
				var pathWall = new long[count];
				for (var i = 0; i < count; i++)
				{
					var shared = slack[i] > 0 ? slack[i] : 0;
					gridWall[i] = gridWait[i] + (long)shared;
					pathWall[i] = pathWait[i] + (long)shared;
				}
				sb.AppendLine("[YaOpt-Probe] PFSTAGE: grid wall p50 " + Ms(PctL(gridWall, 0.50)) +
					" p90 " + Ms(PctL(gridWall, 0.90)) + " | path wall p50 " + Ms(PctL(pathWall, 0.50)) +
					" p90 " + Ms(PctL(pathWall, 0.90)) + " ms");

				AppendCount(sb);
				AppendRequests(sb);
				AppendCorrelation(sb);
				AppendWorst(sb);

				sb.AppendLine("[YaOpt-Probe] PFNOTE: path half is doors+A* combined; worker-thread bodies " +
					"are not instrumented. Slack is schedule-end to next Complete and is per finder.");

				YaOptMod.Log(sb.ToString());
			}
			catch (Exception e)
			{
				YaOptMod.Warning("[YaOpt-Probe] pf dump failed: " + e.Message);
			}
		}

		private static void AppendWait(StringBuilder sb, string name, int[] values, long sum, long frame)
		{
			var stalls = 0;
			for (var i = 0; i < values.Length; i++)
			{
				if (values[i] / perMs >= stallMs)
					stalls++;
			}
			sb.AppendLine("[YaOpt-Probe] PFWAIT " + name + ": " + Ms(sum) + " ms (" +
				(sum * 100.0 / frame).ToString("F1") + "% of frame) = " +
				(sum / perMs / windowTicks).ToString("F3") + " ms/tick | p50 " + Pct(values, 0.50) +
				" p90 " + Pct(values, 0.90) + " max " + Pct(values, 1.00) + " ms | >=" + stallMs +
				"ms n=" + stalls);
		}

		private static void AppendSlack(StringBuilder sb, int[] values)
		{
			var known = new List<int>(values.Length);
			for (var i = 0; i < values.Length; i++)
			{
				if (values[i] >= 0)
					known.Add(values[i]);
			}
			if (known.Count == 0)
			{
				sb.AppendLine("[YaOpt-Probe] PFSLACK: no closed pair yet");
				return;
			}

			var arr = known.ToArray();
			Array.Sort(arr);
			var zero = 0;
			for (var i = 0; i < arr.Length; i++)
			{
				if (arr[i] / perMs < 0.05)
					zero++;
			}
			sb.AppendLine("[YaOpt-Probe] PFSLACK (schedule end -> next Complete): p10 " +
				Ms(arr[arr.Length / 10]) + " p50 " + Ms(arr[arr.Length / 2]) + " p90 " +
				Ms(arr[arr.Length * 9 / 10]) + " max " + Ms(arr[arr.Length - 1]) +
				" ms | <0.05ms n=" + zero + "/" + arr.Length + " (" +
				(zero * 100.0 / arr.Length).ToString("F1") + "%)");
		}

		// PathRequest.Resolve runs right after the wait, in the same tick, so nodes are the returned
		// path length: a full-map result means the A* walked everything and still found a way, zero
		// nodes means it walked everything and failed. Those two need different fixes.
		private static void AppendRequests(StringBuilder sb)
		{
			var resolved = 0;
			var found = 0;
			var stallTicks = 0;
			var stallNodes = 0;
			var stallFound = 0;
			var stallResolved = 0;
			var nodes = new List<int>(count);
			var maxNodes = 0;

			for (var i = 0; i < count; i++)
			{
				var record = records[i];
				resolved += record.Resolved;
				found += record.Found;
				if (record.Resolved > 0)
					nodes.Add(record.Nodes / record.Resolved);
				if (record.MaxNodes > maxNodes)
					maxNodes = record.MaxNodes;
				if (record.PathWait / perMs >= stallMs)
				{
					stallTicks++;
					stallResolved += record.Resolved;
					stallFound += record.Found;
					stallNodes += record.Nodes;
				}
			}

			sb.AppendLine("[YaOpt-Probe] PFREQ: resolved " + resolved + " | found " + found + " (" +
				Share(found, resolved) + ") | nodes/req p50 " + NodesPct(nodes) + " max " + maxNodes +
				" | on stall ticks (n=" + stallTicks + ") " + stallResolved + " resolved, " +
				Share(stallFound, stallResolved) + " found, mean nodes " +
				(stallResolved > 0 ? (stallNodes / (double)stallResolved).ToString("F1") : "-"));
		}

		private static string NodesPct(List<int> perRequestNodes)
		{
			if (perRequestNodes.Count == 0)
				return "-";
			var arr = perRequestNodes.ToArray();
			Array.Sort(arr);
			return arr[arr.Length / 2].ToString();
		}

		private static void AppendCount(StringBuilder sb)
		{
			var requests = new List<int>(count);
			var newGrid = new List<int>(count);
			var lookup = new List<int>(count);
			var deltas = new List<int>(count);
			var recycles = 0;
			var recycleEligible = 0;
			var requestTotal = 0;
			var newGridTotal = 0;
			var completedGrid = new List<int>(count);
			for (var i = 0; i < count; i++)
			{
				var record = records[i];
				requests.Add(record.Requests);
				newGrid.Add(record.NewGrid);
				lookup.Add(record.Lookup);
				deltas.Add(record.Deltas);
				completedGrid.Add(record.GridJobs);
				requestTotal += record.Requests;
				newGridTotal += record.NewGrid;
				recycles += record.Recycle;
				if (record.Requests > 0 || record.Recycle > 0)
					recycleEligible++;
			}

			sb.AppendLine("[YaOpt-Probe] PFCOUNT: requests " + (requestTotal / (double)count).ToString("F2") +
				"/tick (p50 " + PctRaw(requests, 0.50) + " max " + PctRaw(requests, 1.00) + ") | new grid " +
				(newGridTotal / (double)count).ToString("F2") + "/tick | completed grid p50 " +
				PctRaw(completedGrid, 0.50) + " max " + PctRaw(completedGrid, 1.00) + " | recycle " + recycles + "/" +
				recycleEligible + " work-ticks | lookup p50 " + PctRaw(lookup, 0.50) + " max " +
				PctRaw(lookup, 1.00) + " | deltas p50 " + PctRaw(deltas, 0.50) + " max " +
				PctRaw(deltas, 1.00));

			// Parallelism of each stage is min(workers, jobs), so the job count per tick is the number
			// that matters, not the worker count.
			sb.AppendLine("[YaOpt-Probe] PFSCALE: path cap = min(workers=" +
				UnityData.MaxJobWorkerCount + ", requests/tick=" +
				(requestTotal / (double)count).ToString("F2") + ") | grid cap = min(workers, new grid/tick=" +
				(newGridTotal / (double)count).ToString("F2") + ")");
		}

		// Lag-1: the wait measured at the head of tick N belongs to the jobs tick N-1 scheduled.
		private static void AppendCorrelation(StringBuilder sb)
		{
			var hiGridPrev = new List<int>();
			var loGridPrev = new List<int>();
			var hiGridZero = 0;
			var hiGridOne = 0;
			var hiGridMany = 0;
			var hiPathPrev = new List<int>();
			var loPathPrev = new List<int>();

			for (var i = 1; i < count; i++)
			{
				if (records[i].MapId != records[i - 1].MapId)
					continue;
				var prev = records[i - 1];
				var grid = records[i].GridWait / perMs;
				var path = records[i].PathWait / perMs;
				if (grid >= stallMs)
				{
					hiGridPrev.Add(prev.NewGrid);
					if (prev.NewGrid == 0)
						hiGridZero++;
					else if (prev.NewGrid == 1)
						hiGridOne++;
					else
						hiGridMany++;
				}
				else if (grid < idleMs)
				{
					loGridPrev.Add(prev.NewGrid);
				}
				if (path >= stallMs)
					hiPathPrev.Add(prev.Requests);
				else if (path < idleMs)
					loPathPrev.Add(prev.Requests);
			}

			sb.AppendLine("[YaOpt-Probe] PFCAUSE grid: wait>=" + stallMs + "ms n=" + hiGridPrev.Count +
				" -> prev new grid 0=" + Share(hiGridZero, hiGridPrev.Count) + " 1=" +
				Share(hiGridOne, hiGridPrev.Count) + " 2+=" + Share(hiGridMany, hiGridPrev.Count) +
				" mean " + Mean(hiGridPrev) + " | wait<" + idleMs + "ms n=" + loGridPrev.Count +
				" -> prev new grid mean " + Mean(loGridPrev));

			sb.AppendLine("[YaOpt-Probe] PFCAUSE path: wait>=" + stallMs + "ms n=" + hiPathPrev.Count +
				" -> prev requests mean " + Mean(hiPathPrev) + " | wait<" + idleMs + "ms n=" +
				loPathPrev.Count + " -> prev requests mean " + Mean(loPathPrev));
		}

		private static void AppendWorst(StringBuilder sb)
		{
			var order = new int[count];
			for (var i = 0; i < count; i++)
				order[i] = i;
			Array.Sort(order, (a, b) => records[b].Total.CompareTo(records[a].Total));

			sb.AppendLine("[YaOpt-Probe] PFWORST (record total ms | grid | path | slack | requests | new grid | lookup | deltas):");
			var shown = 0;
			for (var i = 0; i < order.Length && shown < 6; i++)
			{
				var record = records[order[i]];
				if (record.Total / perMs < 1.0)
					break;
				sb.AppendLine("[YaOpt-Probe]   #" + order[i] + " " + Ms(record.Total) + " | " +
					Ms(record.GridWait) + " | " + Ms(record.PathWait) + " | " + Ms(record.Slack) + " | " +
					record.Requests + " | " + record.NewGrid + " | " + record.Lookup + " | " + record.Deltas);
				shown++;
			}
		}

		private static string Flag(OptimizationOption option)
		{
			// Applied, not Enabled: the CONFIG line must say which patch set is actually installed,
			// because a live edit does not re-apply patches until the next load.
			return option != null && option.Applied ? "on" : "off";
		}

		private static double Ms(long ticks)
		{
			return Math.Round(ticks / perMs, 3);
		}

		private static double Ms(int ticks)
		{
			return Math.Round(ticks / perMs, 3);
		}

		private static double Pct(int[] values, double p)
		{
			if (values.Length == 0)
				return 0;
			var copy = new int[values.Length];
			Array.Copy(values, copy, values.Length);
			Array.Sort(copy);
			var index = (int)(p * (copy.Length - 1) + 0.5);
			if (index < 0)
				index = 0;
			if (index >= copy.Length)
				index = copy.Length - 1;
			return Ms(copy[index]);
		}

		private static double Pct(List<int> values, double p)
		{
			return Pct(values.ToArray(), p);
		}

		// Counts, not Stopwatch ticks: percentile in raw units.
		private static int PctRaw(List<int> values, double p)
		{
			if (values.Count == 0)
				return 0;
			var arr = values.ToArray();
			Array.Sort(arr);
			var index = (int)(p * (arr.Length - 1) + 0.5);
			if (index < 0)
				index = 0;
			if (index >= arr.Length)
				index = arr.Length - 1;
			return arr[index];
		}

		private static long PctL(long[] values, double p)
		{
			if (values.Length == 0)
				return 0;
			var copy = new long[values.Length];
			Array.Copy(values, copy, values.Length);
			Array.Sort(copy);
			var index = (int)(p * (copy.Length - 1) + 0.5);
			if (index < 0)
				index = 0;
			if (index >= copy.Length)
				index = copy.Length - 1;
			return copy[index];
		}

		private static string Mean(List<int> values)
		{
			if (values.Count == 0)
				return "-";
			var sum = 0;
			for (var i = 0; i < values.Count; i++)
				sum += values[i];
			return (sum / (double)values.Count).ToString("F2");
		}

		private static string Share(int part, int whole)
		{
			return whole > 0 ? (part * 100.0 / whole).ToString("F1") + "%" : "-";
		}
	}

	// The split. OptPathJobCompletion owns this method body, so the probe times inside that prefix
	// rather than stacking a second replacing prefix on the same method.
	[HarmonyPatch(typeof(PathFinder), nameof(PathFinder.PathFinderTick))]
	internal static class Probe_PathFinderTick
	{
		static void Prefix(PathFinder __instance)
		{
			PathfinderWaitProbe.BeginTick(__instance);
		}

		static void Postfix(PathFinder __instance)
		{
			PathfinderWaitProbe.EndTick(__instance);
		}
	}

	// Counts how many grid jobs a tick actually scheduled: the key set is reused across ticks, so
	// gridJobLookup already being populated means no job was scheduled at all.
	[HarmonyPatch(typeof(PathFinder), nameof(PathFinder.ScheduleGridJob))]
	internal static class Probe_PathGridScheduled
	{
		static void Postfix()
		{
			PathfinderWaitProbe.OnGridScheduled();
		}
	}

	// Only resolutions that happen inside PathFinderTick are recorded, so FindPathNow results (which
	// resolve synchronously on the caller's stack) stay out of the path-length distribution.
	[HarmonyPatch(typeof(PathRequest), nameof(PathRequest.Resolve))]
	internal static class Probe_PathResolved
	{
		static void Postfix(PawnPath p)
		{
			PathfinderWaitProbe.OnResolved(p);
		}
	}

	[HarmonyPatch(typeof(PathFinder), nameof(PathFinder.RecycleGridJobData))]
	internal static class Probe_PathGridRecycle
	{
		static void Prefix()
		{
			PathfinderWaitProbe.OnGridRecycle();
		}
	}

	// Window driver. DoSingleTick already carries the AI probe's window patch; a second stopwatch
	// pair on the same method is independent and costs about 40 ns per tick.
	[HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
	internal static class Probe_PathTickWindow
	{
		static void Prefix(out long __state)
		{
			PathfinderWaitProbe.FrameBegin(out __state);
		}

		static void Postfix(long __state)
		{
			PathfinderWaitProbe.FrameEnd(__state);
		}
	}
}
#endif
