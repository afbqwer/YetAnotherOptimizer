using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Mirrors <c>TickManager.ticksGameInt</c> in a plain static field so the hot readers can load it
	/// in one instruction.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>Find.TickManager.TicksGame</c> is three field reads split over two property getters, and
	/// <c>GenTicks.TicksGame</c> pays for it twice because it null-checks the manager and then reads it
	/// again. Neither can be shortened from outside Assembly-CSharp: a replacement body that calls into
	/// this assembly gives up the inlining that makes the original cheap in the first place. So the value
	/// is mirrored here and the hot members are rewritten at load time to read the field directly.
	/// </para>
	/// <para>
	/// The mirror is only trustworthy because the writers are few and all of them are instrumented by the
	/// same free patch that rewrites the readers: <c>DoSingleTick</c> (the increment and the fast-ecology
	/// jump), <c>ExposeData</c>, <c>DebugSetTicksGame</c>, and <c>Current.set_Game</c> for the case where
	/// the whole manager is swapped. That patch validates every anchor before it changes anything, so a
	/// missing anchor leaves both the mirror and the readers untouched.
	/// </para>
	/// <para>
	/// <see cref="Active"/> is the runtime gate, not a build-time one: free patches run before mod
	/// settings exist, so the rewritten bodies always check the flag and fall back to the vanilla
	/// sequence when it is off.
	/// </para>
	/// </remarks>
	/// <seealso cref="Prepatch.PrepatcherFreePatches.PatchTickReads"/>
	public static class TickCache
	{
		/// <summary>
		/// The current <c>TickManager.TicksGame</c>, or 0 when no game is loaded.
		/// </summary>
		/// <remarks>
		/// Zero is also what <c>GenTicks.TicksGame</c> returns outside a game, so the value is already
		/// correct before the first sync.
		/// </remarks>
		public static int Ticks;

		/// <summary>
		/// True when the mirror is being maintained. Read by the rewritten bodies in Assembly-CSharp, so
		/// it has to stay public and must not be renamed without updating the free patch.
		/// </summary>
		/// <remarks>
		/// A plain bool is enough: every access happens on the main thread, and a stale read is impossible
		/// because a tick never runs concurrently with itself.
		/// </remarks>
		public static bool Active;

		/// <summary>
		/// Replacement body for <c>Current.set_Game</c>: stores the game and republishes its counter.
		/// </summary>
		/// <remarks>
		/// Public because Assembly-CSharp calls it directly: an internal member would fail the runtime
		/// access check. The setter is also called with <c>null</c> when returning to the menu, so the
		/// manager lookup is null-guarded and a null game resets the mirror to zero.
		/// </remarks>
		public static void SetGame(Game game)
		{
			Current.gameInt = game;

			var manager = game?.tickManager;
			Ticks = manager != null ? manager.TicksGame : 0;
		}
	}
}
