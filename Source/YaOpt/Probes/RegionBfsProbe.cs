#if YAOPT_REGION_PROBE
// Region/BFS probe: every region traversal, every cell flood, and the region/room rebuild that
// produces the regions both of them walk. Compiled only when the YAOPT_REGION_PROBE symbol is set:
//
//   dotnet build Source/YaOpt.sln -c Release -p:YaOptRegionProbe=true
//
// A normal build leaves this file and its patch file empty; keep the probe out of shipped
// assemblies.
//
// Why this exists. RegionTraverser.BreadthFirstTraverse has 60 call sites and
// FloodFiller.FloodFill has 98, so a flame graph that collapses them into one "BFS" block cannot
// say which caller, which shape of search, or which half of the call the money is in. Three
// numbers per call answer that: the time the whole call took, the work it did (regions dequeued,
// cells visited) and the split between the caller's own delegates and the traversal machinery left
// over. A search that costs 300 us over 12 regions and one that costs 300 us over 2000 regions
// need different fixes, and so do a cheap walk with an expensive processor and the reverse.
//
// Where the two chokepoints are:
//
//   RegionTraverser.BFSWorker.BreadthFirstTraverseWork   the only body that walks regions. The
//     public wrapper (BreadthFirstTraverse) and the four helpers built on it (FloodAndSetDistricts,
//     FloodAndSetNewRegionIndex, WithinRegions, MarkRegionsBFS) all end up here, and the worker
//     pool means a nested traversal is a second call to this same method, so one bracket covers
//     all 60 call sites without a prefix per wrapper.
//   FloodFiller.FloodFill (the 6-argument overload)      the only body that walks cells; the three
//     shorter overloads all forward into it.
//
// How the split is taken, and why by transpiler:
//
//   Both bodies call caller-supplied delegates through their own call sites, and no prefix can
//   tell which invocation is the expensive one. Both bodies are therefore rewritten one call site
//   at a time, stack-neutral, so the delegate call itself is what gets measured:
//
//     callvirt Queue<Region>::Dequeue()              ->  call TrackDequeue(queue)
//     callvirt RegionProcessor::Invoke(region)       ->  call TrackProcessor(delegate, region)
//     callvirt RegionEntryPredicate::Invoke(from,to) ->  call TrackEntry(delegate, from, to)
//     callvirt Func<IntVec3,int,bool>::Invoke(c,d)   ->  call TrackCell(delegate, cell, dist)
//     callvirt Predicate<IntVec3>::Invoke(cell)      ->  call TrackPass(delegate, cell)
//
//   Each replacement consumes exactly the arguments the delegate call consumed and returns the
//   same value, so the evaluation stack, every branch target and every exception block stay where
//   they were. Instructions are replaced in place, never inserted or removed. A missing or
//   duplicated anchor leaves the whole method untouched, and the dump then prints instrumented=no
//   with the split columns at zero instead of reporting a body it did not measure.
//
// Why the processors are timed but the predicates are only sampled:
//
//   A processor runs once per dequeued region or per visited cell, which is the unit of work a
//   caller pays for, so it is timed exactly. An entry predicate runs once per region link (about
//   four per region) and a pass predicate runs up to four times per cell - both sit in the
//   innermost loop, and timing every call would put two timestamp pairs around every `Allows`
//   check and inflate the number being measured. One call in 32 is timed and the mean is
//   extrapolated; the count of predicate calls stays exact.
//
// Why the rebuild is split by method instead of by stamp:
//
//   Every phase of RegionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms is already its own private
//   method (RegenerateNewRegionsFromDirtyCells, the four Combine/Create steps, the notify pass),
//   so bracketing each one gives the split without touching any IL. The frame total minus the leaf
//   phases is printed as "residual": newRegions.Clear, regionDirtyer.SetAllClean and the
//   Notify_RegionsRoomsChanged event fan-out live there. RegionMaker's three steps are timed the
//   same way and stay inside the regenerate phase.
//
// Who called: a Harmony frame cannot see its caller for free, so the caller is resolved from the
// stack only on a sample - the first 8 calls of a window, then one call in 16, plus every call at
// or over SlowCallMs. The caller tables therefore show a sample of calls with the totals scaled by
// the sample rate; the slow-call tables are exact about the calls they list. The caller named is
// the first frame outside this probe, Harmony and the traverser/flooder, i.e. the entry point the
// game actually called: RegionMaker.FloodFillAndAddCells for a region flood,
// RCellFinder.TryFindRandomSpotJustOutsideColony for a BFS.
//
// The window is the same 600 ticks of TickManager.DoSingleTick the other probes use. Region
// rebuilds run from Game.UpdatePlay -> Map.MapUpdate, once per frame per map rather than once per
// tick, so the window also counts MapUpdate frames and the dump prints both denominators. At 1x
// speed the two are equal; at 3x there are three ticks per MapUpdate, and a per-frame figure
// silently divided by the tick count would read as a third of its real size.
//
// What the numbers are good for:
//
//   - BFS by kind: districts and region-index floods are the rebuild's own working set; the
//     "direct" row is the 59 gameplay call sites (finding spots, food, flee targets, facilities)
//     and is the row that grows with colony size and mod count.
//   - BFS by root type: Normal is a room-scale search, Portal a doorway pass, ImpassableFreeAir a
//     vacuum/space pass. A high visit count on Portal means a search crossing doorways it does not
//     need.
//   - processor vs walk: the processor column is the caller's own logic (ThingListProcessor,
//     ClosestThingReachable's ProcessThing, AddCell). The walk column is the queue, the
//     closed-index test, the type mask and the link iteration. OptRegionProcessorDistFilter and
//     OptClosestValidatorFirst move work out of the former; nothing in the mod shortens the latter.
//   - cells/call and ns/cell on the flood ledger: MapGenCavesUtility and TerrainPatchMaker flood
//     whole maps while region generation floods one region. Same method, several orders of
//     magnitude apart in work per call, which is why a flat "FloodFill total" is unreadable.
//   - rebuild phases: regenerate (region generation, i.e. RegionMaker) against the district and
//     room passes. A rebuild that is expensive in "notify" is paying District/Room change
//     notifications and temperature-vacuum work, not geometry.
//   - room stats: Room.UpdateRoomStatsAndRole is the recompute OptRoomStatsThrottle throttles.
//     Build with the option off and on, read two windows, and the "full pass" row is the A/B.
//
// Known limits, so the output is not over-read:
//
//   - The caller tables are samples. They rank callers; they do not add up to the ledger total.
//   - Predicate timings are extrapolated from one call in 32 and are reported per call. Below
//     ~20 ns they are inside the timer floor and read as noise.
//   - Everything is inclusive of nested work. A BFS whose processor starts another BFS puts the
//     inner traversal in the outer call's processor column and records the inner call separately
//     (nested column). Do not add the two totals.
//   - A nested traversal is counted but not timed: only the outermost call owns a frame, so the
//     inner call's own row is empty by construction.
//   - The bodies are read through the publicizer (FloodFiller.visited, RegionMaker.newRegCells,
//     RegionAndRoomUpdater.newRegions). A runtime that strips publicizing throws on the first
//     call; the probe is diagnostic only and never ships.
//   - If a bracketed method throws, the Finalizer still closes the frame, so a lost frame cannot
//     corrupt the next one. The elapsed time of a throwing call includes the unwinding.
//   - Region generation only reports a cell count when it produced a region; a call that returned
//     null (RegionType.None, or a nested generation attempt vanilla refuses) is counted as empty
//     and its cell count is not read from the previous call's leftovers.
//   - "capped" on the flood ledger means the visited count reached maxCellsToProcess, which is an
//     upper bound: vanilla compares its own processed counter, and a processor that breaks early
//     reaches the limit with fewer visited cells.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using HarmonyLib;
using Verse;
using YaOpt.Prepatch;
using YaOpt.Settings;

namespace YaOpt.Helpers
{
	internal static class RegionBfsProbe
	{
		/// <summary>Ticks per dump window, matching the AI, precept, tick-list and world-object probes.</summary>
		internal const int WindowTicks = 600;

		private const int MaxRows = 12;
		private const int SlowSlots = 6;
		private const int MaxCallerRows = 40;
		private const int FirstCaptures = 8;
		private const int CaptureMask = 15;
		private const int PredicateMask = 31;
		private const int MaxTimes = 16384;

		/// <summary>Calls at or above this cost always get a caller and a slow-table slot.</summary>
		private const double SlowCallMs = 0.5;

		// Stopwatch.Frequency is a runtime value, so these stay static readonly rather than const.
		private static readonly double PerMs = Stopwatch.Frequency / 1000.0;
		private static readonly double PerUs = Stopwatch.Frequency / 1000000.0;
		private static readonly double PerNs = Stopwatch.Frequency / 1000000000.0;
		private static readonly long SlowCallTicks = (long)(SlowCallMs * Stopwatch.Frequency / 1000.0);

