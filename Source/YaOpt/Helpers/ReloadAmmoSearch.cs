using System.Collections.Generic;
using RimWorld;
using RimWorld.Utility;
using Verse;
using Verse.AI;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Ammo-def aware implementation of <see cref="ReloadableUtility.FindEnoughAmmo"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla <see cref="RefuelWorkGiverUtility.FindEnoughReservableThings"/> scans every
	/// <see cref="ThingRequestGroup.HaulableEver"/> thing of every traversed region and runs fog,
	/// forbidden and reservation checks before the predicate rejects a thing whose def is not the
	/// ammo def. The same order is kept with the def comparison first, which is side-effect free,
	/// and regions without any thing of the ammo def are skipped through the lister's def index.
	/// The region traversal order and the per-region group list order stay unchanged, so the
	/// chosen stacks and the returned list match vanilla.
	/// </para>
	/// <para>
	/// When the map holds less ammo than the minimum needed, the search returns null immediately;
	/// no reachable, unforbidden, unreserved subset can reach the minimum in that case.
	/// </para>
	/// </remarks>
	internal static class ReloadAmmoSearch
	{
		private sealed class Context
		{
			public readonly Pawn Pawn;

			public readonly ThingDef AmmoDef;

			public readonly IntRange DesiredQuantity;

			public readonly TraverseParms TraverseParms;

			public readonly RegionEntryPredicate EntryPredicate;

			public readonly RegionProcessor Processor;

			public List<Thing> ChosenThings;

			public int AccumulatedQuantity;

			public Context(Pawn pawn, ThingDef ammoDef, IntRange desiredQuantity, TraverseParms traverseParms)
			{
				Pawn = pawn;
				AmmoDef = ammoDef;
				DesiredQuantity = desiredQuantity;
				TraverseParms = traverseParms;
				EntryPredicate = EntryCondition;
				Processor = RegionProcessor;
			}

			private bool EntryCondition(Region from, Region r)
			{
				return r.Allows(TraverseParms, isDestination: false);
			}

			private bool RegionProcessor(Region r)
			{
				var lister = r.ListerThings;
				if (!lister.AnyThingWithDef(AmmoDef))
					return false;
				return ProcessThingList(
					lister.ThingsMatching(ThingRequest.ForGroup(ThingRequestGroup.HaulableEver)), r);
			}

			public bool ProcessThingList(List<Thing> things, Region region)
			{
				for (var i = 0; i < things.Count; i++)
				{
					var thing = things[i];
					if (thing.def != AmmoDef)
						continue;
					if (thing.Fogged() || thing.IsForbidden(Pawn) || !Pawn.CanReserve(thing))
						continue;
					if (ChosenThings != null && ChosenThings.Contains(thing))
						continue;
					if (!ReachabilityWithinRegion.ThingFromRegionListerReachable(thing, region,
							PathEndMode.ClosestTouch, Pawn))
						continue;
					if (ChosenThings == null)
						ChosenThings = new List<Thing>();
					ChosenThings.Add(thing);
					AccumulatedQuantity += thing.stackCount;
					if (AccumulatedQuantity >= DesiredQuantity.max)
						return true;
				}
				return false;
			}
		}

		/// <summary>
		/// Runs the optimized search. Returns false when the vanilla method should run instead.
		/// </summary>
		public static bool TryFind(Pawn pawn, IntVec3 rootCell, IReloadableComp reloadable, bool forceReload,
			out List<Thing> result)
		{
			result = null;
			if (reloadable == null)
				return true;

			// Check every fallback condition before calling the reloadable members so a fallback
			// does not evaluate MinAmmoNeeded/MaxAmmoNeeded twice.
			if (pawn == null)
				return false;
			var map = pawn.Map;
			if (map == null)
				return false;

			var ammoDef = reloadable.AmmoDef;
			if (ammoDef == null)
				return false;

			var region = rootCell.GetRegion(map);
			if (region == null)
				return false;

			var min = reloadable.MinAmmoNeeded(forceReload);
			var max = reloadable.MaxAmmoNeeded(forceReload);

			// The map lister is guaranteed to index every spawned Item def; other categories can be
			// unlisted there (for example invisible motes), so only items use the total-count shortcut.
			if (min > 0 && ammoDef.category == ThingCategory.Item && !HasEnoughOnMap(map, ammoDef, min))
				return true;

			var context = new Context(pawn, ammoDef, new IntRange(min, max), TraverseParms.For(pawn));
			context.ProcessThingList(rootCell.GetThingList(map), region);
			if (context.AccumulatedQuantity < max)
				RegionTraverser.BreadthFirstTraverse(region, context.EntryPredicate, context.Processor, 99999);

			if (context.AccumulatedQuantity >= min)
				result = context.ChosenThings ?? new List<Thing>();
			return true;
		}

		private static bool HasEnoughOnMap(Map map, ThingDef ammoDef, int min)
		{
			var stacks = map.listerThings.ThingsOfDef(ammoDef);
			long total = 0;
			for (var i = 0; i < stacks.Count; i++)
			{
				total += stacks[i].stackCount;
				if (total >= min)
					return true;
			}
			return false;
		}
	}
}