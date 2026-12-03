using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Short-circuits the region breadth-first enemy check for player-faction pawns when the map has
	/// no hostile attack target at all.
	/// </summary>
	/// <remarks>
	/// The check can only return true if some thing in <c>ThingRequestGroup.AttackTarget</c> is
	/// hostile to the pawn, and vanilla's cache holds every such thing. Non-player pawns keep the
	/// vanilla path because mods can create factions the cache does not know about. The probe uses
	/// the default priority, so this prefix runs after it and its timing still sees the skip.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptEnemyPresenceShortCircuit"/>
	/// <seealso cref="HostileTargetPresence"/>
	[HarmonyPatch(typeof(PawnUtility), nameof(PawnUtility.EnemiesAreNearby))]
	internal static class RimWorld_PawnUtility_EnemiesAreNearby
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptEnemyPresenceShortCircuit.Enabled == true;
		}

		[HarmonyPriority(Priority.Low)]
		static bool Prefix(Pawn pawn, ref bool __result)
		{
			if (pawn == null || pawn.Faction != Faction.OfPlayer)
				return true;
			if (!HostileTargetPresence.NoHostileTargets(pawn))
				return true;

			__result = false;
			return false;
		}
	}
}