		/// <summary>Which vanilla wrapper opened the traversal. Only the outermost call is keyed.</summary>
		internal enum BfsKind
		{
			Direct = 0,
			Districts,
			RegionIndex,
			WithinRegions,
			MarkRegions,
			Count
		}

		/// <summary>One bracketed method of the rebuild, the region maker, or the dirtyer.</summary>
		internal enum Phase
		{
			Regenerate = 0,
			CombineRegions,
			Districts,
			CombineRooms,
			Rooms,
			Notify,
			FloodRooms,
			MakerFlood,
			MakerLinks,
			MakerListers,
			DirtySet,
			DirtyAll,
			DirtyClean,
			Count
		}

		private static readonly string[] KindNames =
			{ "direct", "districts", "region-index", "within-regions", "mark-regions" };

		private static readonly string[] TypeNames =
			{ "Normal", "Portal", "Fence", "ImpassableFreeAir", "other" };

		private static readonly string[] PhaseNames =
		{
			"regenerate", "combine-region-groups", "districts", "combine-room-groups", "rooms",
			"notify", "flood-rooms (nested)", "maker-flood", "maker-links", "maker-listers",
			"set-region-dirty", "set-all-dirty", "set-all-clean"
		};

		private static readonly string[] FloodGroupNames = { "other", "region-gen" };

		private struct CallerRow
		{
			internal MethodBase Method;
			internal string Name;
			internal long Samples;
			internal long Ticks;
			internal long Work;
			internal long Processors;
			internal long Max;
		}

		private struct SlowCall
		{
			internal long Ticks;
			internal long Work;
			internal int Limit;
			internal int Key;
			internal string Caller;
		}

		// ---- open region traversal -------------------------------------------------------------
		private static int _bfsDepth;
		private static long _bfsStart;
		private static int _bfsRootType;
		private static int _bfsMaxRegions;
		private static int _bfsKind;
		private static long _bfsVisitsThisCall;
		private static long _bfsProcessorsThisCall;
		private static long _bfsProcTicksThisCall;

		// ---- region traversal window totals ----------------------------------------------------
		private static long _bfsCalls;
		private static long _bfsTicks;
		private static long _bfsVisits;
		private static long _bfsProcessors;
		private static long _bfsProcTicks;
		private static long _bfsPredicates;
		private static long _bfsPredTicks;
		private static long _bfsPredSamples;
		private static long _bfsEmpty;
		private static long _bfsBounded;
		private static long _bfsHitLimit;
		private static long _bfsNested;
		private static long _bfsThrew;
		private static long _bfsMaxTicks;
		private static long _bfsMaxVisits;
		private static readonly long[] _bfsKindCalls = new long[(int)BfsKind.Count];
		private static readonly long[] _bfsKindTicks = new long[(int)BfsKind.Count];
		private static readonly long[] _bfsKindVisits = new long[(int)BfsKind.Count];
		private static readonly long[] _typeCalls = new long[TypeNames.Length];
		private static readonly long[] _typeTicks = new long[TypeNames.Length];
		private static readonly long[] _typeVisits = new long[TypeNames.Length];
		private static readonly List<long> _bfsTimes = new List<long>(1024);
		private static readonly CallerRow[] _bfsCallers = new CallerRow[MaxCallerRows];
		private static int _bfsCallerCount;
		private static readonly SlowCall[] _bfsSlow = new SlowCall[SlowSlots];
		private static int _bfsSlowCount;
		private static long _bfsSlowMin;

		// A wrapper is one call deep in practice - the outermost traversal has exactly one wrapper
		// on its stack - so per-kind depths key that call without depending on push/pop ordering.
		private static readonly int[] _kindDepth = new int[(int)BfsKind.Count];

		// ---- open cell flood -------------------------------------------------------------------
		private static int _floodDepth;
		private static long _floodStart;
		private static FloodFiller _floodInstance;
		private static int _floodMaxCells;
		private static int _floodGroup;
		private static long _floodProcessorsThisCall;
		private static long _floodProcTicksThisCall;

		// ---- cell flood window totals ----------------------------------------------------------
		private static long _floodCalls;
		private static long _floodTicks;
		private static long _floodCells;
		private static long _floodProcessors;
		private static long _floodProcTicks;
		private static long _floodPredicates;
		private static long _floodPredTicks;
		private static long _floodPredSamples;
		private static long _floodNested;
		private static long _floodThrew;
		private static long _floodMaxTicks;
		private static long _floodMaxCellsSeen;
		private static long _floodCapped;
		private static readonly long[] _floodGroupCalls = new long[2];
		private static readonly long[] _floodGroupTicks = new long[2];
		private static readonly long[] _floodGroupCells = new long[2];
		private static readonly List<long> _floodTimes = new List<long>(1024);
		private static readonly CallerRow[] _floodCallers = new CallerRow[MaxCallerRows];
		private static int _floodCallerCount;
		private static readonly SlowCall[] _floodSlow = new SlowCall[SlowSlots];
		private static int _floodSlowCount;
		private static long _floodSlowMin;

		// ---- rebuild frame ---------------------------------------------------------------------
		private static int _rbDepth;
		private static int _rbOpen;
		private static long _rbStart;
		private static long _rbEntryDirty;
		private static long _allRebuildStart;
		private static bool _rbPhaseRan;
		private static long _rbCalls;
		private static long _rbEmptyFrames;
		private static long _rbTicks;
		private static long _rbDirtyCells;
		private static long _rbMaxTicks;
		private static int _rbMaxTicksAt;
		private static long _rbAllCalls;
		private static long _rbAllTicks;

		// ---- rebuild / maker / dirty phase totals -----------------------------------------------
		private static readonly long[] _phaseTicks = new long[(int)Phase.Count];
		private static readonly long[] _phaseCalls = new long[(int)Phase.Count];
		private static long _rbNewRegions;
		private static long _rbGroups;
		private static long _rbNewDistricts;
		private static long _rbReusedDistricts;
		private static long _rbRoomGroups;
		private static long _rbNewRooms;
		private static long _rbReusedRooms;

		// ---- region maker ----------------------------------------------------------------------
		private const int MakerDepth = 8;
		private static int _rmOpen;
		private static readonly bool[] _rmFlooded = new bool[MakerDepth];
		private static long _rmCalls;
		private static long _rmEmpty;
		private static long _rmTicks;
		private static long _rmCells;
		private static long _rmMaxCells;
		private static long _rmMaxTicks;
		private static readonly List<long> _rmCellCounts = new List<long>(256);

		// ---- room ------------------------------------------------------------------------------
		private static long _rstCalls;
		private static long _rstTicks;
		private static long _rstFull;
		private static long _rstBail;
		private static long _rstMaxTicks;
		private static long _rshCalls;
		private static long _rshTicks;
		private static long _rshMaxTicks;
		private static long _dshCalls;
		private static long _dshTicks;
		private static long _dshMaxTicks;

		// ---- window ----------------------------------------------------------------------------
		private static int _windowTicks;
		private static long _frameTicks;
		private static long _mapUpdates;

		/// <summary>True when the region traversal body was rewritten.</summary>
		internal static bool BfsInstrumented { get; private set; }

		/// <summary>True when the cell flood body was rewritten.</summary>
		internal static bool FloodInstrumented { get; private set; }

		// =======================================================================================
		// Region traversal
		// =======================================================================================

		/// <summary>Opens one region traversal, or notes it as nested.</summary>
		internal static void BeginBfs(Region root, int maxRegions)
		{
			_bfsDepth++;
			if (_bfsDepth != 1)
			{
				// Vanilla allows a nested traversal through a second worker. It runs inside the
				// outer call's processor, so it is counted there and only noted here.
				_bfsNested++;
				return;
			}

			_bfsRootType = TypeIndex(root != null ? root.type : RegionType.None);
			_bfsMaxRegions = maxRegions;
			_bfsKind = CurrentKind();
			_bfsVisitsThisCall = 0;
			_bfsProcessorsThisCall = 0;
			_bfsProcTicksThisCall = 0;
			_bfsStart = Stopwatch.GetTimestamp();
		}

