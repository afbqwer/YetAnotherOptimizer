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
	/// writer feeds a stale tick into every hash-interval check in the game.
	/// </para>
	/// <para>
	/// The manager has two writers, and both are instrumented. <see cref="SetGame"/> covers a game handed to
	/// <c>Current.Game</c>; <see cref="Publish"/> covers the load path, where <c>Game.ExposeData</c>
	/// deep-loads <c>tickManager</c> and replaces the field with a freshly constructed instance. Missing the
	/// second one is silent and total: the cache would hold the manager the game threw away, its counter would
	/// stay at zero, and every <c>% period</c> test on it would answer the same way on every tick - which
	/// turns all the rare-tick gates into per-tick work.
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
		/// Set by the load-time replacements of <c>Current.set_Game</c> and <c>TickManager.ExposeData</c>;
		/// null while no game is loaded.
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

		/// <summary>
		/// Republishes the manager after the game deep-loaded a new one.
		/// </summary>
		/// <remarks>
		/// Appended to every return of <c>TickManager.ExposeData</c>. <c>Game.ExposeData</c> scribes
		/// <c>tickManager</c> with <c>Scribe_Deep</c>, which constructs a fresh instance and replaces the
		/// field, so the instance <see cref="SetGame"/> saw is gone from the first load on. Publishing here
		/// runs after the counter was read back and before the assignment lands, which is early enough that no
		/// reader can observe a half-loaded manager.
		/// </remarks>
		public static void Publish(TickManager manager)
		{
			_manager = manager;
		}
	}
}
