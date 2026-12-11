#if YAOPT_REGION_PROBE
// Harmony entry points for RegionBfsProbe. See that file for the accounting rules.
//
// The anchors, in the order they fire during a rebuild:
//
//   TickManager.DoSingleTick                       the 600-tick window.
//   Map.MapUpdate                                  the frame denominator. Regions rebuild here, from
//                                                  Game.UpdatePlay, not from the tick.
//   RegionTraverser.BFSWorker.BreadthFirstTraverseWork
//                                                  the region walk: one bracket for all 60 call sites.
//   FloodFiller.FloodFill (Func<IntVec3,int,bool>) the cell walk. The Action, Action<int> and
//                                                  Func<bool> overloads all forward into it.
//   RegionTraverser.{FloodAndSetDistricts, FloodAndSetNewRegionIndex, WithinRegions,
//                    MarkRegionsBFS}              the wrapper around a traversal, used only to key
//                                                  the call; they are not timed (the core is).
//   RegionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms
//                                                  the rebuild frame. RebuildAllRegionsAndRooms is
//                                                  bracketed separately because it dirties the whole
//                                                  map before it reaches that frame.
//   RegionAndRoomUpdater.{RegenerateNewRegionsFromDirtyCells, CombineNewRegionsIntoContiguousGroups,
//                    CreateOrAttachToExistingDistricts, CombineNewAndReusedDistrictsIntoContiguousRooms,
//                    CreateOrAttachToExistingRooms, NotifyAffectedDistrictsAndRoomsAndUpdateTemperatureVacuum,
//                    FloodAndSetRooms}             the leaf phases. Every one of them is already its
//                                                  own method, so the split costs no IL.
//   RegionMaker.{TryGenerateRegionFrom, FloodFillAndAddCells, CreateLinks,
//                    RegisterThingsInRegionListers}
//   RegionDirtyer.{SetRegionDirty, SetAllDirty, SetAllClean}
//   Room.{UpdateRoomStatsAndRole, Notify_RoomShapeChanged}
//   District.Notify_RoomShapeOrContainedBedsChanged
//
// Why every bracket closes in a Finalizer rather than a Postfix:
//
//   TryGenerateRegionFrom, FloodFill and UpdateRoomStatsAndRole can throw, and vanilla catches some
//   of those (the rebuild wraps Regenerate in try/catch and logs). A bracket that closed only on the
//   normal path would leave its depth counter and its start stamp set, and the next call would be
//   mis-measured or dropped. The Finalizer runs on both paths and hands the exception back
//   untouched, so a throwing call is still counted (and flagged) instead of corrupting the window.
//
// Why the wrapper patches use a depth counter instead of a stack:
//
//   A traversal started by FloodAndSetDistricts is never started by two wrappers at once, so the
//   kind is read from whichever wrapper depth is non-zero when the core opens. Pushing onto the core
//   itself would need a second prefix per wrapper for no extra information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>Opens and closes the 600-tick measurement window.</summary>
	/// <remarks>
	/// Runs on the same method as the AI, precept, tick-list and need probe windows. They keep
	/// independent state and do not change the tick, so stacking them is safe.
	/// </remarks>
	[HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
	internal static class Probe_RegionWindow
	{
		static void Prefix(out long __state)
		{
			__state = Stopwatch.GetTimestamp();
		}

		static void Postfix(long __state)
		{
			if (__state == 0)
				return;
			RegionBfsProbe.Tick(Stopwatch.GetTimestamp() - __state);
		}
	}

	/// <summary>Counts MapUpdate frames, the denominator region rebuilds actually run under.</summary>
	[HarmonyPatch(typeof(Map), nameof(Map.MapUpdate))]
	internal static class Probe_RegionMapUpdate
	{
		static void Prefix()
		{
			RegionBfsProbe.NoteMapUpdate();
		}
	}

	/// <summary>Brackets the one body that walks regions, and rewrites its three hot call sites.</summary>
	[HarmonyPatch]
	internal static class Probe_RegionBfsWork
	{
		static MethodBase TargetMethod()
		{
			var worker = AccessTools.Inner(typeof(RegionTraverser), "BFSWorker");
			return worker == null ? null : AccessTools.DeclaredMethod(worker, "BreadthFirstTraverseWork");
		}

		static bool Prepare()
		{
			if (TargetMethod() != null)
				return true;
			YaOptMod.Warning("[YaOpt-RegionProbe] RegionTraverser.BFSWorker.BreadthFirstTraverseWork " +
				"not found; region traversals are counted but not measured");
			return false;
		}

		static void Prefix(Region root, int maxRegions)
		{
			RegionBfsProbe.BeginBfs(root, maxRegions);
		}

		static Exception Finalizer(Exception __exception)
		{
			RegionBfsProbe.EndBfs(__exception != null);
			return __exception;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			return RegionBfsProbe.TranspileRegionBfs(instructions);
		}
	}

	/// <summary>Keys traversals the district rebuild started.</summary>
	[HarmonyPatch(typeof(RegionTraverser), "FloodAndSetDistricts")]
	internal static class Probe_RegionBfsDistricts
	{
		static void Prefix()
		{
			RegionBfsProbe.PushKind(RegionBfsProbe.BfsKind.Districts);
		}

		static Exception Finalizer(Exception __exception)
		{
			RegionBfsProbe.PopKind(RegionBfsProbe.BfsKind.Districts);
			return __exception;
		}
	}

	/// <summary>Keys traversals the region-index assignment started.</summary>
	[HarmonyPatch(typeof(RegionTraverser), "FloodAndSetNewRegionIndex")]
	internal static class Probe_RegionBfsRegionIndex
	{
		static void Prefix()
		{
			RegionBfsProbe.PushKind(RegionBfsProbe.BfsKind.RegionIndex);
		}

		static Exception Finalizer(Exception __exception)
		{
			RegionBfsProbe.PopKind(RegionBfsProbe.BfsKind.RegionIndex);
			return __exception;
		}
	}

	/// <summary>Keys traversals started by a reachability query.</summary>
	[HarmonyPatch(typeof(RegionTraverser), "WithinRegions")]
	internal static class Probe_RegionBfsWithin
	{
		static void Prefix()
		{
			RegionBfsProbe.PushKind(RegionBfsProbe.BfsKind.WithinRegions);
		}

		static Exception Finalizer(Exception __exception)
		{
			RegionBfsProbe.PopKind(RegionBfsProbe.BfsKind.WithinRegions);
			return __exception;
		}
	}

	/// <summary>Keys traversals started by a region marking pass.</summary>
	[HarmonyPatch(typeof(RegionTraverser), "MarkRegionsBFS")]
	internal static class Probe_RegionBfsMark
	{
		static void Prefix()
		{
			RegionBfsProbe.PushKind(RegionBfsProbe.BfsKind.MarkRegions);
		}

		static Exception Finalizer(Exception __exception)
		{
			RegionBfsProbe.PopKind(RegionBfsProbe.BfsKind.MarkRegions);
			return __exception;
		}
	}

	/// <summary>Brackets the one body that walks cells, and rewrites its four hot call sites.</summary>
	[HarmonyPatch]
	internal static class Probe_RegionFloodFill
	{
		static MethodBase TargetMethod()
		{
			return AccessTools.DeclaredMethod(typeof(FloodFiller), "FloodFill", new[]
			{
				typeof(IntVec3),
				typeof(Predicate<IntVec3>),
				typeof(Func<IntVec3, int, bool>),
				typeof(int),
				typeof(bool),
				typeof(IEnumerable<IntVec3>)
			});
		}

		static bool Prepare()
		{
			if (TargetMethod() != null)
				return true;
			YaOptMod.Warning("[YaOpt-RegionProbe] FloodFiller.FloodFill(Func<IntVec3,int,bool>) not " +
				"found; cell floods are counted but not measured");
			return false;
		}

		static void Prefix(FloodFiller __instance, int maxCellsToProcess)
		{
			RegionBfsProbe.BeginFlood(__instance, maxCellsToProcess);
		}

		static Exception Finalizer(Exception __exception)
		{
			RegionBfsProbe.EndFlood(__exception != null);
			return __exception;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			return RegionBfsProbe.TranspileFlood(instructions);
		}
	}

	/// <summary>Brackets one rebuild frame.</summary>
	[HarmonyPatch(typeof(RegionAndRoomUpdater), nameof(RegionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms))]
	internal static class Probe_RegionRebuild
	{
		static void Prefix(RegionAndRoomUpdater __instance)
		{
			RegionBfsProbe.BeginRebuild(__instance);
		}

		static Exception Finalizer(Exception __exception)
		{
			RegionBfsProbe.EndRebuild();
			return __exception;
		}
	}

	/// <summary>Brackets a full rebuild, which dirties every cell before it reaches the frame.</summary>
	[HarmonyPatch(typeof(RegionAndRoomUpdater), nameof(RegionAndRoomUpdater.RebuildAllRegionsAndRooms))]
	internal static class Probe_RegionRebuildAll
	{
		static void Prefix()
		{
			RegionBfsProbe.BeginRebuildAll();
		}

		static Exception Finalizer(Exception __exception)
		{
			RegionBfsProbe.EndRebuildAll();
			return __exception;
		}
	}

	/// <summary>Phase: region generation from the dirty cells.</summary>
	[HarmonyPatch(typeof(RegionAndRoomUpdater), "RegenerateNewRegionsFromDirtyCells")]
	internal static class Probe_RbRegenerate
	{
		static void Prefix(RegionAndRoomUpdater __instance, out long __state)
		{
			RegionBfsProbe.PhaseBegin(out __state);
			// The dirty set is still intact here; SetAllClean runs after both phases.
			RegionBfsProbe.NoteDirtyCells(__instance);
		}

		static Exception Finalizer(RegionAndRoomUpdater __instance, long __state, Exception __exception)
		{
			RegionBfsProbe.PhaseEnd(RegionBfsProbe.Phase.Regenerate, __state);
			if (__exception == null)
				RegionBfsProbe.NoteNewRegions(__instance);
			return __exception;
		}
	}

	/// <summary>Phase: dirty regions grouped into contiguous districts.</summary>
	[HarmonyPatch(typeof(RegionAndRoomUpdater), "CombineNewRegionsIntoContiguousGroups")]
	internal static class Probe_RbCombineRegions
	{
		static void Prefix(out long __state)
		{
			RegionBfsProbe.PhaseBegin(out __state);
		}

		static void Postfix(int __result)
		{
			RegionBfsProbe.NoteRegionGroups(__result);
		}

		static Exception Finalizer(long __state, Exception __exception)
		{
			RegionBfsProbe.PhaseEnd(RegionBfsProbe.Phase.CombineRegions, __state);
			return __exception;
		}
	}

	/// <summary>Phase: districts created or attached to the existing ones.</summary>
	[HarmonyPatch(typeof(RegionAndRoomUpdater), "CreateOrAttachToExistingDistricts")]
	internal static class Probe_RbDistricts
	{
		static void Prefix(out long __state)
		{
			RegionBfsProbe.PhaseBegin(out __state);
		}

		static Exception Finalizer(long __state, Exception __exception)
		{
			RegionBfsProbe.PhaseEnd(RegionBfsProbe.Phase.Districts, __state);
			return __exception;
		}
	}

	/// <summary>Phase: districts grouped into contiguous rooms.</summary>
	[HarmonyPatch(typeof(RegionAndRoomUpdater), "CombineNewAndReusedDistrictsIntoContiguousRooms")]
	internal static class Probe_RbCombineRooms
	{
		static void Prefix(out long __state)
		{
			RegionBfsProbe.PhaseBegin(out __state);
		}

		static void Postfix(int __result)
		{
			RegionBfsProbe.NoteRoomGroups(__result);
		}

		static Exception Finalizer(long __state, Exception __exception)
		{
			RegionBfsProbe.PhaseEnd(RegionBfsProbe.Phase.CombineRooms, __state);
			return __exception;
		}
	}

	/// <summary>Phase: rooms created or attached. The created lists are still populated here.</summary>
	[HarmonyPatch(typeof(RegionAndRoomUpdater), "CreateOrAttachToExistingRooms")]
	internal static class Probe_RbCreateRooms
	{
		static void Prefix(out long __state)
		{
			RegionBfsProbe.PhaseBegin(out __state);
		}

		static Exception Finalizer(RegionAndRoomUpdater __instance, long __state, Exception __exception)
		{
			// Read before the notify pass and before vanilla clears the lists at the end of
			// CreateOrUpdateRooms; a throwing frame reports nothing rather than a partial count.
			if (__exception == null)
				RegionBfsProbe.NoteRooms(__instance);
			RegionBfsProbe.PhaseEnd(RegionBfsProbe.Phase.Rooms, __state);
			return __exception;
		}
	}

	/// <summary>Phase: room shape notifications and the temperature/vacuum refresh.</summary>
	[HarmonyPatch(typeof(RegionAndRoomUpdater), "NotifyAffectedDistrictsAndRoomsAndUpdateTemperatureVacuum")]
	internal static class Probe_RbNotify
	{
		static void Prefix(out long __state)
		{
			RegionBfsProbe.PhaseBegin(out __state);
		}

		static Exception Finalizer(long __state, Exception __exception)
		{
			RegionBfsProbe.PhaseEnd(RegionBfsProbe.Phase.Notify, __state);
			return __exception;
		}
	}

	/// <summary>Phase: a district flooded into a room. Nested inside the district/room passes.</summary>
	[HarmonyPatch(typeof(RegionAndRoomUpdater), "FloodAndSetRooms")]
	internal static class Probe_RbFloodRooms
	{
		static void Prefix(out long __state)
		{
			RegionBfsProbe.PhaseBegin(out __state);
		}

		static Exception Finalizer(long __state, Exception __exception)
		{
			RegionBfsProbe.PhaseEnd(RegionBfsProbe.Phase.FloodRooms, __state);
			return __exception;
		}
	}

	/// <summary>Brackets one region generation and records how many cells it filled.</summary>
	[HarmonyPatch(typeof(RegionMaker), nameof(RegionMaker.TryGenerateRegionFrom))]
	internal static class Probe_MakerGenerate
	{
		static void Prefix(out long __state)
		{
			RegionBfsProbe.BeginMaker(out __state);
		}

		static Exception Finalizer(RegionMaker __instance, long __state, Exception __exception)
		{
			RegionBfsProbe.EndMaker(__instance, __state);
			return __exception;
		}
	}

	/// <summary>Marks that the generation reached its cell flood, i.e. that it produced a region.</summary>
	[HarmonyPatch(typeof(RegionMaker), "FloodFillAndAddCells")]
	internal static class Probe_MakerFlood
	{
		static void Prefix(out long __state)
		{
			RegionBfsProbe.PhaseBegin(out __state);
			RegionBfsProbe.NoteMakerFlood();
		}

		static Exception Finalizer(long __state, Exception __exception)
		{
			RegionBfsProbe.PhaseEnd(RegionBfsProbe.Phase.MakerFlood, __state);
			return __exception;
		}
	}

	/// <summary>Phase: links from the new region to its neighbours.</summary>
	[HarmonyPatch(typeof(RegionMaker), "CreateLinks")]
	internal static class Probe_MakerLinks
	{
		static void Prefix(out long __state)
		{
			RegionBfsProbe.PhaseBegin(out __state);
		}

		static Exception Finalizer(long __state, Exception __exception)
		{
			RegionBfsProbe.PhaseEnd(RegionBfsProbe.Phase.MakerLinks, __state);
			return __exception;
		}
	}

	/// <summary>Phase: the new region registered with every thing lister.</summary>
	[HarmonyPatch(typeof(RegionMaker), "RegisterThingsInRegionListers")]
	internal static class Probe_MakerListers
	{
		static void Prefix(out long __state)
		{
			RegionBfsProbe.PhaseBegin(out __state);
		}

		static Exception Finalizer(long __state, Exception __exception)
		{
			RegionBfsProbe.PhaseEnd(RegionBfsProbe.Phase.MakerListers, __state);
			return __exception;
		}
	}

	/// <summary>Phase: one region marked dirty, which walks its cells.</summary>
	[HarmonyPatch(typeof(RegionDirtyer), "SetRegionDirty")]
	internal static class Probe_DirtyRegion
	{
		static void Prefix(out long __state)
		{
			RegionBfsProbe.PhaseBegin(out __state);
		}

		static Exception Finalizer(long __state, Exception __exception)
		{
			RegionBfsProbe.PhaseEnd(RegionBfsProbe.Phase.DirtySet, __state);
			return __exception;
		}
	}

	/// <summary>Phase: the whole map set dirty, a per-cell loop.</summary>
	[HarmonyPatch(typeof(RegionDirtyer), nameof(RegionDirtyer.SetAllDirty))]
	internal static class Probe_DirtyAll
	{
		static void Prefix(out long __state)
		{
			RegionBfsProbe.PhaseBegin(out __state);
		}

		static Exception Finalizer(long __state, Exception __exception)
		{
			RegionBfsProbe.PhaseEnd(RegionBfsProbe.Phase.DirtyAll, __state);
			return __exception;
		}
	}

	/// <summary>Phase: the dirty set cleared, a per-cell loop.</summary>
	[HarmonyPatch(typeof(RegionDirtyer), nameof(RegionDirtyer.SetAllClean))]
	internal static class Probe_DirtyClean
	{
		static void Prefix(out long __state)
		{
			RegionBfsProbe.PhaseBegin(out __state);
		}

		static Exception Finalizer(long __state, Exception __exception)
		{
			RegionBfsProbe.PhaseEnd(RegionBfsProbe.Phase.DirtyClean, __state);
			return __exception;
		}
	}

	/// <summary>
	/// Times the room stat/role recompute and records which branch it took.
	/// </summary>
	/// <remarks>
	/// This is the body OptRoomStatsThrottle throttles through the Room.Role and Room.GetStat
	/// getters, so the full-pass count is the A/B for that option: rebuild a colony with it off,
	/// then with it on, and compare full passes per window.
	/// </remarks>
	[HarmonyPatch(typeof(Room), "UpdateRoomStatsAndRole")]
	internal static class Probe_RoomStats
	{
		static void Prefix(out long __state)
		{
			__state = Stopwatch.GetTimestamp();
		}

		static Exception Finalizer(Room __instance, long __state, Exception __exception)
		{
			RegionBfsProbe.EndRoomStats(__instance, __state);
			return __exception;
		}
	}

	/// <summary>Times the room shape notification path, which also runs outside a rebuild.</summary>
	[HarmonyPatch(typeof(Room), nameof(Room.Notify_RoomShapeChanged))]
	internal static class Probe_RoomShape
	{
		static void Prefix(out long __state)
		{
			__state = Stopwatch.GetTimestamp();
		}

		static Exception Finalizer(long __state, Exception __exception)
		{
			RegionBfsProbe.EndRoomShape(__state);
			return __exception;
		}
	}

	/// <summary>Times the district-level shape/bed notification path.</summary>
	[HarmonyPatch(typeof(District), nameof(District.Notify_RoomShapeOrContainedBedsChanged))]
	internal static class Probe_DistrictShape
	{
		static void Prefix(out long __state)
		{
			__state = Stopwatch.GetTimestamp();
		}

		static Exception Finalizer(long __state, Exception __exception)
		{
			RegionBfsProbe.EndDistrictShape(__state);
			return __exception;
		}
	}
}
#endif
