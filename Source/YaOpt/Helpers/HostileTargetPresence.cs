using System.Collections.Generic;
using RimWorld;
using Verse;
using Verse.AI;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Cheap answers to the two questions the waiting and enemy-presence paths ask: "is there fire
	/// on this map" and "is a hostile target near this pawn".
	/// </summary>
	/// <remarks>
	/// <para>
	/// The attack-target cache is event-driven: <c>Notify_ThingSpawned</c>/<c>Notify_ThingDespawned</c>,
	/// the faction hostility notifications and the mental-state handlers keep it current, and every
	/// thing in <c>ThingRequestGroup.AttackTarget</c> implements <see cref="IAttackTarget"/>.
	/// <c>TargetsHostileToFaction</c> is already filtered by the same
	/// <c>Thing.HostileTo(Faction)</c> predicate the cache is built from, so a radius test over that
	/// set answers the region scan's question without walking regions, doors or a per-target
	/// <c>HostileTo</c> call. The set is empty when no faction is hostile, so the common peacetime
	/// call costs a dictionary lookup and nothing else.
	/// </para>
	/// <para>
	/// Two cases cannot be answered from the per-faction set: a factionless pawn has no set at all,
	/// and an aggro, prison-breaking or rebelling searcher is hostile to pawns its faction set does
	/// not contain. Those use the cache's full target set with the same <c>HostileTo(Pawn)</c>
	/// predicate vanilla uses, still with the distance test first.
	/// </para>
	/// </remarks>
	internal static class HostileTargetPresence
	{
		/// <summary>
		/// Vanilla-compatible replacement for <see cref="PawnUtility.EnemiesAreNearby"/> that tests
		/// cached hostile targets against a horizontal radius instead of traversing up to 25 regions.
		/// </summary>
		/// <param name="regionsToScan">
		/// Vanilla's region budget, mapped to a radius when <paramref name="maxDistance"/> is not
		/// positive. The two values vanilla's own hysteresis uses are 18 and 24; see
		/// <see cref="RadiusForRegions"/>.
		/// </param>
		/// <remarks>
		/// A map without an attack-target cache keeps the vanilla call. The <c>invisible</c> flag is
		/// honoured exactly like vanilla.
		/// </remarks>
		internal static bool EnemiesAreNearby(Pawn pawn, int regionsToScan, bool passDoors,
			float maxDistance, int maxCount, bool invisible)
		{
#if YAOPT_AI_PROBE
			// The call now lands here instead of PawnUtility, so the probe has to see this frame too
			// or the ENEMY PRESENCE table would lose the MindState row whenever the option is on.
			AiTickProbe.BeginEnemyScan();
			var result = EnemiesAreNearbyCore(pawn, regionsToScan, passDoors, maxDistance, maxCount, invisible);
			AiTickProbe.EndEnemyScan(pawn, result);
			return result;
#else
			return EnemiesAreNearbyCore(pawn, regionsToScan, passDoors, maxDistance, maxCount, invisible);
#endif
		}

		private static bool EnemiesAreNearbyCore(Pawn pawn, int regionsToScan, bool passDoors,
			float maxDistance, int maxCount, bool invisible)
		{
			if (pawn == null || !pawn.Spawned)
				return false;

			var map = pawn.Map;
			var cache = map?.attackTargetsCache;
			if (cache == null)
				return PawnUtility.EnemiesAreNearby(pawn, regionsToScan, passDoors, maxDistance, maxCount, invisible);

			var radius = maxDistance > 0f ? maxDistance : RadiusForRegions(regionsToScan);
			var needed = maxCount > 0 ? maxCount : 1;
			var position = pawn.Position;
			var faction = pawn.Faction;

			// The per-faction set is the fast path: it holds only things the cache registered as
			// hostile to this faction, so no per-target HostileTo is needed and a peaceful map
			// returns after an empty-set lookup. It is only complete for an ordinary faction
			// member, though -- an aggro pawn or a prison breaker/rebel is hostile to pawns that
			// are not in its faction's set. The guard is the cheap status test, not GetLord, so an
			// ordinary pawn never pays for the Lord lookup.
			var specialSearcher = pawn.InAggroMentalState ||
				(pawn.IsPrisoner && PrisonBreakUtility.IsPrisonBreaking(pawn)) ||
				(pawn.IsSlave && ModsConfig.IdeologyActive && SlaveRebellionUtility.IsRebelling(pawn));
			if (faction != null && !specialSearcher)
			{
				return AnyInRadius(cache.TargetsHostileToFaction(faction), position, radius, needed,
					invisible);
			}

			// Factionless pawns and the special searchers above: the full target set with vanilla's
			// own pair predicate. The distance test runs first, so HostileTo is paid only for the
			// handful of things close enough to matter.
			return AnyHostileInRadius(cache.allTargets, pawn, position, radius, needed, invisible);
		}

		private static bool AnyInRadius(HashSet<IAttackTarget> targets, IntVec3 position, float radius,
			int needed, bool invisible)
		{
			var count = 0;
			foreach (var target in targets)
			{
				if (target == null)
					continue;
				var thing = target.Thing;
				if (thing == null || !thing.Spawned)
					continue;
				if (!thing.Position.InHorDistOf(position, radius))
					continue;
				if (!invisible && thing is Pawn other && other.IsPsychologicallyInvisible())
					continue;
				if (++count >= needed)
					return true;
			}
			return false;
		}

		private static bool AnyHostileInRadius(HashSet<IAttackTarget> targets, Pawn pawn,
			IntVec3 position, float radius, int needed, bool invisible)
		{
			var count = 0;
			foreach (var target in targets)
			{
				if (target == null)
					continue;
				var thing = target.Thing;
				if (thing == null || !thing.Spawned)
					continue;
				if (!thing.Position.InHorDistOf(position, radius))
					continue;
				if (!thing.HostileTo(pawn))
					continue;
				if (!invisible && thing is Pawn other && other.IsPsychologicallyInvisible())
					continue;
				if (++count >= needed)
					return true;
			}
			return false;
		}

		/// <summary>
		/// Maps a vanilla region budget to a horizontal radius. The linear fit passes through the
		/// pair vanilla's own MindState hysteresis relies on, 18 regions to 45 cells and 24 regions
		/// to 50 cells, so the job-expiry scan (25) lands just above 50 instead of below it.
		/// </summary>
		/// <remarks>
		/// A region graph walk is not radial: the radius is only an approximation of "reachable in
		/// this many regions". It is deliberately generous, because reporting a hostile that is
		/// behind a wall is less harmful than missing one that is twenty cells away.
		/// </remarks>
		private static float RadiusForRegions(int regionsToScan)
		{
			var radius = 45f + (regionsToScan - 18) * (5f / 6f);
			if (radius < 20f)
				return 20f;
			if (radius > 90f)
				return 90f;
			return radius;
		}

		/// <summary>
		/// True when no fire exists on the map. <c>ListerThings</c> returns its internal list, so only
		/// the count is read.
		/// </summary>
		internal static bool NoFire(Map map)
		{
			return map != null && map.listerThings.ThingsOfDef(ThingDefOf.Fire).Count == 0;
		}
	}
}
