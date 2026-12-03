using RimWorld;
using Verse;
using Verse.AI;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Decides whether the one-tick <c>Wait_MaintainPosture</c> job vanilla inserts after a successful
	/// job can be skipped.
	/// </summary>
	/// <remarks>
	/// Vanilla creates the job only when the pawn finished a job without moving. The job keeps the
	/// posture and defers the next think; when the pawn is an idle player pawn with no close hostile
	/// and no fire, its reservation, stop and auto-attack check are no-ops, so the normal job search
	/// can run instead of building the job.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptSkipMaintainPosture"/>
	internal static class MaintainPostureSkip
	{
		/// <summary>
		/// Replacement for <c>pather.Moving</c> in
		/// <c>pather != null &amp;&amp; !pather.Moving</c>. Returning true keeps the vanilla branch
		/// skipped, so the caller falls through to the normal job search.
		/// </summary>
		internal static bool SkipBranch(Pawn_PathFollower pather)
		{
			if (pather == null)
				return true;
			if (pather.Moving)
				return true;
			return ShouldSkip(pather.pawn);
		}

		internal static bool ShouldSkip(Pawn pawn)
		{
			if (pawn == null || pawn.Faction != Faction.OfPlayer)
				return false;
			if (pawn.Drafted || pawn.InMentalState)
				return false;
			if (pawn.mindState != null && pawn.mindState.anyCloseHostilesRecently)
				return false;
			return HostileTargetPresence.NoFire(pawn.Map);
		}
	}
}
