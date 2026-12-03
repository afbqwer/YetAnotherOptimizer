using RimWorld;
using Verse;
using Verse.AI;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Decides whether <see cref="Pawn_PathFollower.PatherTick"/> can be skipped entirely for a
	/// pawn that is lying down and not moving.
	/// </summary>
	/// <remarks>
	/// <para>
	/// While <c>Moving</c> is false, only three things in <c>PatherTick</c> do any work: the
	/// own-cell collision sweep that relocates a stacked pawn, the
	/// <c>cachedWillCollideNextCell</c> refresh, and clearing <c>lastBlocker</c>. Nothing advances
	/// a path or completes an arrival, because both of those branches require <c>Moving</c> or a
	/// live <c>curPath</c>, and a pawn that stopped moving never keeps one.
	/// </para>
	/// <para>
	/// The collision sweep is what keeps a lying pawn out of a standing pawn's cell. It only
	/// reports a hit for a hostile pawn or for a pawn whose job asks for space, which is why the
	/// probe measures a 0.0% hit rate over four million calls, almost all of them sleepers. The
	/// mover is the side that asks for the cell, so overlap prevention does not depend on this
	/// sweep: <c>PawnUtility.PawnBlockedBy</c> runs from the mover's own check.
	/// </para>
	/// <para>
	/// <c>cachedWillCollideNextCell</c> is only read behind a <c>Moving</c> test (<c>MovingNow</c>,
	/// the two branch conditions in <c>PatherTick</c>, and <c>TryEnterNextPathCell</c>, which is
	/// only reached with a live path). Leaving it untouched for a pawn that is not moving cannot
	/// be observed.
	/// </para>
	/// <para>
	/// <c>lastBlocker</c> stays stale instead of being cleared. Vanilla already leaves it set
	/// across <c>StopDead</c>; the only reader uses it to decide whether to re-check the blocking
	/// pawn on the next moving tick, so a stale value makes that check happen earlier, not later.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptLyingPatherSkip"/>
	/// <seealso cref="Patches.Verse_AI_Pawn_PathFollower_PatherTick"/>
	internal static class LyingPatherSkip
	{
		internal static bool ShouldSkip(Pawn_PathFollower pather)
		{
			if (pather == null || pather.Moving)
				return false;

			var pawn = pather.pawn;
			if (pawn == null)
				return false;

			var jobs = pawn.jobs;
			if (jobs == null)
				return false;

			// Standing covers every pawn that is walking, being carried, or charging; only the
			// laying states have no movement of their own to maintain.
			if (((byte)jobs.posture & (byte)PawnPosture.LayingMask) == 0)
				return false;

			// Defensive only. Moving is cleared solely by StopDead, which also drops the path, so a
			// live path here would mean a mod wrote the fields apart and the path still needs its
			// per-tick progress.
			return pather.curPath == null;
		}
	}
}