		/// <summary>Closes one region traversal and folds it into the window.</summary>
		internal static void EndBfs(bool threw)
		{
			if (_bfsDepth == 0)
				return;
			_bfsDepth--;
			if (_bfsDepth != 0)
				return;

			var elapsed = Stopwatch.GetTimestamp() - _bfsStart;
			if (elapsed < 0)
				elapsed = 0;

			_bfsCalls++;
			_bfsTicks += elapsed;
			_bfsVisits += _bfsVisitsThisCall;
			_bfsProcessors += _bfsProcessorsThisCall;
			_bfsProcTicks += _bfsProcTicksThisCall;
			if (threw)
				_bfsThrew++;
			if (_bfsVisitsThisCall == 0)
				_bfsEmpty++;
			if (_bfsMaxRegions < 100000)
				_bfsBounded++;
			if (_bfsMaxRegions > 0 && _bfsVisitsThisCall >= _bfsMaxRegions)
				_bfsHitLimit++;
			if (_bfsVisitsThisCall > _bfsMaxVisits)
				_bfsMaxVisits = _bfsVisitsThisCall;
			if (elapsed > _bfsMaxTicks)
				_bfsMaxTicks = elapsed;

			var kind = _bfsKind;
			if (kind >= 0 && kind < _bfsKindCalls.Length)
			{
				_bfsKindCalls[kind]++;
				_bfsKindTicks[kind] += elapsed;
				_bfsKindVisits[kind] += _bfsVisitsThisCall;
			}
			var type = _bfsRootType;
			_typeCalls[type]++;
			_typeTicks[type] += elapsed;
			_typeVisits[type] += _bfsVisitsThisCall;

			if (_bfsTimes.Count < MaxTimes)
				_bfsTimes.Add(elapsed);

			NoteBfsCaller(elapsed, _bfsVisitsThisCall);
		}

		/// <summary>Counts one dequeued region and hands it back to the loop.</summary>
		internal static Region TrackDequeue(Queue<Region> open)
		{
			var region = open.Dequeue();
			if (_bfsDepth == 1)
				_bfsVisitsThisCall++;
			return region;
		}

		/// <summary>Times one processor call, which is one dequeued region's worth of caller work.</summary>
		internal static bool TrackProcessor(RegionProcessor processor, Region region)
		{
			if (_bfsDepth != 1)
				return processor(region);

			_bfsProcessorsThisCall++;
			var start = Stopwatch.GetTimestamp();
			var result = processor(region);
			var elapsed = Stopwatch.GetTimestamp() - start;
			if (elapsed > 0)
				_bfsProcTicksThisCall += elapsed;
			return result;
		}

		/// <summary>Counts every entry-predicate call and times one in 32.</summary>
		/// <remarks>
		/// The predicate runs once per region link, so it sits in the inner loop and can be a large
		/// share of a traversal's cost. Timing every call would add two timestamp pairs per link and
		/// inflate the number it is meant to explain; the mean of the sampled calls is used instead.
		/// </remarks>
		internal static bool TrackEntry(RegionEntryPredicate predicate, Region from, Region to)
		{
			if (_bfsDepth != 1)
				return predicate(from, to);

			_bfsPredicates++;
			if ((_bfsPredicates & PredicateMask) != 0)
				return predicate(from, to);

			var start = Stopwatch.GetTimestamp();
			var result = predicate(from, to);
			var elapsed = Stopwatch.GetTimestamp() - start;
			if (elapsed > 0)
			{
				_bfsPredTicks += elapsed;
				_bfsPredSamples++;
			}
			return result;
		}

		/// <summary>Pushes the wrapper kind one vanilla entry point is about to use.</summary>
		internal static void PushKind(BfsKind kind)
		{
			var index = (int)kind;
			if (index > 0 && index < _kindDepth.Length)
				_kindDepth[index]++;
		}

		/// <summary>Pops the wrapper kind one vanilla entry point used.</summary>
		internal static void PopKind(BfsKind kind)
		{
			var index = (int)kind;
			if (index > 0 && index < _kindDepth.Length && _kindDepth[index] > 0)
				_kindDepth[index]--;
		}

		private static int CurrentKind()
		{
			// Highest specific wrapper wins. A traversal started by a wrapper is never started by two
			// at once, so at most one of these is non-zero for the call being keyed.
			for (var i = _kindDepth.Length - 1; i > 0; i--)
			{
				if (_kindDepth[i] > 0)
					return i;
			}
			return (int)BfsKind.Direct;
		}

		private static int TypeIndex(RegionType type)
		{
			switch (type)
			{
				case RegionType.Normal:
					return 0;
				case RegionType.Portal:
					return 1;
				case RegionType.Fence:
					return 2;
				case RegionType.ImpassableFreeAirExchange:
					return 3;
				default:
					return 4;
			}
		}

		// =======================================================================================
		// Cell flood
		// =======================================================================================

		/// <summary>Opens one FloodFiller.FloodFill call, or notes it as nested.</summary>
		internal static void BeginFlood(FloodFiller filler, int maxCells)
		{
			_floodDepth++;
			if (_floodDepth != 1)
			{
				// Vanilla logs an error and misbehaves here; time it as part of the outer call.
				_floodNested++;
				return;
			}

			_floodInstance = filler;
			_floodMaxCells = maxCells;
			_floodGroup = _rmOpen > 0 ? 1 : 0;
			_floodProcessorsThisCall = 0;
			_floodProcTicksThisCall = 0;
			_floodStart = Stopwatch.GetTimestamp();
		}

		/// <summary>Closes one FloodFiller.FloodFill call and folds it into the window.</summary>
		internal static void EndFlood(bool threw)
		{
			if (_floodDepth == 0)
				return;
			_floodDepth--;
			if (_floodDepth != 0)
				return;

			var elapsed = Stopwatch.GetTimestamp() - _floodStart;
			if (elapsed < 0)
				elapsed = 0;

			// visited holds every cell this call touched: the root, the extra roots and everything
			// passCheck let through. ClearVisited ran at the start, so the list belongs to this call.
			var cells = _floodInstance != null ? _floodInstance.visited.Count : 0;

			_floodCalls++;
			_floodTicks += elapsed;
			_floodCells += cells;
			_floodProcessors += _floodProcessorsThisCall;
			_floodProcTicks += _floodProcTicksThisCall;
			if (threw)
				_floodThrew++;
			if (_floodMaxCells != int.MaxValue && cells >= _floodMaxCells)
				_floodCapped++;
			if (cells > _floodMaxCellsSeen)
				_floodMaxCellsSeen = cells;
			if (elapsed > _floodMaxTicks)
				_floodMaxTicks = elapsed;

			var group = _floodGroup;
			_floodGroupCalls[group]++;
			_floodGroupTicks[group] += elapsed;
			_floodGroupCells[group] += cells;

			if (_floodTimes.Count < MaxTimes)
				_floodTimes.Add(elapsed);

			NoteFloodCaller(elapsed, cells);
		}

		/// <summary>Times one cell processor call.</summary>
		internal static bool TrackCell(Func<IntVec3, int, bool> processor, IntVec3 cell, int dist)
		{
			if (_floodDepth != 1)
				return processor(cell, dist);

			_floodProcessorsThisCall++;
			var start = Stopwatch.GetTimestamp();
			var result = processor(cell, dist);
			var elapsed = Stopwatch.GetTimestamp() - start;
			if (elapsed > 0)
				_floodProcTicksThisCall += elapsed;
			return result;
		}

		/// <summary>Counts every pass-predicate call and times one in 32.</summary>
		internal static bool TrackPass(Predicate<IntVec3> check, IntVec3 cell)
		{
			if (_floodDepth != 1)
				return check(cell);

			_floodPredicates++;
			if ((_floodPredicates & PredicateMask) != 0)
				return check(cell);

			var start = Stopwatch.GetTimestamp();
			var result = check(cell);
			var elapsed = Stopwatch.GetTimestamp() - start;
			if (elapsed > 0)
			{
				_floodPredTicks += elapsed;
				_floodPredSamples++;
			}
			return result;
		}

		// =======================================================================================
		// Rebuild, region maker, dirtyer, room
		// =======================================================================================

		/// <summary>Opens one TryRebuildDirtyRegionsAndRooms frame.</summary>
		internal static void BeginRebuild(RegionAndRoomUpdater updater)
		{
			_rbDepth++;
			if (_rbDepth != 1)
			{
				// The working flag makes the nested call return immediately; keep it out of the frame.
				return;
			}

			_rbOpen = 1;
			_rbPhaseRan = false;
			_rbEntryDirty = 0;
			_rbStart = Stopwatch.GetTimestamp();
		}

		/// <summary>
		/// Snapshots the dirty cell count at the point regeneration sees it.
		/// </summary>
		/// <remarks>
		/// Taken here rather than at frame entry because the first frame of a map reaches this point
		/// through RebuildAllRegionsAndRooms, which sets the whole map dirty after the frame opened.
		/// </remarks>
		internal static void NoteDirtyCells(RegionAndRoomUpdater updater)
		{
			if (updater == null || updater.map == null)
				return;
			_rbEntryDirty = updater.map.regionDirtyer.DirtyCells.Count;
		}

