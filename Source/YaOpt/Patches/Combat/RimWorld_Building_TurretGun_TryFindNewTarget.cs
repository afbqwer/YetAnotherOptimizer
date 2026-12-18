using HarmonyLib;
using System.Collections.Generic;
using RimWorld;
using Verse;
using Verse.AI;

namespace YaOpt.Patches
{
	/// <summary>
	/// Skips turret target searches when no candidate lies inside the turret's firing range.
	/// </summary>
	/// <remarks>
	/// Player turrets rebuild the whole attack-target candidate list on every scan and run
	/// HostileTo on every entry before distance is checked. When every candidate is outside
	/// the firing range, that work cannot produce a target. Checking the three cache sets
	/// here with the same InHorDistOf vanilla uses downstream avoids the full search.
	/// <para>
	/// Manned turrets search from the operator's faction and position and are left to
	/// vanilla. Other factions are also left alone because their overhead-fire branch can
	/// target buildings that are not registered in the attack target cache.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptTurretTargetPrune"/>
	[HarmonyPatch(typeof(Building_TurretGun), nameof(Building_TurretGun.TryFindNewTarget))]
	internal static class RimWorld_Building_TurretGun_TryFindNewTarget
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptTurretTargetPrune.Enabled;
		}

		static bool Prefix(Building_TurretGun __instance, ref LocalTargetInfo __result)
		{
			if (__instance == null || !__instance.Spawned)
				return true;

			var map = __instance.Map;
			if (map == null || map.attackTargetsCache == null)
				return true;

			// Manned turrets search from the operator's faction, not the turret's.
			if (__instance.mannableComp != null && __instance.mannableComp.MannedNow)
				return true;

			var faction = __instance.Faction;
			if (faction != Faction.OfPlayer)
				return true;

			// Building_Turret.CurrentEffectiveVerb is AttackVerb, so this is the same range
			// BestShootTargetFromCurrentPosition passes to BestAttackTarget as maxDist.
			// A non-positive range makes InHorDistOf single-cell only, where PositionHeld can
			// differ from Position; leave that edge case to vanilla.
			var range = __instance.AttackVerb?.EffectiveRange ?? 0f;
			if (range <= 0f)
				return true;

			var cache = map.attackTargetsCache;
			var center = __instance.Position;
			if (!AnyInRange(cache.TargetsHostileToFaction(faction), center, range) &&
				!AnyInRange(cache.pawnsInAggroMentalState, center, range) &&
				!AnyInRange(cache.factionlessHumanlikes, center, range))
			{
				__result = LocalTargetInfo.Invalid;
				return false;
			}

			return true;
		}

		private static bool AnyInRange(IEnumerable<IAttackTarget> candidates, IntVec3 center, float range)
		{
			foreach (var candidate in candidates)
			{
				if (candidate?.Thing != null && candidate.Thing.Position.InHorDistOf(center, range))
					return true;
			}
			return false;
		}
	}
}
