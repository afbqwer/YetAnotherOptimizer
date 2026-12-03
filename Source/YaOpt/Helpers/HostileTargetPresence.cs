using RimWorld;
using Verse;
using Verse.AI;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Answers "this pawn has no hostile attack target anywhere on its map" from vanilla's own
	/// attack-target cache.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The cache is event-driven: <c>Notify_ThingSpawned</c>/<c>Notify_ThingDespawned</c> and the
	/// faction hostility notifications keep it current, and every thing in
	/// <c>ThingRequestGroup.AttackTarget</c> implements <see cref="IAttackTarget"/>, so the cache is a
	/// superset of what a region scan can find.
	/// </para>
	/// <para>
	/// The per-faction set alone is not enough: an aggro or factionless pawn is tracked in two
	/// separate vanilla lists. <c>GetPotentialTargetsFor</c> merges those lists with the faction set
	/// and filters every entry through <c>HostileTo</c>, which is exactly the predicate the callers
	/// use. The count read is the only thing needed, so the shared scratch list is not retained.
	/// </para>
	/// </remarks>
	internal static class HostileTargetPresence
	{
		/// <summary>
		/// True only when this pawn provably has no hostile target on its map.
		/// </summary>
		internal static bool NoHostileTargets(Pawn pawn)
		{
			if (pawn == null)
				return false;

			var map = pawn.Map;
			var faction = pawn.Faction;
			if (map == null || faction == null)
				return false;

			var cache = map.attackTargetsCache;
			if (cache == null)
				return false;

			// Fast rejection: a non-empty faction set means combat traffic exists and the vanilla
			// path must decide. This keeps the enumeration below off every combat tick.
			if (cache.TargetsHostileToFaction(faction).Count != 0)
				return false;

			return cache.GetPotentialTargetsFor(pawn).Count == 0;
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