		/// <summary>Closes one rebuild frame and folds it into the window.</summary>
		internal static void EndRebuild()
		{
			if (_rbDepth == 0)
				return;
			_rbDepth--;
			if (_rbDepth != 0)
				return;
			if (_rbOpen == 0)
				return;
			_rbOpen = 0;

			var elapsed = Stopwatch.GetTimestamp() - _rbStart;
			if (elapsed < 0)
				elapsed = 0;

			if (!_rbPhaseRan)
			{
				// Nothing dirty: the vanilla body returns before Regenerate. MapUpdate calls this every
				// frame, so the empty path is the common one and is counted instead of timed away.
				_rbEmptyFrames++;
				return;
			}

			_rbCalls++;
			_rbTicks += elapsed;
			_rbDirtyCells += _rbEntryDirty;
			if (elapsed > _rbMaxTicks)
			{
				_rbMaxTicks = elapsed;
				_rbMaxTicksAt = _windowTicks + 1;
			}
		}

		/// <summary>Opens a RebuildAllRegionsAndRooms frame, which dirties the whole map first.</summary>
		internal static void BeginRebuildAll()
		{
			_rbAllCalls++;
			_allRebuildStart = Stopwatch.GetTimestamp();
		}

		/// <summary>Closes a RebuildAllRegionsAndRooms frame.</summary>
		internal static void EndRebuildAll()
		{
			if (_allRebuildStart == 0)
				return;
			var elapsed = Stopwatch.GetTimestamp() - _allRebuildStart;
			_allRebuildStart = 0;
			if (elapsed > 0)
				_rbAllTicks += elapsed;
		}

		/// <summary>Starts timing one phase method.</summary>
		internal static void PhaseBegin(out long state)
		{
			state = Stopwatch.GetTimestamp();
		}

		/// <summary>Folds one finished phase method into its row.</summary>
		internal static void PhaseEnd(Phase phase, long state)
		{
			if (state == 0)
				return;
			var elapsed = Stopwatch.GetTimestamp() - state;
			if (elapsed < 0)
				elapsed = 0;
			var index = (int)phase;
			_phaseTicks[index] += elapsed;
			_phaseCalls[index]++;
			if (_rbOpen != 0)
				_rbPhaseRan = true;
		}

		/// <summary>Snapshots what one rebuild created, before vanilla clears the lists.</summary>
		internal static void NoteRooms(RegionAndRoomUpdater updater)
		{
			if (updater == null)
				return;
			_rbNewDistricts += updater.newDistricts.Count;
			_rbReusedDistricts += updater.reusedOldDistricts.Count;
			_rbNewRooms += updater.newRooms.Count;
			_rbReusedRooms += updater.reusedOldRooms.Count;
		}

		/// <summary>Snapshots the region count one regenerate pass produced.</summary>
		internal static void NoteNewRegions(RegionAndRoomUpdater updater)
		{
			if (updater != null)
				_rbNewRegions += updater.newRegions.Count;
		}

		/// <summary>Records how many contiguous region groups the combine pass produced.</summary>
		internal static void NoteRegionGroups(int groups)
		{
			if (groups > 0)
				_rbGroups += groups;
		}

		/// <summary>Records how many contiguous room groups the combine pass produced.</summary>
		internal static void NoteRoomGroups(int groups)
		{
			if (groups > 0)
				_rbRoomGroups += groups;
		}

		/// <summary>Opens one RegionMaker.TryGenerateRegionFrom call.</summary>
		internal static void BeginMaker(out long state)
		{
			// A refused nested attempt logs and returns before flooding, so the flood flag is kept per
			// depth rather than in one field: the outer call must not lose its own flag to it.
			if (_rmOpen < MakerDepth)
				_rmFlooded[_rmOpen] = false;
			_rmOpen++;
			state = Stopwatch.GetTimestamp();
		}

		/// <summary>Marks that the cell flood ran, i.e. that this call produced a region.</summary>
		internal static void NoteMakerFlood()
		{
			// FloodFillAndAddCells is the only caller of the region flood, and only a call that got
			// past the type and nesting checks reaches it. Nothing else writes newRegCells.
			if (_rmOpen > 0 && _rmOpen <= MakerDepth)
				_rmFlooded[_rmOpen - 1] = true;
		}

		/// <summary>Closes one region generation call and records its cell count.</summary>
		internal static void EndMaker(RegionMaker maker, long state)
		{
			var depth = _rmOpen - 1;
			if (_rmOpen > 0)
				_rmOpen--;
			if (state == 0)
				return;

			var produced = depth >= 0 && depth < MakerDepth && _rmFlooded[depth];
			var elapsed = Stopwatch.GetTimestamp() - state;
			if (elapsed < 0)
				elapsed = 0;

			_rmCalls++;
			_rmTicks += elapsed;
			if (elapsed > _rmMaxTicks)
				_rmMaxTicks = elapsed;
			if (!produced)
			{
				// A refused generation (RegionType.None, or a nested attempt) leaves the previous
				// call's cells in newRegCells, so the count is not read here.
				_rmEmpty++;
				return;
			}

			var cells = maker != null ? maker.newRegCells.Count : 0;
			_rmCells += cells;
			if (cells > _rmMaxCells)
				_rmMaxCells = cells;
			if (_rmCellCounts.Count < MaxTimes)
				_rmCellCounts.Add(cells);
		}

		/// <summary>Times one Room.UpdateRoomStatsAndRole and records which branch it took.</summary>
		internal static void EndRoomStats(Room room, long state)
		{
			if (state == 0)
				return;
			var elapsed = Stopwatch.GetTimestamp() - state;
			if (elapsed < 0)
				elapsed = 0;

			_rstCalls++;
			_rstTicks += elapsed;
			if (elapsed > _rstMaxTicks)
				_rstMaxTicks = elapsed;
			// The bail branch sets stats to null; the full pass always leaves a map behind.
			if (room != null && room.stats != null)
				_rstFull++;
			else
				_rstBail++;
		}

		/// <summary>Times one Room.Notify_RoomShapeChanged.</summary>
		internal static void EndRoomShape(long state)
		{
			if (state == 0)
				return;
			var elapsed = Stopwatch.GetTimestamp() - state;
			if (elapsed < 0)
				elapsed = 0;
			_rshCalls++;
			_rshTicks += elapsed;
			if (elapsed > _rshMaxTicks)
				_rshMaxTicks = elapsed;
		}

		/// <summary>Times one District.Notify_RoomShapeOrContainedBedsChanged.</summary>
		internal static void EndDistrictShape(long state)
		{
			if (state == 0)
				return;
			var elapsed = Stopwatch.GetTimestamp() - state;
			if (elapsed < 0)
				elapsed = 0;
			_dshCalls++;
			_dshTicks += elapsed;
			if (elapsed > _dshMaxTicks)
				_dshMaxTicks = elapsed;
		}

		/// <summary>Counts one Map.MapUpdate frame, the denominator rebuilds actually run under.</summary>
		internal static void NoteMapUpdate()
		{
			_mapUpdates++;
		}

		// =======================================================================================
		// Caller sampling
		// =======================================================================================

		private static void NoteBfsCaller(long elapsed, long visits)
		{
			var index = _bfsCalls;
			var slow = elapsed >= SlowCallTicks;
			if (index > FirstCaptures && (index & CaptureMask) != 0 && !slow)
				return;

			var caller = CaptureCaller();
			if (caller == null)
				return;

			AddCallerRow(_bfsCallers, ref _bfsCallerCount, caller, elapsed, visits,
				_bfsProcessorsThisCall);

			if (slow)
				AddSlow(_bfsSlow, ref _bfsSlowCount, ref _bfsSlowMin, elapsed, visits, _bfsMaxRegions,
					_bfsKind, caller);
		}

		private static void NoteFloodCaller(long elapsed, long cells)
		{
			var index = _floodCalls;
			var slow = elapsed >= SlowCallTicks;
			if (index > FirstCaptures && (index & CaptureMask) != 0 && !slow)
				return;

			var caller = CaptureCaller();
			if (caller == null)
				return;

			AddCallerRow(_floodCallers, ref _floodCallerCount, caller, elapsed, cells,
				_floodProcessorsThisCall);

			if (slow)
				AddSlow(_floodSlow, ref _floodSlowCount, ref _floodSlowMin, elapsed, cells,
					_floodMaxCells, _floodGroup, caller);
		}

		private static void AddCallerRow(CallerRow[] rows, ref int count, MethodBase method,
			long elapsed, long work, long processors)
		{
			for (var i = 0; i < count; i++)
			{
				if (!Equals(rows[i].Method, method))
					continue;
				rows[i].Samples++;
				rows[i].Ticks += elapsed;
				rows[i].Work += work;
				rows[i].Processors += processors;
				if (elapsed > rows[i].Max)
					rows[i].Max = elapsed;
				return;
			}

			if (count >= rows.Length)
				return;
			ref var row = ref rows[count++];
			row.Method = method;
			row.Name = NameOf(method);
			row.Samples = 1;
			row.Ticks = elapsed;
			row.Work = work;
			row.Processors = processors;
			row.Max = elapsed;
		}

