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
	/// The attack-target cache is event-driven: <c>Notify_ThingSpawned</c>/<c>Notify_ThingDespawned</c>
	/// and the faction hostility notifications keep it current, and every thing in
	/// <c>ThingRequestGroup.AttackTarget</c> implements <see cref="IAttackTarget"/>.
	/// <c>GetPotentialTargetsFor</c> filters that set through the same
	/// <c>Thing.HostileTo(Thing)</c> predicate the region scan uses, so a radius test over it answers
	/// the region scan's question without walking regions and doors.
	/// </para>
	/// <para>
	/// The returned list is vanilla's shared scratch list. Only the distance is read out of it and
	/// the reference is never retained.
	/// </para>
	/// </remarks>
	internal static class HostileTargetPresence
	{
		/// <summary>
		/// Vanilla-compatible replacement for <see cref="PawnUtility.EnemiesAreNearby"/> that tests
		/// cached hostile targets against a horizontal radius instead of traversing 18-24 regions.
		/// </summary>
		/// <param name="regionsToScan">
		/// Vanilla's hysteresis input: 18 on the first check, 24 once the previous answer was true.
		/// Mapped to 45 or 50 cells respectively so the result keeps the same stickiness.
		/// </param>
		/// <remarks>
		/// Pawns without a faction and maps without an attack-target cache keep the vanilla call,
		/// because mods can create hostility the cache does not track. The <c>invisible</c> flag is
		/// honoured exactly like vanilla.
		/// </remarks>
		internal static bool EnemiesAreNearby(Pawn pawn, int regionsToScan, bool passDoors,
			float maxDistance, int maxCount, bool invisible)
		{
			if (pawn == null)
				return false;

			var map = pawn.Map;
			if (pawn.Faction == null || map == null || map.attackTargetsCache == null)
				return PawnUtility.EnemiesAreNearby(pawn, regionsToScan, passDoors, maxDistance, maxCount, invisible);

			var radius = maxDistance > 0f ? maxDistance : (regionsToScan >= 24 ? 50f : 45f);
			var needed = maxCount > 0 ? maxCount : 1;
			var position = pawn.Position;

			var targets = map.attackTargetsCache.GetPotentialTargetsFor(pawn);
			var count = 0;
			for (var i = 0; i < targets.Count; i++)
			{
				var target = targets[i];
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
