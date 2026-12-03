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
	/// The scan looks for an adjacent hostile pawn and for fire. The adjacent cells are a subset of
	/// the region scan behind <c>Pawn_MindState.anyCloseHostilesRecently</c>, so an up-to-date false
	/// value proves the pawn branch cannot fire. The fire branch only exists for player-faction
	/// tool users, so every other pawn only needs the hostile check. When either can fire this
	/// returns false and vanilla runs unchanged.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptWaitAutoAttackShortCircuit"/>
	/// <seealso cref="HostileTargetPresence"/>
	internal static class WaitAutoAttackShortCircuit
	{
		internal static bool ShouldSkip(JobDriver_Wait driver)
		{
			var pawn = driver?.pawn;
			if (pawn == null)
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
			var firefighting = pawn.RaceProps.ToolUser && pawn.Faction == Faction.OfPlayer &&
				!pawn.WorkTagIsDisabled(WorkTags.Firefighting);
			if (!(violent | firefighting))
				return false;

			// anyCloseHostilesRecently is a 45-50 cell check refreshed every 100 ticks. When it is
			// false there is no hostile in the adjacent 9 cells. NotifyDamaged forces the flag on a
			// hostile melee hit, so the stale window cannot delay a counterattack.
			if (pawn.mindState != null && pawn.mindState.anyCloseHostilesRecently)
				return false;
			// The fire branch only runs for player-faction tool users; for animals and enemies the
			// fire check is dead weight.
			if (firefighting && !HostileTargetPresence.NoFire(pawn.Map))
				return false;

			// Vanilla clears this right after the guards; keep the driver state identical while the
			// rest of the method is skipped.
			driver.collideWithPawns = false;
			return true;
		}

		/// <summary>
		/// Marks the pawn as having a close hostile when it takes a non-ranged hit from a hostile.
		/// </summary>
		/// <remarks>
		/// The refresh in <c>Pawn_MindState.MindStateTickInterval</c> only runs every 100 ticks. Without
		/// this hook an idle non-drafted pawn could skip the 9-cell scan for up to that long after a
		/// new melee attacker lands its first hit. Writing the flag makes the next wait tick run the
		/// vanilla scan, so retaliation returns to the normal driver cadence. Ranged hits are ignored
		/// because the 9-cell scan only melee-attacks.
		/// </remarks>
		internal static void NotifyDamaged(Pawn_MindState mindState, DamageInfo dinfo)
		{
			if (mindState == null)
				return;

			var pawn = mindState.pawn;
			if (pawn == null || mindState.anyCloseHostilesRecently || dinfo.Def == null || dinfo.Def.isRanged)
				return;

			var instigator = dinfo.Instigator;
			if (instigator == null || !pawn.HostileTo(instigator))
				return;

			mindState.anyCloseHostilesRecently = true;
		}
	}
}