		private static void AddSlow(SlowCall[] slots, ref int count, ref long min, long elapsed,
			long work, int limit, int key, MethodBase caller)
		{
			int slot;
			if (count < slots.Length)
			{
				slot = count++;
			}
			else
			{
				if (elapsed <= min)
					return;
				slot = IndexOfMin(slots, count);
				slots[slot].Caller = null;
			}

			ref var entry = ref slots[slot];
			entry.Ticks = elapsed;
			entry.Work = work;
			entry.Limit = limit;
			entry.Key = key;
			entry.Caller = NameOf(caller);
			if (count == slots.Length)
				min = MinSlow(slots, count);
		}

		private static long MinSlow(SlowCall[] slots, int count)
		{
			var value = long.MaxValue;
			for (var i = 0; i < count; i++)
			{
				if (slots[i].Ticks < value)
					value = slots[i].Ticks;
			}
			return value;
		}

		private static int IndexOfMin(SlowCall[] slots, int count)
		{
			var index = 0;
			for (var i = 1; i < count; i++)
			{
				if (slots[i].Ticks < slots[index].Ticks)
					index = i;
			}
			return index;
		}

		/// <summary>Resolves the first frame outside this probe, Harmony and the traverser itself.</summary>
		/// <remarks>
		/// Called on a sample only: a stack walk costs about a microsecond, which would be a visible
		/// share of a 10 us traversal if it ran on every call.
		/// </remarks>
		private static MethodBase CaptureCaller()
		{
			try
			{
				var trace = new StackTrace(1, false);
				for (var i = 0; i < trace.FrameCount; i++)
				{
					var method = trace.GetFrame(i)?.GetMethod();
					if (method == null)
						continue;
					var type = method.DeclaringType;
					if (type == null || IsInternalFrame(type))
						continue;
					return method;
				}
			}
			catch (Exception)
			{
				// A stack walk must never take the probe down; a missing caller just drops the row.
			}
			return null;
		}

		private static bool IsInternalFrame(Type type)
		{
			if (type == typeof(RegionBfsProbe) || type == typeof(FloodFiller) ||
				type == typeof(RegionTraverser))
				return true;
			// RegionTraverser.BFSWorker and the lambdas vanilla wraps around the delegates.
			if (type.DeclaringType == typeof(RegionTraverser) ||
				type.DeclaringType == typeof(FloodFiller))
				return true;
			// Every Harmony entry point in the patch file is named Probe_*.
			return type.Name.StartsWith("Probe_", StringComparison.Ordinal);
		}

		private static string NameOf(MethodBase method)
		{
			if (method == null)
				return "?";
			var type = method.DeclaringType;
			return type == null ? method.Name : type.Name + "." + method.Name;
		}

		// =======================================================================================
		// Window
		// =======================================================================================

		/// <summary>Closes the 600-tick window driven by TickManager.DoSingleTick.</summary>
		internal static void Tick(long frameTicks)
		{
			_frameTicks += frameTicks > 0 ? frameTicks : 0;
			if (++_windowTicks < WindowTicks)
				return;
			_windowTicks = 0;
			var ticks = _frameTicks;
			Dump(ticks);
			Reset();
		}

		private static void Dump(long frameTicks)
		{
			try
			{
				if (_bfsCalls == 0 && _floodCalls == 0 && _rbCalls == 0 && _rmCalls == 0 &&
					_rstCalls == 0 && _rshCalls == 0 && _dshCalls == 0 &&
					_phaseCalls[(int)Phase.DirtySet] == 0)
					return;

				var sb = new StringBuilder(8192);
				var settings = YaOptGlobal.Settings;
				var maps = Find.Maps?.Count ?? 0;
				var pawns = 0;
				if (Find.Maps != null)
				{
					for (var i = 0; i < Find.Maps.Count; i++)
						pawns += Find.Maps[i].mapPawns?.AllPawnsCount ?? 0;
				}

				var floorNs = MeasureTimerFloorNs();
				var frameMs = frameTicks / PerMs;

				sb.AppendLine("[YaOpt-RegionProbe] ===== window " + WindowTicks +
					" ticks | " + maps + " map(s) | " + pawns + " pawns =====");
				sb.AppendLine("[YaOpt-RegionProbe] CONFIG: regionQueryFast=" +
					Flag(settings?.OptRegionQueryFast) + " (" +
					(PrepatcherState.RegionQueryFastActive ? "active" : "inactive") +
					", hint=" + (PrepatcherState.RegionCleanHintPatched ? "yes" : "no") + ")" +
					"; roomStatsThrottle=" + Flag(settings?.OptRoomStatsThrottle) +
					"; roomThingsCache=" + Flag(settings?.OptRoomThingsCache) +
					"; regionDistFilter=" + Flag(settings?.OptRegionProcessorDistFilter) +
					"; closestValidatorFirst=" + Flag(settings?.OptClosestValidatorFirst) +
					"; closestEarlyOutIterator=" + Flag(settings?.OptClosestEarlyOutIteratorCheck) +
					"; foodPlantBfs=" + Flag(settings?.OptFoodPlantSearchBfs) +
					"; workers=" + RegionTraverser.NumWorkers +
					"; instrumented region=" + (BfsInstrumented ? "yes" : "no") +
					", flood=" + (FloodInstrumented ? "yes" : "no") +
					"; timer floor=" + floorNs.ToString("F1") + " ns/pair");

				sb.AppendLine("[YaOpt-RegionProbe] FRAME: " + frameMs.ToString("F1") +
					" ms DoSingleTick = " + (frameMs / WindowTicks).ToString("F3") +
					" ms/tick | " + _mapUpdates + " MapUpdate frames" +
					(_mapUpdates > 0 ? " (" + (frameMs / _mapUpdates).ToString("F3") + " ms/frame)" : ""));

				AppendTotals(sb, frameTicks);
				AppendBfs(sb);
				AppendFlood(sb);
				AppendRebuild(sb, frameTicks);
				AppendMaker(sb);
				AppendRoom(sb, frameTicks);
				AppendDirty(sb);

				sb.AppendLine("[YaOpt-RegionProbe] NOTE: caller tables are 1-in-" + (CaptureMask + 1) +
					" samples scaled up (the first " + FirstCaptures + " calls of the window are always " +
					"sampled); predicate times are 1-in-" + (PredicateMask + 1) + " means; all times are " +
					"inclusive, so a nested traversal is inside its parent's processor column.");

				YaOptMod.Log(sb.ToString());
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("[YaOpt-RegionProbe] dump failed: " + ex);
			}
		}

		private static void AppendTotals(StringBuilder sb, long frameTicks)
		{
			sb.AppendLine("[YaOpt-RegionProbe] TOTAL: region bfs " + Ms(_bfsTicks) + " ms (" +
				Share(_bfsTicks, frameTicks) + "), cell flood " + Ms(_floodTicks) + " ms (" +
				Share(_floodTicks, frameTicks) + "), rebuild " + Ms(_rbTicks) + " ms (" +
				Share(_rbTicks, frameTicks) + "), region maker " + Ms(_rmTicks) + " ms (" +
				Share(_rmTicks, frameTicks) + "), room stats " + Ms(_rstTicks) + " ms, room shape " +
				Ms(_rshTicks) + " ms, district notify " + Ms(_dshTicks) +
				" ms; do not add these (maker and flood are inside rebuild, rebuild is inside its callers)");
		}

