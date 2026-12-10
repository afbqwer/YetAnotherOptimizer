#if YAOPT_AI_PROBE
// Pawn pathfinding probe. Compiled only with the same switch as AiTickProbe:
//
//   dotnet build Source/YaOpt.sln -c Release -p:YaOptAiProbe=true
//
// This file deliberately adds no second timing framework. Every method-level frame uses
// AiTickProbe.Begin/End, so a pather frame opened inside a driver tick is subtracted from
// that driver's self time instead of being reported on top of it.
//
// Collision checks and TicksPerMove are wall-clock splits, not frames. Only the three
// tagged call sites inside PatherTick belong to its self time. The Outside row covers
// calls from StartPath, IsNextCellWalkable, NeedNewPath and SetupMoveIntoNextCell: some
// are inside child frames, some are outside the root entirely, so it must never be added
// to PatherTick self. TicksPerMove has callers beyond pather (UI, stat inspection), so
// its row is an upper bound, not a pather-exclusive attribution. Neither may be summed
// into a total.
//
// The collision site tags are the only IL rewrite here. PatherTick calls WillCollideWithPawnAt
// three times; a plain method patch sees one anonymous lump. A void call before each site
// records which one ran. A shape mismatch leaves the method untouched and warns once.
//
// Engine-side A* work (PathFinderJob.Execute, PathFinderMapData.GatherData) is intentionally
// not probed here. Those methods are already replaced by false prefixes from the pathfinding
// optimisations and run on worker threads, where this ThreadStatic ledger does not apply.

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
	internal enum PatherCollisionSite : byte
	{
		// PatherTick L224: pawn's own cell, forceOnlyStanding + useId.
		CurrentCell = 0,
		// PatherTick L292: PeekNextCells lookahead for danger/collision.
		Lookahead = 1,
		// PatherTick L317: cachedWillCollideNextCell.
		NextCell = 2,
		// Calls from StartPath / IsNextCellWalkable / NeedNewPath / SetupMoveIntoNextCell,
		// i.e. anywhere outside the three tagged sites in PatherTick.
		Outside = 3,
		Count = 4
	}

	internal static partial class AiTickProbe
	{
		private struct PatherCollisionLedger
		{
			public long Calls;
			public long Self;
			public long Hits;
			public long Max;
		}

		[ThreadStatic] private static PatherCollisionLedger[] _threadPatherCollisions;
		[ThreadStatic] private static int _patherCollisionSite;
		[ThreadStatic] private static int _patherCollisionDepth;
		[ThreadStatic] private static long _patherCollisionStart;
		// A tagged site means something only while PatherTick is on the stack. The same tick
		// can call StartPath / IsNextCellWalkable after PatherTick set a tag; the depth guard
		// forces those calls into Outside instead of inheriting the stale tag.
		[ThreadStatic] private static int _patherRootDepth;

		private static PatherCollisionLedger[] PatherCollisions()
		{
			var table = _threadPatherCollisions;
			if (table == null || table.Length < (int)PatherCollisionSite.Count)
			{
				table = new PatherCollisionLedger[(int)PatherCollisionSite.Count];
				_threadPatherCollisions = table;
			}
			return table;
		}

		// Called from EnterTick and Reset, so a throwing pather frame cannot leak a tag into the
		// next tick. The site is set again by the transpiler at every instrumented call.
		internal static void ResetPatherTickState()
		{
			_patherCollisionSite = (int)PatherCollisionSite.Outside;
			_patherCollisionDepth = 0;
			_patherCollisionStart = 0;
			_patherRootDepth = 0;
		}

		internal static void ResetPather()
		{
			var table = _threadPatherCollisions;
			if (table != null)
				Array.Clear(table, 0, table.Length);
			ResetPatherTickState();
			ResetPatherDetails();
		}

		internal static bool InPatherTick()
		{
			return _patherRootDepth > 0;
		}

		// Void, one int argument: safe to insert immediately before a call whose own arguments
		// are already on the stack. The tag call consumes only the site id it pushes itself.
		internal static void PatherSite(int site)
		{
			_patherCollisionSite = site;
		}

		// Child methods that call WillCollideWithPawnAt outside PatherTick must not inherit the
		// last site the transpiler set. Their prefixes call this before opening their frame.
		internal static void MarkPatherOutside()
		{
			_patherCollisionSite = (int)PatherCollisionSite.Outside;
		}

		internal static void EnterPatherTickFrame()
		{
			_patherRootDepth++;
		}

		internal static void ExitPatherTickFrame()
		{
			if (_patherRootDepth > 0)
				_patherRootDepth--;
		}

		internal static void BeginPatherCollision()
		{
			// StartPath, IsNextCellWalkable and DrawDebugGUI call this outside PatherTick.
			// Without the guard they inherit whatever site the last tagged call left behind.
			if (_patherRootDepth == 0)
				_patherCollisionSite = (int)PatherCollisionSite.Outside;
			if (_patherCollisionDepth++ == 0)
				_patherCollisionStart = Stopwatch.GetTimestamp();
		}

		internal static void EndPatherCollision(bool hit)
		{
			if (_patherCollisionDepth <= 0)
				return;
			if (--_patherCollisionDepth != 0 || _patherCollisionStart == 0)
				return;
			var ticks = Stopwatch.GetTimestamp() - _patherCollisionStart;
			var site = _patherCollisionSite;
			if (site < 0 || site >= (int)PatherCollisionSite.Count)
				site = (int)PatherCollisionSite.Outside;
			var table = PatherCollisions();
			var row = table[site];
			row.Calls++;
			row.Self += ticks;
			if (hit)
				row.Hits++;
			if (ticks > row.Max)
				row.Max = ticks;
			// Ledger is a struct, so the mutation above is a copy. Write it back.
			table[site] = row;
			_patherCollisionStart = 0;
		}

		internal static void RecordPatherMoveSpeed(long ticks)
		{
			AddBody(AiProbeBucket.PatherMoveSpeed, ticks);
			RecordPatherMoveSpeedLatency(ticks);
		}

		internal static void WarnPather(string message)
		{
			YaOptMod.Warning("[YaOpt-Probe] pather: " + message + "; vanilla behaviour kept");
		}

		// All sites are located before anything is inserted. A partial match leaves the method
		// as it was; labels and exception blocks move to the first inserted instruction.
		internal static IEnumerable<CodeInstruction> PatherSiteTranspiler(IEnumerable<CodeInstruction> instructions)
		{
			var list = new List<CodeInstruction>(instructions);
			var collide = AccessTools.Method(typeof(Pawn_PathFollower), "WillCollideWithPawnAt",
				new[] { typeof(IntVec3), typeof(bool), typeof(bool) });
			var tag = AccessTools.Method(typeof(AiTickProbe), nameof(PatherSite));
			if (collide == null || tag == null)
			{
				WarnPather("collision site tag could not resolve WillCollideWithPawnAt or PatherSite");
				return list;
			}

			var sites = new List<int>(4);
			for (var i = 0; i < list.Count; i++)
			{
				var code = list[i];
				if (code.opcode != OpCodes.Call && code.opcode != OpCodes.Callvirt)
					continue;
				if (Equals(code.operand, collide))
					sites.Add(i);
			}

			// The site ids are positional: fewer than three would silently relabel the
			// remaining calls, so any count other than three is a fallback.
			if (sites.Count != 3)
			{
				WarnPather("collision site tag found " + sites.Count +
					" WillCollideWithPawnAt calls, expected exactly 3");
				return list;
			}

			for (var s = sites.Count - 1; s >= 0; s--)
			{
				var at = sites[s];
				var original = list[at];
				var siteId = s == 0 ? (int)PatherCollisionSite.CurrentCell :
					s == 1 ? (int)PatherCollisionSite.Lookahead : (int)PatherCollisionSite.NextCell;

				var ldc = new CodeInstruction(OpCodes.Ldc_I4, siteId);
				ldc.labels.AddRange(original.labels);
				ldc.blocks.AddRange(original.blocks);
				original.labels.Clear();
				original.blocks.Clear();

				list.Insert(at, new CodeInstruction(OpCodes.Call, tag));
				list.Insert(at, ldc);
			}
			return list;
		}

		private static void AppendPather(StringBuilder sb, Ledger[] buckets, Ledger root, int pawnCount)
		{
			if (root.Calls == 0)
				return;

			sb.AppendLine("[YaOpt-Probe] PATHFINDER LEDGER (" + WindowTicks + " ticks, " +
				pawnCount + " pawns):");
			AppendPatherRow(sb, "PatherTick", buckets[(int)AiProbeBucket.PatherTick]);
			AppendPatherRow(sb, "Unstuck", buckets[(int)AiProbeBucket.PatherUnstuck]);
			AppendPatherRow(sb, "NeedNewPath", buckets[(int)AiProbeBucket.PatherNeedNewPath]);
			AppendPatherRow(sb, "Request", buckets[(int)AiProbeBucket.PatherRequest]);
			AppendPatherRow(sb, "StartPath", buckets[(int)AiProbeBucket.PatherStartPath]);
			AppendPatherRow(sb, "GetPath", buckets[(int)AiProbeBucket.PatherGetPath]);
			AppendPatherRow(sb, "EnterCell", buckets[(int)AiProbeBucket.PatherEnterCell]);
			AppendPatherRow(sb, "SetupCell", buckets[(int)AiProbeBucket.PatherSetupCell]);
			AppendPatherRow(sb, "CellCost", buckets[(int)AiProbeBucket.PatherCellCost]);
			AppendPatherRow(sb, "GridCost", buckets[(int)AiProbeBucket.PatherGridCost]);
			AppendPatherRow(sb, "MoveSpeed", buckets[(int)AiProbeBucket.PatherMoveSpeed]);
			AppendPatherRow(sb, "Arrived", buckets[(int)AiProbeBucket.PatherArrived]);
			AppendPatherRow(sb, "ToilStart", buckets[(int)AiProbeBucket.PatherToilStart]);

			var table = _threadPatherCollisions;
			if (table != null)
			{
				var names = new[] { "CurrentCell", "Lookahead", "NextCell", "Outside" };
				sb.AppendLine("[YaOpt-Probe] PATHER COLLISIONS (site calls ms us/call hit% max_us):");
				for (var i = 0; i < names.Length && i < table.Length; i++)
				{
					var row = table[i];
					if (row.Calls == 0)
						continue;
					sb.AppendLine("[YaOpt-Probe]   " + names[i] + " " + row.Calls + " " +
						Ms(row.Self) + " " + Us(row.Self, row.Calls) + " " +
						(row.Hits * 100.0 / row.Calls).ToString("F1") + " " +
						(row.Max / _perMs * 1000.0).ToString("F1"));
				}
			}

			var perTick = root.Inclusive / _perMs / WindowTicks;
			var perPawnTick = pawnCount > 0 ? root.Inclusive / _perMs * 1000.0 / pawnCount / WindowTicks : 0.0;
			long collisionCalls = 0;
			if (table != null)
			{
				for (var i = 0; i < table.Length; i++)
					collisionCalls += table[i].Calls;
			}
			var collisionsPerPawnTick = pawnCount > 0
				? collisionCalls / (double)pawnCount / WindowTicks : 0.0;
			var requestsPerPawnTick = pawnCount > 0
				? buckets[(int)AiProbeBucket.PatherRequest].Calls / (double)pawnCount / WindowTicks : 0.0;
			sb.AppendLine("[YaOpt-Probe] PATHER SCALE: " + perTick.ToString("F3") + " ms/tick, " +
				perPawnTick.ToString("F2") + " us/pawn-tick, " +
				collisionsPerPawnTick.ToString("F2") + " collisions/pawn-tick, " +
				requestsPerPawnTick.ToString("F3") + " requests/pawn-tick");
			AppendPatherDetails(sb, pawnCount);
		}

		private static void AppendPatherRow(StringBuilder sb, string name, Ledger ledger)
		{
			if (ledger.Calls == 0)
				return;
			sb.AppendLine("[YaOpt-Probe]   " + name + " " + Ms(ledger.Self) + " ms self " +
				Ms(ledger.Inclusive) + " ms incl " + ledger.Calls + " calls " +
				Us(ledger.Inclusive, ledger.Calls) + " us/call " +
				(ledger.Max / _perMs * 1000.0).ToString("F1") + " us max");
		}
	}

	// Root frame. The shape tag records whether the pawn was already moving when the tick
	// opened; end-of-tick state is deliberately not read, because the body may have arrived.
	[HarmonyPatch(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.PatherTick))]
	internal static class Probe_PatherTick
	{
		static void Prefix(Pawn_PathFollower __instance, out AiTickProbe.Frame __state)
		{
			AiTickProbe.EnterPatherTickFrame();
			AiTickProbe.Begin(out __state, AiProbeBucket.PatherTick);
			__state.Shape = __instance.Moving ? (byte)1 : (byte)0;
			// Snapshot the job before the body runs: PatherArrived/Failed can start a new job
			// before the postfix reads it. Pawn.CurJobDef is a two-property chain, but this is
			// outside the timed region only in the sense that End() excludes the prefix; the
			// prefix itself is inside inclusive. It is a few ns on a 300 ns frame.
			var pawn = __instance.pawn;
			var job = pawn != null ? pawn.CurJob : null;
			__state.JobDefIndex = job != null && job.def != null ? job.def.index : -1;
		}

		static void Postfix(Pawn_PathFollower __instance, AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			var inclusive = AiTickProbe.End(AiProbeBucket.PatherTick, __state);
			AiTickProbe.ExitPatherTickFrame();
			AiTickProbe.RecordPatherEntry(__instance.pawn, __state.JobDefIndex, __state.Shape,
				AiTickProbe.LastSelf(), inclusive);
		}
	}

	// Tags the three call sites inside PatherTick. Harmony allows a second patch class on the
	// same method; the transpiler only adds void calls and does not change the argument stack.
	[HarmonyPatch(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.PatherTick))]
	internal static class Probe_PatherCollisionSites
	{
		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			return AiTickProbe.PatherSiteTranspiler(instructions);
		}
	}

	[HarmonyPatch(typeof(Pawn_PathFollower), "WillCollideWithPawnAt")]
	internal static class Probe_PatherCollision
	{
		static void Prefix()
		{
			AiTickProbe.BeginPatherCollision();
		}

		static void Postfix(bool __result)
		{
			AiTickProbe.EndPatherCollision(__result);
		}
	}

	[HarmonyPatch(typeof(CellFinder), nameof(CellFinder.TryFindBestPawnStandCell))]
	internal static class Probe_PatherUnstuck
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.PatherUnstuck);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.PatherUnstuck, __state);
		}
	}

	[HarmonyPatch(typeof(Pawn_PathFollower), "NeedNewPath")]
	internal static class Probe_PatherNeedNewPath
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.MarkPatherOutside();
			AiTickProbe.Begin(out __state, AiProbeBucket.PatherNeedNewPath);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.PatherNeedNewPath, __state);
		}
	}

	[HarmonyPatch(typeof(Pawn_PathFollower), "SetNewPathRequest")]
	internal static class Probe_PatherSetRequest
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.PatherRequest);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.PatherRequest, __state);
		}
	}

	[HarmonyPatch(typeof(Pawn_PathFollower), "TrySetNewPathRequest")]
	internal static class Probe_PatherTrySetRequest
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.PatherRequest);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.PatherRequest, __state);
		}
	}

	// StartPath is called from an interval action when a chase toil re-issues its destination, not
	// only from PatherTick. The frame is nested, so it is taken out of whichever caller opened it;
	// the interval table reads it as the Path column, which is what separates "the chase repaths
	// every interval" from "the action itself is expensive".
	[HarmonyPatch(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.StartPath))]
	internal static class Probe_PatherStartPath
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.PatherStartPath);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.PatherStartPath, __state);
		}
	}

	[HarmonyPatch(typeof(PathRequest), nameof(PathRequest.TryGetPath))]
	internal static class Probe_PatherGetPath
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.PatherGetPath);
		}

		// TryGetPath is polled every tick. Only a ready result is a completed request; counting
		// every call would make "pending" proportional to path length instead of request latency.
		static void Postfix(PathRequest __instance, bool __result, PawnPath outPath, AiTickProbe.Frame __state)
		{
			if (!__result)
				AiTickProbe.RecordPatherRequest(PatherRequestOutcome.Pending);
			else if (!__instance.Found.HasValue || __instance.Found.Value)
				AiTickProbe.RecordPatherRequest(outPath != null && outPath.Found
					? PatherRequestOutcome.ReadyFound : PatherRequestOutcome.InvalidPath);
			else
				AiTickProbe.RecordPatherRequest(PatherRequestOutcome.ReadyFailed);

			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.PatherGetPath, __state);
		}
	}

	[HarmonyPatch(typeof(Pawn_PathFollower), "TryEnterNextPathCell")]
	internal static class Probe_PatherEnterCell
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.MarkPatherOutside();
			AiTickProbe.Begin(out __state, AiProbeBucket.PatherEnterCell);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.PatherEnterCell, __state);
		}
	}

	[HarmonyPatch(typeof(Pawn_PathFollower), "SetupMoveIntoNextCell")]
	internal static class Probe_PatherSetupCell
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.MarkPatherOutside();
			AiTickProbe.Begin(out __state, AiProbeBucket.PatherSetupCell);
		}

		static void Postfix(Pawn_PathFollower __instance, AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.PatherSetupCell, __state);
			// nextCellCostTotal is the ticks this cell will take. Its distribution decides whether
			// a time-windowed stat cache can ever hit: a window shorter than one cell never sees
			// the same pawn twice before it expires.
			AiTickProbe.RecordPatherStepCost(__instance.nextCellCostTotal);
		}
	}

	// The static two-argument overload owns the real cost work; the one-argument instance
	// wrapper only forwards to it. Patching the wrapper would hide the recursion in
	// locomotionUrgencySameAs from the inclusive total.
	[HarmonyPatch(typeof(Pawn_PathFollower), "CostToMoveIntoCell",
		new[] { typeof(Pawn), typeof(IntVec3) })]
	internal static class Probe_PatherCellCost
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.PatherCellCost);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.PatherCellCost, __state);
		}
	}

	// CalculatedCostAt is public virtual. No vanilla override exists, but a mod subclass
	// that overrides it will bypass this base-method patch at its callvirt sites, leaving
	// this bucket empty. Kept as a known limit instead of patching unknown subclasses.
	[HarmonyPatch(typeof(Verse.AI.PathGrid), nameof(Verse.AI.PathGrid.CalculatedCostAt))]
	internal static class Probe_PatherGridCost
	{
		static void Prefix(out AiTickProbe.Frame __state)
		{
			AiTickProbe.Begin(out __state, AiProbeBucket.PatherGridCost);
		}

		static void Postfix(AiTickProbe.Frame __state)
		{
			if (!AiTickProbe.IsOpen(__state))
				return;
			AiTickProbe.End(AiProbeBucket.PatherGridCost, __state);
		}
	}

	// Recorded as a wall-clock body, not a frame: TicksPerMove has many callers besides
	// pather (UI, stat inspection), so the row is an upper bound on the move-speed cost
	// visible inside pather, not a pather-exclusive attribution.
	[HarmonyPatch(typeof(Pawn), "TicksPerMove")]
	internal static class Probe_PatherMoveSpeed
	{
		static void Prefix(out long __state)
		{
			__state = Stopwatch.GetTimestamp();
		}

		static void Postfix(long __state)
		{
			if (__state == 0)
				return;
			AiTickProbe.RecordPatherMoveSpeed(Stopwatch.GetTimestamp() - __state);
		}
	}
}
#endif
