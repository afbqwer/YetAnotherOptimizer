using RimWorld;
using Verse;
using Verse.AI;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Decides whether <see cref="Pawn_PathFollower.PatherTick"/> can be skipped for a spawned pawn
	/// that is standing still, holds no path, and owes no pawn-collision sweep.
	/// </summary>
	/// <remarks>
	/// <para>
	/// With <c>Moving</c> false and <c>curPath</c> null the body has exactly one reachable effect:
	/// the own-cell collision sweep that relocates a stacked pawn. The <c>FullBodyBusy</c> return
	/// and the two <c>moving &amp;&amp; …</c> branches are all behind it, and the cost-progress block
	/// needs a live path. That sweep begins with <see cref="PawnUtility.ShouldCollideWithPawns"/>,
	/// so a false gate makes the whole tick a no-op apart from <c>lastBlocker = null</c>, which this
	/// helper performs itself instead of leaving the skip to be argued as harmless.
	/// </para>
	/// <para>
	/// The remaining write in that path is <c>cachedWillCollideNextCell</c>. It is read only behind
	/// a <c>Moving</c> test — <c>MovingNow</c>, the two branch conditions in <c>PatherTick</c> and
	/// <c>DrawDebugGUI</c> — and every transition to <c>Moving</c> runs through <c>StartPath</c>,
	/// which writes <c>false</c> before it returns, so a stale value cannot reach a moving tick.
	/// <c>TryEnterNextPathCell</c> reads it without that test, but it is only reached with a live
	/// path, which this guard excludes. The field is not scribed, so a freshly loaded pather starts
	/// at <c>false</c> exactly as vanilla does.
	/// </para>
	/// <para>
	/// Keeping the gate keeps the timing: an enemy walking into range flips
	/// <c>anyCloseHostilesRecently</c>, the gate turns true on the same tick, and the unstuck sweep
	/// runs as it always did. The gate is the same call the body would make, not a re-derivation of
	/// its conditions, so the skip stays correct if vanilla changes that predicate.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptIdlePatherSkip"/>
	/// <seealso cref="Patches.Verse_AI_Pawn_PathFollower_PatherTick_Idle"/>
	internal static class IdlePatherSkip
	{
		internal static bool ShouldSkip(Pawn_PathFollower pather)
		{
			if (pather == null || pather.Moving)
				return false;

			// A live path still needs its per-tick cost decrement and cell entry.
			if (pather.curPath != null)
				return false;

			var pawn = pather.pawn;
			if (pawn == null || !pawn.Spawned)
				return false;

			// The body's own first statement. False means the sweep cannot report a hit, so every
			// branch behind it is dead for this tick.
			if (PawnUtility.ShouldCollideWithPawns(pawn))
				return false;

			// Vanilla clears this on every tick that does not find a blocker. Doing it here keeps
			// the skip equivalent instead of leaving a stale blocker for the next moving tick.
			pather.lastBlocker = null;
			return true;
		}
	}
}