		private static void AppendBfs(StringBuilder sb)
		{
			if (_bfsCalls == 0)
			{
				sb.AppendLine("[YaOpt-RegionProbe] REGION BFS: no traversal in this window");
				return;
			}

			var predEst = Estimate(_bfsPredTicks, _bfsPredSamples, _bfsPredicates);
			var walkTicks = _bfsTicks - _bfsProcTicks - predEst;
			if (walkTicks < 0)
				walkTicks = 0;

			sb.AppendLine("[YaOpt-RegionProbe] REGION BFS: " + _bfsCalls + " calls, " + Ms(_bfsTicks) +
				" ms (" + (_bfsTicks / PerMs / WindowTicks).ToString("F4") + " ms/tick), us/call p50 " +
				Pct(_bfsTimes, 0.50) + " p90 " + Pct(_bfsTimes, 0.90) + " max " + Ms(_bfsMaxTicks) +
				" | regions dequeued " + _bfsVisits + " (mean " +
				(_bfsVisits / (double)_bfsCalls).ToString("F1") + ", max " + _bfsMaxVisits + ")");
			sb.AppendLine("[YaOpt-RegionProbe]   split: processor " + Ms(_bfsProcTicks) + " ms (" +
				Share(_bfsProcTicks, _bfsTicks) + " of bfs, " + Us(_bfsProcTicks, _bfsProcessors) +
				" us/call over " + _bfsProcessors + "); entry predicate " +
				PredicateNs(_bfsPredTicks, _bfsPredSamples) + " ns/call sampled (" + _bfsPredicates +
				" calls, est " + Ms(predEst) + "); walk " + Ms(walkTicks) + " ms (" +
				Share(walkTicks, _bfsTicks) + ")");
			sb.AppendLine("[YaOpt-RegionProbe]   shape: bounded-limit " + _bfsBounded + ", reached-limit " +
				_bfsHitLimit + ", empty " + _bfsEmpty + ", nested " + _bfsNested + ", threw " + _bfsThrew +
				"; instrumented=" + (BfsInstrumented ? "yes" : "no (transpiler fallback)"));

			sb.AppendLine("[YaOpt-RegionProbe] BFS BY KIND:");
			sb.AppendLine("[YaOpt-RegionProbe]   " + Pad("kind", 16) + "   calls       ms" +
				"  us/call  regions/call");
			for (var i = 0; i < _bfsKindCalls.Length; i++)
			{
				if (_bfsKindCalls[i] == 0)
					continue;
				sb.AppendLine("[YaOpt-RegionProbe]   " + Pad(KindNames[i], 16) + " " +
					_bfsKindCalls[i].ToString().PadLeft(7) + " " + Ms(_bfsKindTicks[i]).PadLeft(8) + " " +
					Us(_bfsKindTicks[i], _bfsKindCalls[i]).PadLeft(8) + " " +
					(_bfsKindVisits[i] / (double)_bfsKindCalls[i]).ToString("F1").PadLeft(13));
			}

			sb.AppendLine("[YaOpt-RegionProbe] BFS BY ROOT TYPE:");
			sb.AppendLine("[YaOpt-RegionProbe]   " + Pad("root type", 16) + "   calls       ms" +
				"  us/call  regions/call");
			for (var i = 0; i < _typeCalls.Length; i++)
			{
				if (_typeCalls[i] == 0)
					continue;
				sb.AppendLine("[YaOpt-RegionProbe]   " + Pad(TypeNames[i], 16) + " " +
					_typeCalls[i].ToString().PadLeft(7) + " " + Ms(_typeTicks[i]).PadLeft(8) + " " +
					Us(_typeTicks[i], _typeCalls[i]).PadLeft(8) + " " +
					(_typeVisits[i] / (double)_typeCalls[i]).ToString("F1").PadLeft(13));
			}

			AppendCallers(sb, "BFS CALLERS (sampled)", _bfsCallers, _bfsCallerCount);
			AppendSlow(sb, "BFS SLOWEST (>= " + SlowCallMs + " ms, exact)", _bfsSlow, _bfsSlowCount,
				"regions", "limit", KindNames);
		}

		private static void AppendFlood(StringBuilder sb)
		{
			if (_floodCalls == 0)
			{
				sb.AppendLine("[YaOpt-RegionProbe] CELL FLOOD: no FloodFill in this window");
				return;
			}

			var predEst = Estimate(_floodPredTicks, _floodPredSamples, _floodPredicates);
			var walkTicks = _floodTicks - _floodProcTicks - predEst;
			if (walkTicks < 0)
				walkTicks = 0;

			sb.AppendLine("[YaOpt-RegionProbe] CELL FLOOD: " + _floodCalls + " calls, " + Ms(_floodTicks) +
				" ms (" + (_floodTicks / PerMs / WindowTicks).ToString("F4") + " ms/tick), us/call p50 " +
				Pct(_floodTimes, 0.50) + " p90 " + Pct(_floodTimes, 0.90) + " max " + Ms(_floodMaxTicks) +
				" | cells " + _floodCells + " (mean " + (_floodCells / (double)_floodCalls).ToString("F1") +
				", max " + _floodMaxCellsSeen + "), " + PerCell(_floodTicks, _floodCells) +
				" per cell, capped " + _floodCapped + ", nested " + _floodNested + ", threw " + _floodThrew);
			sb.AppendLine("[YaOpt-RegionProbe]   split: processor " + Ms(_floodProcTicks) + " ms (" +
				Share(_floodProcTicks, _floodTicks) + " of flood, " + Us(_floodProcTicks, _floodProcessors) +
				" us/call over " + _floodProcessors + " processors); pass predicate " +
				PredicateNs(_floodPredTicks, _floodPredSamples) + " ns/call sampled (" + _floodPredicates +
				" calls, est " + Ms(predEst) + "); walk " + Ms(walkTicks) + " ms (" +
				Share(walkTicks, _floodTicks) + "); instrumented=" +
				(FloodInstrumented ? "yes" : "no (transpiler fallback)"));

			sb.AppendLine("[YaOpt-RegionProbe] FLOOD BY GROUP:");
			sb.AppendLine("[YaOpt-RegionProbe]   " + Pad("group", 14) + "   calls       ms" +
				"  cells/call      ns/cell");
			for (var i = 0; i < _floodGroupCalls.Length; i++)
			{
				if (_floodGroupCalls[i] == 0)
					continue;
				sb.AppendLine("[YaOpt-RegionProbe]   " + Pad(FloodGroupNames[i], 14) + " " +
					_floodGroupCalls[i].ToString().PadLeft(7) + " " + Ms(_floodGroupTicks[i]).PadLeft(8) +
					" " + (_floodGroupCells[i] / (double)_floodGroupCalls[i]).ToString("F1").PadLeft(11) +
					" " + PerCell(_floodGroupTicks[i], _floodGroupCells[i]).PadLeft(12));
			}

			AppendCallers(sb, "FLOOD CALLERS (sampled)", _floodCallers, _floodCallerCount);
			AppendSlow(sb, "FLOOD SLOWEST (>= " + SlowCallMs + " ms, exact)", _floodSlow,
				_floodSlowCount, "cells", "limit", FloodGroupNames);
		}

		private static void AppendCallers(StringBuilder sb, string title, CallerRow[] rows, int count)
		{
			if (count == 0)
				return;

			var order = new int[count];
			for (var i = 0; i < count; i++)
				order[i] = i;
			Array.Sort(order, (a, b) => rows[b].Ticks.CompareTo(rows[a].Ticks));

			var scale = CaptureMask + 1;
			sb.AppendLine("[YaOpt-RegionProbe] " + title + " (scaled by " + scale + "):");
			sb.AppendLine("[YaOpt-RegionProbe]   " + Pad("caller", 42) +
				"  samples   calls~      ms~  us/call  work/call");
			for (var i = 0; i < order.Length && i < MaxRows; i++)
			{
				var row = rows[order[i]];
				var calls = row.Samples * scale;
				var ticks = row.Ticks * scale;
				sb.AppendLine("[YaOpt-RegionProbe]   " + Pad(row.Name, 42) + " " +
					row.Samples.ToString().PadLeft(8) + " " + calls.ToString().PadLeft(8) + " " +
					(ticks / PerMs).ToString("F2").PadLeft(8) + " " + Us(ticks, calls).PadLeft(8) + " " +
					(row.Samples > 0 ? (row.Work / (double)row.Samples).ToString("F1") : "0").PadLeft(10));
			}
			if (order.Length > MaxRows)
				sb.AppendLine("[YaOpt-RegionProbe]   ... " + (order.Length - MaxRows) + " more caller(s)");
		}

		private static void AppendSlow(StringBuilder sb, string title, SlowCall[] slots, int count,
			string workLabel, string limitLabel, string[] keyNames)
		{
			if (count == 0)
				return;

			var order = new int[count];
			for (var i = 0; i < count; i++)
				order[i] = i;
			Array.Sort(order, (a, b) => slots[b].Ticks.CompareTo(slots[a].Ticks));

			sb.AppendLine("[YaOpt-RegionProbe] " + title + ":");
			for (var i = 0; i < order.Length; i++)
			{
				var slot = slots[order[i]];
				var key = slot.Key >= 0 && slot.Key < keyNames.Length ? keyNames[slot.Key] : "?";
				sb.AppendLine("[YaOpt-RegionProbe]   " + Ms(slot.Ticks) + " ms, " + workLabel + " " +
					slot.Work + ", " + limitLabel + " " + slot.Limit + ", " + key + ", " +
					(slot.Caller ?? "?"));
			}
		}

