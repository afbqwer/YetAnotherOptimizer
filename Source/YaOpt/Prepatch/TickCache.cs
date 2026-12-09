using System.Runtime.CompilerServices;
using Verse;

namespace YaOpt.Prepatch
{
	/// <summary>
	/// Holds the <see cref="TickManager"/> of the loaded game so the hot readers can skip the
	/// <c>Current.Game</c> and <c>Find.TickManager</c> hops in front of the counter.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The counter is read live from the manager instead of being mirrored into a field. That is the whole
	/// difference from the retired FastTickReads attempt: a value mirror needs every writer instrumented -
	/// <c>DoSingleTick</c> in both branches, <c>ExposeData</c> and <c>DebugSetTicksGame</c> - and one missed
	/// writer feeds a stale tick into every hash-interval check in the game. A manager reference has a
	/// single writer, <see cref="SetGame"/>, which is installed over <c>Current.set_Game</c>.
	/// </para>
	/// <para>
	/// <see cref="TicksGame"/> falls back to <c>GenTicks.TicksGame</c> whenever the manager is null, so the
	/// answer is already correct before the first game, after returning to the menu, and when the free patch
	/// could not install <see cref="SetGame"/> at all: an uninstalled cache degrades to vanilla instead of
	/// answering zero.
	/// </para>
	/// </remarks>
	/// <seealso cref="PrepatcherFreePatches.PatchTickReads"/>
	public static class TickCache
	{
		/// <summary>
		/// Set by the load-time replacement of <c>Current.set_Game</c>; null while no game is loaded.
		/// </summary>
		private static TickManager _manager;

		/// <summary>
		/// The current <c>TickManager.TicksGame</c>, or the vanilla answer when the cache is cold.
		/// </summary>
		public static int TicksGame
		{
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get
			{
				var manager = _manager;
				if (manager != null)
					return manager.TicksGame;
				return GenTicks.TicksGame;
			}
		}

		/// <summary>
		/// Replacement body for <c>Current.set_Game</c>: stores the game and republishes its manager.
		/// </summary>
		/// <remarks>
		/// Public because Assembly-CSharp calls it directly: an internal member would fail the runtime access
		/// check. The setter is also called with <c>null</c> when returning to the menu, which clears the
		/// cache so <see cref="TicksGame"/> answers zero the way vanilla does.
		/// </remarks>
		public static void SetGame(Game game)
		{
			Current.gameInt = game;
			_manager = game?.tickManager;
		}
	}
}
