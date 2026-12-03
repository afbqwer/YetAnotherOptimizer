using System.Collections.Generic;
using RimWorld;
using Verse;
using Verse.AI;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Builds the minimal toil for the one-tick <c>Wait_MaintainPosture</c> job.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla's wait toil contributes three things to this job: the start action (reserve the cell,
	/// stop the pather, run one auto-attack check), a repeated auto-attack poll every interval, and
	/// the facing rotation. The job has <c>expiryInterval == 1</c>, so it ends through
	/// <c>Pawn_JobTracker.JobTrackerTickInterval</c>'s expiry path regardless of the toil; the
	/// repeated poll and the facing decoration are the parts that cost construction time without
	/// changing the outcome for a one-tick posture hold.
	/// </para>
	/// <para>
	/// The start action is kept verbatim so the cell reservation and the initial auto-attack check
	/// behave exactly like vanilla. The toil still completes through the vanilla expiry path.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMaintainPostureToil"/>
	internal static class MaintainPostureToil
	{
		internal static IEnumerable<Toil> Build(JobDriver_Wait driver)
		{
			var pawn = driver.pawn;
			var job = driver.job;

			var toil = ToilMaker.MakeToil("YaOpt_MaintainPosture");
			toil.initAction = () =>
			{
				pawn.Map.pawnDestinationReservationManager.Reserve(pawn, job, pawn.Position);
				pawn.pather?.StopDead();
				driver.CheckForAutoAttack();
			};
			toil.defaultCompleteMode = ToilCompleteMode.Never;

			return new List<Toil>(1) { toil };
		}
	}
}