		private static void AppendRebuild(StringBuilder sb, long frameTicks)
		{
			if (_rbCalls == 0 && _rbEmptyFrames == 0 && _rbAllCalls == 0)
			{
				sb.AppendLine("[YaOpt-RegionProbe] REGION REBUILD: no rebuild in this window");
				return;
			}

			sb.AppendLine("[YaOpt-RegionProbe] REGION REBUILD: " + _rbCalls + " work frame(s) of " +
				(_rbCalls + _rbEmptyFrames) + " calls, " + Ms(_rbTicks) + " ms (" +
				Share(_rbTicks, frameTicks) + " of frame, " +
				(_rbCalls > 0 ? (_rbTicks / PerUs / _rbCalls).ToString("F0") : "0") +
				" us/work frame)" +
				(_rbCalls > 0 ? ", max " + Ms(_rbMaxTicks) + " ms at tick " + _rbMaxTicksAt : ""));
			sb.AppendLine("[YaOpt-RegionProbe]   volume: dirty cells " + _rbDirtyCells + " (" +
				(_rbCalls > 0 ? (_rbDirtyCells / (double)_rbCalls).ToString("F1") : "0") +
				"/frame), new regions " + _rbNewRegions + ", region groups " + _rbGroups +
				", new districts " + _rbNewDistricts + ", reused districts " + _rbReusedDistricts +
				", room groups " + _rbRoomGroups + ", new rooms " + _rbNewRooms +
				", reused rooms " + _rbReusedRooms);

			long accounted = 0;
			for (var i = 0; i <= (int)Phase.Notify; i++)
				accounted += _phaseTicks[i];

			sb.AppendLine("[YaOpt-RegionProbe]   " + Pad("phase", 22) + "       ms   %frame      calls" +
				"   us/call");
			for (var i = 0; i <= (int)Phase.FloodRooms; i++)
			{
				if (_phaseCalls[i] == 0)
					continue;
				sb.AppendLine("[YaOpt-RegionProbe]   " + Pad(PhaseNames[i], 22) + " " +
					Ms(_phaseTicks[i]).PadLeft(8) + " " + Share(_phaseTicks[i], _rbTicks).PadLeft(7) + "% " +
					_phaseCalls[i].ToString().PadLeft(10) + " " +
					Us(_phaseTicks[i], _phaseCalls[i]).PadLeft(9) +
					(i == (int)Phase.FloodRooms ? "  (nested, not in the sum)" : ""));
			}

			var residual = _rbTicks - accounted;
			if (residual < 0)
				residual = 0;
			sb.AppendLine("[YaOpt-RegionProbe]   residual (clear + SetAllClean + RegionsRoomsChanged) " +
				Ms(residual) + " ms (" + Share(residual, _rbTicks) + ")");

			if (_rbAllCalls > 0)
				sb.AppendLine("[YaOpt-RegionProbe] REBUILD ALL: " + _rbAllCalls + " call(s), " +
					Ms(_rbAllTicks) + " ms including SetAllDirty (the whole map set dirty)");
		}

		private static void AppendMaker(StringBuilder sb)
		{
			if (_rmCalls == 0)
				return;

			var steps = _phaseTicks[(int)Phase.MakerFlood] + _phaseTicks[(int)Phase.MakerLinks] +
				_phaseTicks[(int)Phase.MakerListers];
			sb.AppendLine("[YaOpt-RegionProbe] REGION MAKER: " + _rmCalls + " generation(s), " +
				Ms(_rmTicks) + " ms, " + Us(_rmTicks, _rmCalls) + " us/region, empty " + _rmEmpty +
				", cells/region p50 " + Pct(_rmCellCounts, 0.50) + " p90 " + Pct(_rmCellCounts, 0.90) +
				" max " + _rmMaxCells + ", max call " + Ms(_rmMaxTicks) + " ms");
			sb.AppendLine("[YaOpt-RegionProbe]   steps: flood " + Ms(_phaseTicks[(int)Phase.MakerFlood]) +
				" ms, links " + Ms(_phaseTicks[(int)Phase.MakerLinks]) + " ms, listers " +
				Ms(_phaseTicks[(int)Phase.MakerListers]) + " ms (" + Share(steps, _rmTicks) + " of maker)");
		}

		private static void AppendRoom(StringBuilder sb, long frameTicks)
		{
			if (_rshCalls == 0 && _rstCalls == 0 && _dshCalls == 0)
				return;

			sb.AppendLine("[YaOpt-RegionProbe] ROOM: shape-changed " + _rshCalls + " calls, " +
				Ms(_rshTicks) + " ms (" + Share(_rshTicks, frameTicks) + "), max " + Ms(_rshMaxTicks) +
				" ms; district notify " + _dshCalls + " calls, " + Ms(_dshTicks) + " ms (" +
				Share(_dshTicks, frameTicks) + "), max " + Ms(_dshMaxTicks) + " ms");
			sb.AppendLine("[YaOpt-RegionProbe]   stats recompute " + _rstCalls + " calls, " +
				Ms(_rstTicks) + " ms (" + Share(_rstTicks, frameTicks) + " of frame), " +
				Us(_rstTicks, _rstCalls) + " us/call, max " + Ms(_rstMaxTicks) + " ms | full pass " +
				_rstFull + ", bailed " + _rstBail);
		}

		private static void AppendDirty(StringBuilder sb)
		{
			var set = (int)Phase.DirtySet;
			var all = (int)Phase.DirtyAll;
			var clean = (int)Phase.DirtyClean;
			if (_phaseCalls[set] == 0 && _phaseCalls[all] == 0 && _phaseCalls[clean] == 0)
				return;

			sb.AppendLine("[YaOpt-RegionProbe] DIRTY: set-region-dirty " + _phaseCalls[set] +
				" calls, " + Ms(_phaseTicks[set]) + " ms (" + Us(_phaseTicks[set], _phaseCalls[set]) +
				" us/call); set-all-dirty " + _phaseCalls[all] + " calls, " + Ms(_phaseTicks[all]) +
				" ms; set-all-clean " + _phaseCalls[clean] + " calls, " + Ms(_phaseTicks[clean]) + " ms");
		}

		private static long Estimate(long sampledTicks, long samples, long calls)
		{
			if (samples <= 0 || calls <= 0)
				return 0;
			return sampledTicks * calls / samples;
		}

		private static string PredicateNs(long ticks, long samples)
		{
			return samples > 0 ? (ticks / PerNs / samples).ToString("F1") : "-";
		}

		private static string PerCell(long ticks, long cells)
		{
			return cells > 0 ? (ticks / PerNs / cells).ToString("F1") + " ns" : "-";
		}

		private static string Flag(OptimizationOption option)
		{
			// Applied, not Enabled: this line describes the patch set that is loaded, not the slider.
			return option != null && option.Applied ? "on" : "off";
		}

		private static string Share(long part, long whole)
		{
			return whole > 0 ? (part * 100.0 / whole).ToString("F2") + "%" : "-";
		}

		private static string Ms(long ticks)
		{
			return (ticks / PerMs).ToString("F2");
		}

		private static string Us(long ticks, long calls)
		{
			return calls > 0 ? (ticks / PerUs / calls).ToString("F1") : "0";
		}

		private static double Pct(List<long> values, double p)
		{
			if (values.Count == 0)
				return 0;
			var copy = values.ToArray();
			Array.Sort(copy);
			var index = (int)(p * (copy.Length - 1) + 0.5);
			if (index < 0)
				index = 0;
			if (index >= copy.Length)
				index = copy.Length - 1;
			return Math.Round(copy[index] / PerMs, 3);
		}

		private static string Pad(string value, int width)
		{
			if (value == null)
				value = "?";
			return value.Length >= width ? value : value.PadRight(width);
		}

		private static double MeasureTimerFloorNs()
		{
			const int pairs = 2048;
			var acc = 0L;
			for (var i = 0; i < pairs; i++)
			{
				var start = Stopwatch.GetTimestamp();
				var end = Stopwatch.GetTimestamp();
				acc += end - start;
			}
			return acc / PerNs / pairs;
		}

