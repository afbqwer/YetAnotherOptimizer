using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using RimWorld;
using UnityEngine;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Throttles the per-cell scan of growing settables (grow zones and plant-grower buildings) after a
	/// full scan proved there was no work, so a stable field is not re-enumerated on every think.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla <c>WorkGiver_Grower.PotentialWorkCellsGlobal</c> walks every settable on every pawn's
	/// work-giver scan and runs <c>JobOnCell</c> for each cell, which pays for room/temperature lookups
	/// even when the cell is simply occupied by the wanted plant. The throttle lives on the settable
	/// gate (<c>ExtraRequirements</c>): when a scan of a settable found nothing, the settable is not
	/// yielded for a window, so vanilla skips its cells and its reachability check entirely.
	/// </para>
	/// <para>
	/// A "no work" result only counts when the scan really asked about every cell of the settable, which
	/// takes two independent facts. First, <c>JobGiver_Work.ProcessCell</c> stops asking
	/// <c>HasJobOnCell</c> at the nearest cell that already produced a job, and skips a cell that is
	/// forbidden for the pawn, which for a cell means "outside the pawn's allowed area". Both are replayed
	/// by <see cref="Coverage" /> from the pawn position and the scan's nearest job-bearing cell, so the
	/// comparison is against exactly the cells vanilla was willing to ask about. Second, vanilla calls
	/// <c>ExtraRequirements</c> before <c>CanReach</c>, <c>IsForbidden</c>, <c>IsBurning</c> and
	/// <c>ContainsStaticFire</c>, so a settable can pass the gate and still yield no cell at all, as with
	/// an unreachable or burning field. Only <see cref="NoteCellAsked" /> proves that vanilla went on to
	/// ask about a cell of that settable, and the verdict is settled once the walk of that settable is
	/// over, never at entry: a settable whose scan finds work, or that vanilla rejects before the first
	/// cell, must not pay for a coverage check it can never use.
	/// </para>
	/// <para>
	/// The throttle is global per (giver, settable), not per pawn, so a stable field is skipped by every
	/// pawn's scan and the saving scales with the pawn count. To keep that safe, the verdict is bound to
	/// the pawn that reached it: only a pawn that could actually do the work <em>and</em> whose own scan
	/// covered every cell may authorise a window. A sow scan by a pawn below the crop's
	/// <c>sowMinSkill</c> can still find cut work but cannot push the window out, and one pawn's coverage
	/// is never combined with another pawn's ability. All windows are capped at
	/// <see cref="MaxWindowTicks" /> (one real minute), so any missed event self-heals quickly.
	/// </para>
	/// <para>
	/// Both the harvest and sow givers are throttled. The sow window is a fixed, player-tunable delay
	/// because it doubles as a replant batching knob: delaying replanting lets empty cells accumulate and
	/// replant together, which re-aligns the next batch's maturity. The harvest window is derived from
	/// the plants' growth, because a plant reaching maturity is a pure numeric transition with no cheap
	/// entity event to hook; the window is a lower bound on the earliest maturity so it never outlasts a
	/// plant.
	/// </para>
	/// <para>
	/// Compatibility patches let modded grow-zone givers and farming-drone work scans participate. A
	/// giver that does not derive from the vanilla sow class is treated as sowing when its type or def
	/// name contains <c>Sow</c>; everything else uses the growth-derived harvest window.
	/// </para>
	/// <para>
	/// The scan cursor is plain static state rather than thread-local, because work scans are serial on the
	/// main thread and the cursor is read once per cell. A second scan running concurrently would interleave
	/// cursors and could authorise a window for a settable that was never walked, so the setting says the
	/// same thing to the player: this optimization is not compatible with mods that scan a work type in
	/// parallel.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptGrowerScanThrottle"/>
	/// <seealso cref="YaOptSettings.GrowerSowThrottleTicks"/>
	internal static class GrowerScanThrottle
	{
		/// <summary>Minimum window, matching the original self-healing fallback.</summary>
		private const int BaseWindowTicks = 300;

		/// <summary>Upper bound so any missed event is picked up within one real minute.</summary>
		private const int MaxWindowTicks = 3600;

		/// <summary>
		/// Vanilla starting closest-cell distance. <c>JobGiver_Work</c> skips every cell at or beyond it even
		/// before any job is found, so a replay of that filter has to start from the same value.
		/// </summary>
		private const float InitialBestDist = 99999f;

		private const int TickLongInterval = GenTicks.TickLongInterval;

		/// <summary>Growth above which <c>Plant.LifeStage</c> reports <c>Mature</c>.</summary>
		private const float MatureGrowth = 0.999f;

		private sealed class SettableState
		{
			public int NextScanTick;
			public int ScanTick;
			public bool Found;

			/// <summary>
			/// Set when a pawn that could do the work asked about every cell vanilla was willing to ask
			/// about, and none of them produced a job. Decided per pawn in <see cref="NoteScanStarted" />
			/// and committed by <see cref="NoteCellAsked" />, so one pawn's coverage is never combined with
			/// another pawn's ability.
			/// </summary>
			public bool Eligible;
		}

		private static readonly Dictionary<WorkGiverDef, ConditionalWeakTable<object, SettableState>> _tables =
			new Dictionary<WorkGiverDef, ConditionalWeakTable<object, SettableState>>();

		/// <summary>Giver whose table was resolved last, and that table.</summary>
		private static WorkGiverDef _tableCacheFor;

		private static ConditionalWeakTable<object, SettableState> _tableCache;

		private static int _scanDepth;

		/// <summary>
		/// Nearest job-bearing cell so far in the giver scan, mirroring the <c>closestDistSquared</c> local
		/// that <c>JobGiver_Work</c> keeps for the same scan.
		/// </summary>
		private static float _bestDist;

		private static WorkGiverDef _scanGiverDef;

		/// <summary>
		/// False until the running giver scan has entered its first settable. Hits seen before that come
		/// from the emergency priority-work re-check, which asks about a single cell outside the cell loop,
		/// and must not narrow the scan's distance.
		/// </summary>
		private static bool _giverScanStarted;

		/// <summary>
		/// Settable entered most recently, held open until vanilla has walked all of its cells so the coverage
		/// check runs only when the scan actually produced nothing.
		/// </summary>
		private static SettableState _pendingState;

		/// <summary>Settable that <see cref="_pendingState" /> belongs to, used to reject foreign cells.</summary>
		private static IPlantToGrowSettable _pendingSettable;

		/// <summary>Giver that entered the pending settable, kept for its skill gate.</summary>
		private static WorkGiver _pendingGiver;

		/// <summary>Pawn that entered the pending settable, kept because coverage is decided per pawn.</summary>
		private static Pawn _pendingPawn;

		/// <summary>
		/// Closest-cell distance as it stood when the pending settable was entered. Vanilla can only shrink it
		/// on a hit, and a hit cancels the window, so this is the cutoff its cells were filtered with even if a
		/// later re-check of the winning target has moved the live value on.
		/// </summary>
		private static float _pendingBestDist;

		/// <summary>Whether vanilla asked about any cell of the pending settable during this scan.</summary>
		private static bool _pendingAsked;

		/// <summary>True only while <c>JobGiver_Work.TryIssueJobPackage</c> is running.</summary>
		internal static bool InScan => _scanDepth > 0;

		internal static void EnterScan()
		{
			_scanDepth++;
			if (_scanDepth == 1)
				ClearScanState();
		}

		internal static void ExitScan()
		{
			if (_scanDepth == 0)
				return;
			_scanDepth--;
			if (_scanDepth == 0)
			{
				// The last settable of the scan has no following entry to settle it.
				SettlePending();
				ClearScanState();
			}
		}

		/// <summary>
		/// Restarts the running closest-cell distance. One think can scan the harvest giver and then the sow
		/// giver, and vanilla keeps a separate distance for each of those scans, so the value must not leak
		/// from one to the next.
		/// </summary>
		private static void BeginGiverScan(WorkGiverDef def)
		{
			if (ReferenceEquals(_scanGiverDef, def))
				return;
			_scanGiverDef = def;
			ClearScanState();
		}

		private static void ClearScanState()
		{
			_bestDist = InitialBestDist;
			_giverScanStarted = false;
			_pendingGiver = null;
			_pendingState = null;
			_pendingSettable = null;
			_pendingPawn = null;
			_pendingBestDist = InitialBestDist;
			_pendingAsked = false;
		}

		private static ConditionalWeakTable<object, SettableState> TableFor(WorkGiverDef def)
		{
			if (_tableCache != null && ReferenceEquals(def, _tableCacheFor))
				return _tableCache;

			if (!_tables.TryGetValue(def, out var table))
			{
				table = new ConditionalWeakTable<object, SettableState>();
				_tables[def] = table;
			}

			_tableCacheFor = def;
			_tableCache = table;
			return table;
		}

		/// <summary>
		/// Prefix for <c>WorkGiver_Grower.ExtraRequirements</c>. Returns false to suppress the settable
		/// for this scan; returns true to let the vanilla gate run.
		/// </summary>
		internal static bool TrySkipScan(WorkGiver giver, IPlantToGrowSettable settable, ref bool result)
		{
			if (!InScan || giver?.def == null || settable == null)
				return true;

			if (!TableFor(giver.def).TryGetValue(settable, out var state))
				return true;

			var now = GenTicks.TicksGame;
			if (state.NextScanTick > now)
			{
				result = false;
				return false;
			}

			// A previous scan finished without work. Settle it once, on the next think in a later tick,
			// so every pawn that thinks within the scan tick contributes to the same conclusion.
			if (state.ScanTick != 0 && !state.Found && now > state.ScanTick)
			{
				state.ScanTick = 0;
				if (state.Eligible)
				{
					var window = WindowFor(giver, settable);
					if (window > 0)
						state.NextScanTick = now + window;
				}
				if (state.NextScanTick > now)
				{
					result = false;
					return false;
				}
			}
			return true;
		}

		/// <summary>
		/// True when vanilla's per-cell filter would have reached every cell of the settable. Replays
		/// <c>JobGiver_Work.ProcessCell</c>, which asks about a cell only when it is strictly closer than
		/// the scan's nearest job-bearing cell and not forbidden for the pawn. Everything that does not
		/// vary per cell is resolved once, before the loop.
		/// </summary>
		private static bool Coverage(IPlantToGrowSettable settable, Pawn pawn, float bestDist)
		{
			if (bestDist <= 0f)
				return false;

			if (!TryGetCellFilter(pawn, out var area))
				return false;

			var pos = pawn.Position;
			var cells = settable.Cells;
			if (cells is IReadOnlyList<IntVec3> list)
			{
				for (var i = 0; i < list.Count; i++)
				{
					if (!WithinScanFilter(list[i], pos, bestDist, area))
						return false;
				}
				return true;
			}

			foreach (var cell in cells)
			{
				if (!WithinScanFilter(cell, pos, bestDist, area))
					return false;
			}
			return true;
		}

		/// <summary>
		/// Resolves the per-cell part of <c>ForbidUtility.IsForbidden(IntVec3, Pawn)</c> that applies to the
		/// whole settable. Returns false when that filter cannot be replayed cheaply, which must never
		/// authorise a window.
		/// </summary>
		private static bool TryGetCellFilter(Pawn pawn, out Area area)
		{
			area = null;
			if (!ForbidUtility.CaresAboutForbidden(pawn, cellTarget: true))
				return true;

			// The squad leash makes every cell beyond a radius forbidden and is not a reusable predicate;
			// those pawns are also skipped by the grower givers in practice, so just stay conservative.
			if (pawn.mindState.maxDistToSquadFlag > 0f)
				return false;

			area = pawn.playerSettings?.EffectiveAreaRestrictionInPawnCurrentMap;
			if (area != null && area.TrueCount <= 0)
				area = null;
			return true;
		}

		private static bool WithinScanFilter(IntVec3 cell, IntVec3 pos, float bestDist, Area area)
		{
			if ((cell - pos).LengthHorizontalSquared >= bestDist)
				return false;
			return area == null || area[cell];
		}

		/// <summary>
		/// Postfix for <c>WorkGiver_Grower.ExtraRequirements</c>. When the vanilla gate passed, settles the
		/// settable of the previous call, marks the start of this tick's scan and snapshots the settable
		/// vanilla is about to walk.
		/// </summary>
		/// <remarks>
		/// <c>PotentialWorkCellsGlobal</c> is a lazy iterator, so vanilla only reaches the next settable after
		/// the cell loop of the current one has finished. That boundary is the earliest point where the result
		/// of the current settable's scan is known, and the coverage check is deferred there.
		/// </remarks>
		internal static void NoteScanStarted(WorkGiver giver, IPlantToGrowSettable settable, Pawn pawn,
			bool ran)
		{
			if (!InScan || !ran || giver?.def == null || settable == null)
				return;

			SettlePending();
			BeginGiverScan(giver.def);
			_giverScanStarted = true;

			var state = GetOrCreate(giver.def, settable);
			var now = GenTicks.TicksGame;
			if (state.ScanTick != now)
			{
				state.ScanTick = now;
				state.Found = false;
				state.Eligible = false;
			}

			_pendingGiver = giver;
			_pendingState = state;
			_pendingSettable = settable;
			_pendingPawn = pawn;
			_pendingBestDist = _bestDist;
			_pendingAsked = false;
		}

		/// <summary>
		/// Resolves the settable entered last, now that vanilla has walked all of its cells. Only a settable
		/// that vanilla actually asked about, and whose walk reached every cell vanilla was willing to ask
		/// about with no hit, may authorise a window; everything else settles for the cost of a few tests.
		/// </summary>
		private static void SettlePending()
		{
			var state = _pendingState;
			if (state == null)
				return;

			var giver = _pendingGiver;
			var settable = _pendingSettable;
			var pawn = _pendingPawn;
			var bestDist = _pendingBestDist;
			var asked = _pendingAsked;
			_pendingGiver = null;
			_pendingState = null;
			_pendingSettable = null;
			_pendingPawn = null;
			_pendingBestDist = InitialBestDist;
			_pendingAsked = false;

			// A hit cancels the window by itself, and a settable vanilla never asked about is not a scan.
			if (!asked || state.Found || pawn == null || settable == null)
				return;

			if (CanAuthorize(giver, settable, pawn) && Coverage(settable, pawn, bestDist))
				state.Eligible = true;
		}

		/// <summary>
		/// Prefix for the per-cell job check of every throttled giver. Vanilla reaches it only for a cell of
		/// a settable that passed <c>ExtraRequirements</c> and every settable-level rejection, so this is
		/// the only place that proves a settable was scanned at all. It records that fact; the coverage
		/// verdict itself is settled in <see cref="SettlePending" /> once the walk is over.
		/// </summary>
		internal static void NoteCellAsked(Pawn pawn, IntVec3 cell)
		{
			if (_pendingAsked || _pendingState == null)
				return;

			// Only the first asked cell pays for the owner lookup, and a cell this map attributes to a
			// different settable must not count: a giver's own neighbour fan-out goes through the same
			// method from cells around the winning target. A Building or a Zone is always found by that
			// lookup, so a cell it cannot place is provably not one of ours; a settable of any other type
			// keeps the benefit of the doubt, or it would silently lose its throttle.
			var map = pawn?.Map;
			if (map == null)
				return;
			var owner = cell.GetPlantToGrowSettable(map);
			if (owner != null)
			{
				if (!ReferenceEquals(owner, _pendingSettable))
					return;
			}
			else if (_pendingSettable is Building || _pendingSettable is Zone)
			{
				return;
			}

			_pendingAsked = true;
		}

		/// <summary>
		/// Marks that a per-cell job check succeeded during this tick's scan, so the settable will not be
		/// throttled while it still has work. A cell the map cannot attribute to a settable is credited to the
		/// one being walked, so a modded settable type still records its hits instead of looking empty forever.
		/// </summary>
		internal static void NoteFound(WorkGiver giver, Pawn pawn, IntVec3 cell)
		{
			if (!InScan || pawn?.Map == null || giver?.def == null)
				return;

			BeginGiverScan(giver.def);

			if (_giverScanStarted)
			{
				var dist = (cell - pawn.Position).LengthHorizontalSquared;
				if (dist < _bestDist)
					_bestDist = dist;
			}

			var settable = cell.GetPlantToGrowSettable(pawn.Map);
			SettableState state;
			if (settable != null)
			{
				if (!TableFor(giver.def).TryGetValue(settable, out state))
					return;
			}
			else
			{
				// The cell belongs to no settable this map can place, which is what a modded settable type
				// looks like. The settable vanilla is walking right now is the only candidate it can be, and
				// crediting it can only hold a window back, never grant one.
				state = _pendingState;
				if (state == null)
					return;
			}
			if (state.ScanTick == GenTicks.TicksGame)
				state.Found = true;
		}

		/// <summary>
		/// Clears the throttle for a settable across every giver. Called on player-forced work so the next
		/// automatic scan reacts immediately.
		/// </summary>
		internal static void Invalidate(IPlantToGrowSettable settable)
		{
			if (settable == null)
				return;

			foreach (var table in _tables.Values)
			{
				if (!table.TryGetValue(settable, out var state))
					continue;
				state.NextScanTick = 0;
				state.ScanTick = 0;
				state.Found = false;
				state.Eligible = false;
			}
		}

		private static SettableState GetOrCreate(WorkGiverDef def, IPlantToGrowSettable settable)
		{
			var table = TableFor(def);
			if (!table.TryGetValue(settable, out var state))
			{
				state = new SettableState();
				table.Add(settable, state);
			}
			return state;
		}

		private static bool CanAuthorize(WorkGiver giver, IPlantToGrowSettable settable, Pawn pawn)
		{
			// Harvest givers have no skill gate. Only a sow scan by a pawn that could actually sow the
			// crop may extend the window, so a low-skill farmer cannot freeze a capable one out.
			if (!IsSowGiver(giver) || pawn == null)
				return true;

			var def = settable.GetPlantDefToGrow();
			if (def == null)
				return false;

			var minSkill = def.plant.sowMinSkill;
			if (minSkill <= 0)
				return true;
			if (pawn.skills != null)
				return pawn.skills.GetSkill(SkillDefOf.Plants).Level >= minSkill;

			// Only the vanilla sow giver is known to fall back to a mechanoid's fixed skill level;
			// modded sowers do their own gating so a skill-less pawn must not block them.
			if (giver is WorkGiver_GrowerSow && pawn.IsColonyMech)
				return pawn.RaceProps.mechFixedSkillLevel >= minSkill;
			return true;
		}

		private static int WindowFor(WorkGiver giver, IPlantToGrowSettable settable)
		{
			if (IsSowGiver(giver))
			{
				var ticks = YaOptGlobal.Settings.GrowerSowThrottleTicks;
				return Mathf.Clamp(ticks, 0, MaxWindowTicks);
			}
			return HarvestWindow(settable);
		}

		/// <summary>
		/// True for a giver whose work can be throttled here: the vanilla grower hierarchy and every
		/// modded giver that belongs to the Growing work type. Used to reset the throttle after the
		/// player forces a job.
		/// </summary>
		internal static bool IsGrowerGiver(WorkGiver giver)
		{
			if (giver == null)
				return false;
			if (giver is WorkGiver_Grower)
				return true;
			return giver.def?.workType == WorkTypeDefOf.Growing;
		}

		/// <summary>
		/// True for the vanilla sow giver and for modded grower givers that sow (More Plants' zone
		/// sowers and Drone Factory's farming drone sower). Those use the player-tunable sow window
		/// instead of the growth-derived harvest window.
		/// </summary>
		private static bool IsSowGiver(WorkGiver giver)
		{
			if (giver == null)
				return false;
			if (giver is WorkGiver_GrowerSow)
				return true;

			var typeName = giver.GetType().Name;
			if (typeName.IndexOf("Sow", StringComparison.Ordinal) >= 0)
				return true;

			var defName = giver.def?.defName;
			return defName != null && defName.IndexOf("Sow", StringComparison.Ordinal) >= 0;
		}

		/// <summary>
		/// Lower bound, in ticks, until the first plant on the settable can mature. Vanilla's other
		/// growth-rate factors are all &lt;= 1, and the <see cref="TickLongInterval" /> margin absorbs
		/// the modded factors that go slightly above 1 (More Plants' tandem bonus and VEF's snow bonus
		/// stop at 1.5), so the bound is never later than the real maturity.
		/// </summary>
		private static int HarvestWindow(IPlantToGrowSettable settable)
		{
			var map = settable.Map;
			if (map == null)
				return BaseWindowTicks;

			var minTicks = float.MaxValue;
			var any = false;
			foreach (var cell in settable.Cells)
			{
				var plant = cell.GetPlant(map);
				if (plant == null)
					continue;
				any = true;
				var rate = plant.GrowthRateFactor_Fertility;
				if (rate < 0.01f)
					rate = 0.01f;
				var ticks = (MatureGrowth - plant.Growth) * 60000f * plant.def.plant.growDays / rate;
				if (ticks < minTicks)
					minTicks = ticks;
			}

			if (!any)
				return BaseWindowTicks;

			var window = (int)minTicks - TickLongInterval;
			if (window < BaseWindowTicks)
				window = BaseWindowTicks;
			if (window > MaxWindowTicks)
				window = MaxWindowTicks;
			return window;
		}
	}
}
