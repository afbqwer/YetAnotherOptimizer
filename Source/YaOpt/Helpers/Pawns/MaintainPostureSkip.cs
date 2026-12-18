using RimWorld;
using Verse;
using Verse.AI;

namespace YaOpt.Helpers
{
	/// <summary>Why the maintain-posture branch was or was not skipped.</summary>
	/// <remarks>
	/// Only counted under <c>YAOPT_AI_PROBE</c>. The exit reason is what turns "the skip is cheap"
	/// into "the skip is cheap <em>and</em> this is how much of it is reachable", which the churn
	/// counters alone cannot answer: they count the jobs that were built, never the branches that
	/// were legitimately kept.
	/// </remarks>
	internal enum MaintainPostureOutcome : byte
	{
		/// <summary>Vanilla would have skipped the branch too; not attributable to this option.</summary>
		Moving = 0,
		/// <summary>Not a player pawn, and the any-faction option is off.</summary>
		NotPlayer = 1,
		Drafted = 2,
		Mental = 3,
		/// <summary>A hostile was seen nearby recently.</summary>
		Hostiles = 4,
		/// <summary>Something on the map is on fire.</summary>
		Fire = 5,
		/// <summary>Skipped: the job is not built and the pawn thinks on this tick instead.</summary>
		Skipped = 6
	}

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
	/// <seealso cref="YaOptSettings.OptMaintainPostureAnyFaction"/>
	internal static class MaintainPostureSkip
	{
		/// <summary>
		/// When true, the faction guard is dropped and the skip applies to every pawn. Set from the
		/// owning patch's <c>Prepare</c>; a patch that is not installed never reads it.
		/// </summary>
		private static bool _anyFaction;

		/// <summary>
		/// Records the faction scope for the hot path.
		/// </summary>
		/// <remarks>
		/// Written unconditionally so a value from an earlier patch pass cannot survive a re-patch.
		/// </remarks>
		internal static void Configure(bool anyFaction)
		{
			_anyFaction = anyFaction;
		}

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
			{
				RecordProbe(MaintainPostureOutcome.Moving);
				return true;
			}

			var outcome = Verify(pather.pawn);
			RecordProbe(outcome);
			return outcome == MaintainPostureOutcome.Skipped;
		}

		internal static bool ShouldSkip(Pawn pawn)
		{
			return Verify(pawn) == MaintainPostureOutcome.Skipped;
		}

		private static MaintainPostureOutcome Verify(Pawn pawn)
		{
			if (pawn == null)
				return MaintainPostureOutcome.NotPlayer;
			if (!_anyFaction && pawn.Faction != Faction.OfPlayer)
				return MaintainPostureOutcome.NotPlayer;
			if (pawn.Drafted)
				return MaintainPostureOutcome.Drafted;
			if (pawn.InMentalState)
				return MaintainPostureOutcome.Mental;
			if (pawn.mindState != null && pawn.mindState.anyCloseHostilesRecently)
				return MaintainPostureOutcome.Hostiles;
			if (!HostileTargetPresence.NoFire(pawn.Map))
				return MaintainPostureOutcome.Fire;
			return MaintainPostureOutcome.Skipped;
		}

		/// <summary>
		/// Counts the decision so the dump can separate "vanilla would have skipped this anyway" from
		/// "this option skipped it". Empty, and inlined away, in shipped builds.
		/// </summary>
		private static void RecordProbe(MaintainPostureOutcome outcome)
		{
#if YAOPT_AI_PROBE
			AiTickProbe.RecordMaintainPosture((byte)outcome);
#endif
		}
	}
}