		private static void Reset()
		{
			_frameTicks = 0;
			_mapUpdates = 0;

			_bfsCalls = 0;
			_bfsTicks = 0;
			_bfsVisits = 0;
			_bfsProcessors = 0;
			_bfsProcTicks = 0;
			_bfsPredicates = 0;
			_bfsPredTicks = 0;
			_bfsPredSamples = 0;
			_bfsEmpty = 0;
			_bfsBounded = 0;
			_bfsHitLimit = 0;
			_bfsNested = 0;
			_bfsThrew = 0;
			_bfsMaxTicks = 0;
			_bfsMaxVisits = 0;
			_bfsDepth = 0;
			Array.Clear(_bfsKindCalls, 0, _bfsKindCalls.Length);
			Array.Clear(_bfsKindTicks, 0, _bfsKindTicks.Length);
			Array.Clear(_bfsKindVisits, 0, _bfsKindVisits.Length);
			Array.Clear(_typeCalls, 0, _typeCalls.Length);
			Array.Clear(_typeTicks, 0, _typeTicks.Length);
			Array.Clear(_typeVisits, 0, _typeVisits.Length);
			Array.Clear(_kindDepth, 0, _kindDepth.Length);
			_bfsTimes.Clear();
			_bfsCallerCount = 0;
			_bfsSlowCount = 0;
			_bfsSlowMin = 0;

			_floodCalls = 0;
			_floodTicks = 0;
			_floodCells = 0;
			_floodProcessors = 0;
			_floodProcTicks = 0;
			_floodPredicates = 0;
			_floodPredTicks = 0;
			_floodPredSamples = 0;
			_floodNested = 0;
			_floodThrew = 0;
			_floodMaxTicks = 0;
			_floodMaxCellsSeen = 0;
			_floodCapped = 0;
			_floodDepth = 0;
			_floodInstance = null;
			Array.Clear(_floodGroupCalls, 0, _floodGroupCalls.Length);
			Array.Clear(_floodGroupTicks, 0, _floodGroupTicks.Length);
			Array.Clear(_floodGroupCells, 0, _floodGroupCells.Length);
			_floodTimes.Clear();
			_floodCallerCount = 0;
			_floodSlowCount = 0;
			_floodSlowMin = 0;

			_rbDepth = 0;
			_rbOpen = 0;
			_rbPhaseRan = false;
			_rbCalls = 0;
			_rbEmptyFrames = 0;
			_rbTicks = 0;
			_rbDirtyCells = 0;
			_rbMaxTicks = 0;
			_rbMaxTicksAt = 0;
			_rbAllCalls = 0;
			_rbAllTicks = 0;
			_allRebuildStart = 0;
			_rbNewRegions = 0;
			_rbGroups = 0;
			_rbNewDistricts = 0;
			_rbReusedDistricts = 0;
			_rbRoomGroups = 0;
			_rbNewRooms = 0;
			_rbReusedRooms = 0;
			Array.Clear(_phaseTicks, 0, _phaseTicks.Length);
			Array.Clear(_phaseCalls, 0, _phaseCalls.Length);

			_rmOpen = 0;
			Array.Clear(_rmFlooded, 0, _rmFlooded.Length);
			_rmCalls = 0;
			_rmEmpty = 0;
			_rmTicks = 0;
			_rmCells = 0;
			_rmMaxCells = 0;
			_rmMaxTicks = 0;
			_rmCellCounts.Clear();

			_rstCalls = 0;
			_rstTicks = 0;
			_rstFull = 0;
			_rstBail = 0;
			_rstMaxTicks = 0;
			_rshCalls = 0;
			_rshTicks = 0;
			_rshMaxTicks = 0;
			_dshCalls = 0;
			_dshTicks = 0;
			_dshMaxTicks = 0;

			// The caller rows are dropped with the window: a new window re-resolves the handful of
			// entry points that are still live, which costs one stack walk per row.
			Array.Clear(_bfsCallers, 0, _bfsCallers.Length);
			Array.Clear(_floodCallers, 0, _floodCallers.Length);
			Array.Clear(_bfsSlow, 0, _bfsSlow.Length);
			Array.Clear(_floodSlow, 0, _floodSlow.Length);
		}

		// =======================================================================================
		// Transpilers
		// =======================================================================================

		/// <summary>
		/// Rewrites the region loop's dequeue and its two delegate calls. Every anchor is located
		/// and validated before anything is written; a mismatch returns the original sequence.
		/// </summary>
		internal static IEnumerable<CodeInstruction> TranspileRegionBfs(
			IEnumerable<CodeInstruction> instructions)
		{
			var list = new List<CodeInstruction>(instructions);
			var dequeue = AccessTools.Method(typeof(RegionBfsProbe), nameof(TrackDequeue));
			var processor = AccessTools.Method(typeof(RegionBfsProbe), nameof(TrackProcessor));
			var entry = AccessTools.Method(typeof(RegionBfsProbe), nameof(TrackEntry));
			if (dequeue == null || processor == null || entry == null)
			{
				Warn("probe targets could not be resolved", "region traversal");
				return list;
			}

			var dequeueAt = -1;
			var processorAt = -1;
			var entryAt = -1;
			for (var i = 0; i < list.Count; i++)
			{
				var code = list[i];
				if (code.opcode != OpCodes.Callvirt)
					continue;
				if (!(code.operand is MethodInfo method))
					continue;

				if (IsRegionDequeue(method))
				{
					if (dequeueAt >= 0)
					{
						Warn("found more than one Queue<Region>.Dequeue", "region traversal");
						return list;
					}
					dequeueAt = i;
					continue;
				}
				if (method.DeclaringType == typeof(RegionProcessor))
				{
					if (processorAt >= 0)
					{
						Warn("found more than one RegionProcessor.Invoke", "region traversal");
						return list;
					}
					processorAt = i;
					continue;
				}
				if (method.DeclaringType == typeof(RegionEntryPredicate))
				{
					if (entryAt >= 0)
					{
						Warn("found more than one RegionEntryPredicate.Invoke", "region traversal");
						return list;
					}
					entryAt = i;
				}
			}

			if (dequeueAt < 0 || processorAt < 0 || entryAt < 0)
			{
				Warn("anchors missing (dequeue=" + dequeueAt + ", processor=" + processorAt +
					", entry=" + entryAt + ")", "region traversal");
				return list;
			}
			if (!(dequeueAt < processorAt && processorAt < entryAt))
			{
				Warn("anchors out of the expected order", "region traversal");
				return list;
			}

			// In-place replacement only: no instruction is inserted or removed, so every label,
			// branch target and exception block stays exactly where vanilla put it.
			list[dequeueAt].opcode = OpCodes.Call;
			list[dequeueAt].operand = dequeue;
			list[processorAt].opcode = OpCodes.Call;
			list[processorAt].operand = processor;
			list[entryAt].opcode = OpCodes.Call;
			list[entryAt].operand = entry;

			BfsInstrumented = true;
			return list;
		}

		/// <summary>Rewrites the flood loop's processor and pass-predicate calls.</summary>
		/// <remarks>
		/// The pass predicate is called from three places in the vanilla body (the root rejection,
		/// the rememberParents warm-up and the neighbour test) and all three are the caller's own
		/// work, so all three are counted and sampled the same way.
		/// </remarks>
		internal static IEnumerable<CodeInstruction> TranspileFlood(
			IEnumerable<CodeInstruction> instructions)
		{
			var list = new List<CodeInstruction>(instructions);
			var cell = AccessTools.Method(typeof(RegionBfsProbe), nameof(TrackCell));
			var pass = AccessTools.Method(typeof(RegionBfsProbe), nameof(TrackPass));
			if (cell == null || pass == null)
			{
				Warn("probe targets could not be resolved", "cell flood");
				return list;
			}

			var processorAt = -1;
			var passAt = new List<int>(4);
			for (var i = 0; i < list.Count; i++)
			{
				var code = list[i];
				if (code.opcode != OpCodes.Callvirt)
					continue;
				if (!(code.operand is MethodInfo method))
					continue;

				if (method.DeclaringType == typeof(Func<IntVec3, int, bool>))
				{
					if (processorAt >= 0)
					{
						Warn("found more than one Func<IntVec3,int,bool>.Invoke", "cell flood");
						return list;
					}
					processorAt = i;
					continue;
				}
				if (method.DeclaringType == typeof(Predicate<IntVec3>))
					passAt.Add(i);
			}

			if (processorAt < 0 || passAt.Count == 0)
			{
				Warn("anchors missing (processor=" + processorAt + ", pass=" + passAt.Count + ")",
					"cell flood");
				return list;
			}
			if (passAt.Count != 3)
			{
				// Vanilla calls passCheck in the root test, the parent warm-up and the neighbour test.
				// A different count still measures correctly, but it means the body moved.
				YaOptMod.Warning("[YaOpt-RegionProbe] transpiler: FloodFill has " + passAt.Count +
					" pass-predicate calls, expected 3; measuring anyway");
			}

			list[processorAt].opcode = OpCodes.Call;
			list[processorAt].operand = cell;
			for (var i = 0; i < passAt.Count; i++)
			{
				var at = passAt[i];
				list[at].opcode = OpCodes.Call;
				list[at].operand = pass;
			}

			FloodInstrumented = true;
			return list;
		}

		/// <summary>True for <c>Queue&lt;Region&gt;.Dequeue</c>.</summary>
		private static bool IsRegionDequeue(MethodInfo method)
		{
			if (method.Name != "Dequeue")
				return false;
			var type = method.DeclaringType;
			if (type == null || !type.IsGenericType)
				return false;
			return type.GetGenericTypeDefinition() == typeof(Queue<>) &&
				type.GetGenericArguments()[0] == typeof(Region);
		}

		private static void Warn(string message, string target)
		{
			YaOptMod.Warning("[YaOpt-RegionProbe] transpiler: " + message + "; " + target +
				" left untouched, totals only");
		}
	}
}
#endif
