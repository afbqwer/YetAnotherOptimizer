using RimWorld;
using Verse;
using Verse.AI;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Decides whether the 9-cell auto-attack scan in <see cref="JobDriver_Wait"/> can be skipped
	/// for this tick.
	/// </summary>
	/// <remarks>
	/// The scan looks for an adjacent hostile pawn and for fire. Every hostile pawn that could be
	/// adjacent is present in vanilla's attack-target cache, and fire is on the map's thing lister,
	/// so an empty result for both proves the scan cannot change anything. When either is non-empty
	/// this returns false and vanilla runs unchanged.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptWaitAutoAttackShortCircuit"/>
	/// <seealso cref="HostileTargetPresence"/>
	internal static class WaitAutoAttackShortCircuit
	{
		internal static bool ShouldSkip(JobDriver_Wait driver)
		{
			var pawn = driver?.pawn;
			if (pawn == null || pawn.Faction != Faction.OfPlayer)
				return false;

			// Drafted pawns use the ranged branch; mental states can force hostility. Both keep the
			// vanilla scan.
			if (pawn.Drafted || pawn.InMentalState)
				return false;

			var job = driver.job;
			if (job == null || job.def == JobDefOf.Wait_Combat)
				return false;

			// Mirror the vanilla early return. When one of these holds, vanilla leaves the method
			// without touching any field, so handing control back is the exact behaviour.
			if (!pawn.kindDef.canMeleeAttack || pawn.Downed || pawn.stances.FullBodyBusy ||
				pawn.IsCarryingPawn() || (!pawn.IsPlayerControlled && pawn.IsPsychologicallyInvisible()) ||
				pawn.IsShambler)
				return false;

			var violent = !pawn.WorkTagIsDisabled(WorkTags.Violent);
			var firefighting = pawn.RaceProps.ToolUser && !pawn.WorkTagIsDisabled(WorkTags.Firefighting);
			if (!(violent | firefighting))
				return false;

			if (!HostileTargetPresence.NoHostileTargets(pawn))
				return false;
			if (!HostileTargetPresence.NoFire(pawn.Map))
				return false;

			// Vanilla clears this right after the guards; keep the driver state identical while the
			// rest of the method is skipped.
			driver.collideWithPawns = false;
			return true;
		}
	}
}
