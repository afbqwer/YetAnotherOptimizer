using System.Runtime.CompilerServices;
using Verse;
using YaOpt.Prepatch;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Maintained freshness state of a <see cref="RegionGrid"/>.
	/// </summary>
	/// <remarks>
	/// Zero means "not known to be clean", which is the correct answer for a grid that has never
	/// been published, so a default-initialized injected field needs no value initializer.
	/// </remarks>
	public enum RegionCleanState : byte
	{
		/// <summary>Dirty, uninitialized or never published; the vanilla rebuild probe decides.</summary>
		Dirty = 0,

		/// <summary>Published by a rebuild exit with no pending dirty cells.</summary>
		Clean = 1,
	}

	/// <summary>
	/// Reads the region grid without the per-call rebuild bookkeeping when there is nothing to rebuild.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>RegionAndRoomQuery.RegionAt</c> and <c>RegionGrid.GetValidRegionAt</c> both ask
	/// <c>RegionAndRoomUpdater.AnythingToRebuild</c> first, which walks
	/// <c>map</c> -> <c>regionDirtyer</c> -> <c>dirtyCells</c> -> <c>Count</c> on every single lookup
	/// and then still enters <c>TryRebuildDirtyRegionsAndRooms</c>. The answer is stored here
	/// instead: a rebuild exit recomputes it from the same state, and every
	/// <see cref="RegionDirtyer"/> entry point that can dirty the grid clears it. A lookup then reads
	/// one field.
	/// </para>
	/// <para>
	/// The hint is advisory only. It never replaces <c>AnythingToRebuild</c> as the rebuild gate, so
	/// a missed writer can only serve at most one frame of stale rooms: the next
	/// <c>MapUpdate</c> sweep recomputes the hint from the real predicate. Dirtying the grid is also
	/// the only way to invalidate a region, so a stale "clean" can never expose a dead
	/// <see cref="Region"/>: the <c>valid</c> test below still rejects it.
	/// </para>
	/// <para>
	/// The bounds check is intentionally left to the caller: <c>RegionAt</c> returns null silently for
	/// out-of-bounds cells while <c>GetValidRegionAt</c> logs an error, so the caller must fall back to
	/// vanilla for those cells.
	/// </para>
	/// </remarks>
	public static class RegionQueryFast
	{
		/// <summary>
		/// True when the injected hint field exists and its writers were installed. Every accessor
		/// call is gated on this, because an uninjected <c>extern</c> accessor throws.
		/// </summary>
		public static bool HintActive;

		/// <summary>
		/// Called from the entry of every <see cref="RegionDirtyer"/> method that can mark the grid
		/// dirty. Anything that invalidates a region runs through those methods, so this is the
		/// complete write set.
		/// </summary>
		public static void MarkDirty(RegionDirtyer dirtyer)
		{
			if (!HintActive)
				return;

			Map map = dirtyer.map;
			if (map == null)
				return;

			RegionGrid grid = map.regionGrid;
			if (grid == null)
				return;

			grid.RegionState() = RegionCleanState.Dirty;
		}

		/// <summary>
		/// Called before every return of <c>RegionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms</c>.
		/// The answer is recomputed from the state vanilla's <c>AnythingToRebuild</c> reads, so the
		/// two early returns cannot publish a stale "clean": the reentrant one keeps a pending
		/// rebuild dirty, and the no-work one is clean by definition.
		/// </summary>
		public static void MarkCleanIfClean(RegionAndRoomUpdater updater)
		{
			if (!HintActive)
				return;

			Map map = updater.map;
			if (map == null)
				return;

			RegionGrid grid = map.regionGrid;
			if (grid == null)
				return;

			grid.RegionState() = updater.initialized && !map.regionDirtyer.AnyDirty
				? RegionCleanState.Clean
				: RegionCleanState.Dirty;
		}

		/// <summary>
		/// Reads the region at an in-bounds cell when the grid is known to be clean.
		/// </summary>
		/// <returns>
		/// False when the caller must run the vanilla lookup (grid not published as clean).
		/// When true, <paramref name="region"/> is the same value the vanilla lookup would return,
		/// including null for disposed grids and stale entries.
		/// </returns>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool TryGetCleanRegion(Map map, IntVec3 c, out Region region)
		{
			RegionGrid grid = map.regionGrid;
			if (grid.disposed)
			{
				region = null;
				return true;
			}

			if (!HintActive || grid.RegionState() != RegionCleanState.Clean)
			{
				region = null;
				return false;
			}

#if DEBUG
			// Diagnostic builds re-derive the hint on every hit, so a missed dirty writer shows up
			// immediately instead of as a stale room one frame later.
			if (!map.regionAndRoomUpdater.initialized || map.regionDirtyer.AnyDirty)
				Log.ErrorOnce("YaOpt: the region clean hint stayed clean while a rebuild was pending.", 0x5A1A0001);
#endif

			region = grid.regionGrid[map.cellIndices.CellToIndex(c)];
			if (region != null && !region.valid)
				region = null;

			return true;
		}

		/// <summary>
		/// Applies the vanilla <c>RegionAt</c> type mask and the district/room hop to a region the
		/// grid already returned.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static Room RoomFromRegion(Region region, RegionType allowedRegionTypes)
		{
			if (region == null || (region.type & allowedRegionTypes) == 0)
				return null;

			District district = region.District;
			return district != null ? district.Room : null;
		}
	}
}
