using RimWorld;
using System.Collections.Generic;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Prepatch
{
	/// <summary>
	/// Bodies installed into vanilla methods by the built-in Prepatcher.
	/// </summary>
	/// <remarks>
	/// Each method keeps a vanilla fallback so a settings toggle only disables the optimization
	/// without changing the method's observable result.
	/// </remarks>
	public static class PrepatcherMethods
	{
		public static List<Building> AllBuildingsColonistOfDef(ListerBuildings lister, ThingDef def)
		{
			if (PrepatcherState.ListerBuildingsActive)
				return ListerBuildingsCache.GetAllBuildingsColonistOfDef(lister, def);

			var result = ListerBuildings.allBuildingsColonistOfDefResult;
			result.Clear();
			if (def == null)
				return result;

			for (var i = 0; i < lister.allBuildingsColonist.Count; i++)
			{
				var building = lister.allBuildingsColonist[i];
				if (building.def == def)
					result.Add(building);
			}
			return result;
		}

		public static bool ColonistsHaveBuilding(ListerBuildings lister, ThingDef def)
		{
			if (PrepatcherState.ListerBuildingsActive)
				return ListerBuildingsCache.ColonistsHaveBuilding(lister, def);

			if (def == null)
				return false;
			for (var i = 0; i < lister.allBuildingsColonist.Count; i++)
			{
				if (lister.allBuildingsColonist[i].def == def)
					return true;
			}
			return false;
		}

		public static bool ColonistsHaveBuildingWithPowerOn(ListerBuildings lister, ThingDef def)
		{
			if (PrepatcherState.ListerBuildingsActive)
				return ListerBuildingsCache.ColonistsHaveBuildingWithPowerOn(lister, def);
			if (def == null)
				return false;

			var buildings = AllBuildingsColonistOfDef(lister, def);
			for (var i = 0; i < buildings.Count; i++)
			{
				var power = buildings[i].TryGetComp<CompPowerTrader>();
				if (power == null || power.PowerOn)
					return true;
			}
			return false;
		}

		public static List<ImmunityHandler.ImmunityInfo> NeededImmunitiesNow(ImmunityHandler handler)
		{
			return ImmunityCache.NeededImmunitiesNow(handler);
		}

		public static int TotalOpinionOffset(ThoughtHandler handler, Pawn otherPawn)
		{
			return PrepatcherState.SocialOpinionActive
				? SocialOpinionHelper.TotalOpinionOffset(handler, otherPawn)
				: SocialOpinionHelper.VanillaTotalOpinionOffset(handler, otherPawn);
		}

		public static Thought_SituationalSocial TryCreateSocialThought(SituationalThoughtHandler handler,
			ThoughtDef def, Pawn otherPawn)
		{
			return PrepatcherState.SocialOpinionActive
				? SocialOpinionHelper.TryCreateSocialThought(handler, def, otherPawn)
				: SocialOpinionHelper.VanillaTryCreateSocialThought(handler, def, otherPawn);
		}

		public static IEnumerable<Thing> PotentialWorkThingsGlobal(WorkGiver_Scanner scanner, Pawn pawn)
		{
			if (!PrepatcherState.RefuelCandidatesActive ||
				!(scanner is WorkGiver_Refuel) ||
				pawn == null ||
				pawn.Map == null)
				return null;

			return RefuelWorkCandidates.GetCandidates(pawn.Map, scanner);
		}

		/// <summary>
		/// Replacement body for <c>ThingWithComps.Tick</c>. The cache answers the whole method when it
		/// can skip at least one comp; otherwise the vanilla loop runs unchanged.
		/// </summary>
		public static void ThingCompTick(ThingWithComps thing)
		{
			if (ThingCompTickCache.Tick(thing))
				return;

			var comps = thing.comps;
			if (comps == null)
				return;

			var count = comps.Count;
			for (var i = 0; i < count; i++)
				comps[i].CompTick();
		}

		/// <summary>Replacement body for <c>ThingWithComps.TickInterval</c>.</summary>
		public static void ThingCompTickInterval(ThingWithComps thing, int delta)
		{
			if (ThingCompTickCache.TickInterval(thing, delta))
				return;

			var comps = thing.comps;
			if (comps == null)
				return;

			var count = comps.Count;
			for (var i = 0; i < count; i++)
				comps[i].CompTickInterval(delta);
		}

		/// <summary>Replacement body for <c>ThingWithComps.TickRare</c>.</summary>
		public static void ThingCompTickRare(ThingWithComps thing)
		{
			if (ThingCompTickCache.TickRare(thing))
				return;

			var comps = thing.comps;
			if (comps == null)
				return;

			var count = comps.Count;
			for (var i = 0; i < count; i++)
				comps[i].CompTickRare();
		}

		/// <summary>Replacement body for <c>ThingWithComps.TickLong</c>.</summary>
		public static void ThingCompTickLong(ThingWithComps thing)
		{
			if (ThingCompTickCache.TickLong(thing))
				return;

			var comps = thing.comps;
			if (comps == null)
				return;

			var count = comps.Count;
			for (var i = 0; i < count; i++)
				comps[i].CompTickLong();
		}

		/// <summary>
		/// Replacement body for <c>HediffWithComps.PostTick</c>. The cache applies the accumulated
		/// severity itself when it runs, so the fallback here is the exact vanilla body.
		/// </summary>
		public static void HediffPostTick(HediffWithComps hediff)
		{
			if (HediffCompTickCache.PostTick(hediff))
				return;

			var comps = hediff.comps;
			if (comps == null)
				return;

			var severityAdjustment = 0f;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompPostTick(ref severityAdjustment);
			if (severityAdjustment != 0f)
				hediff.Severity += severityAdjustment;
		}

		/// <summary>Replacement body for <c>HediffWithComps.PostTickInterval</c>.</summary>
		public static void HediffPostTickInterval(HediffWithComps hediff, int delta)
		{
			if (HediffCompTickCache.PostTickInterval(hediff, delta))
				return;

			var comps = hediff.comps;
			if (comps == null)
				return;

			var severityAdjustment = 0f;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompPostTickInterval(ref severityAdjustment, delta);
			if (severityAdjustment != 0f)
				hediff.Severity += severityAdjustment;
		}
	}
}