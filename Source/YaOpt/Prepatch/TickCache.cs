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
	/// <c>Current.Game</c>; <see cref="Publish"/> covers the load path, where <c>Game.LoadGame</c> deep-loads
	/// the components through <c>ExposeSmallComponents</c>, whose <c>Scribe_Deep.Look(ref tickManager, ...)</c>
	/// constructs a fresh instance and assigns it to <c>Game.tickManager</c>. Missing the second one is silent
	/// and total: the cache would keep the manager that load threw away - the one the <c>Game</c> constructor
	/// created, whose counter stays at zero - and every <c>% period</c> test on it would answer the same way on
	/// every tick, which turns all the rare-tick gates into per-tick work.
	/// </para>
	/// <para>
	/// <see cref="Revalidate"/> is the backstop for both writers: it runs once per tick against the manager the
	/// game is actually advancing, so a writer that was missed or dropped costs one tick of a stale phase
	/// instead of the rest of the session.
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
		/// Set by the load-time replacements of <c>Current.set_Game</c> and <c>TickManager.ExposeData</c>, and
		/// refreshed once per tick by <see cref="Revalidate"/>; null while no game is loaded.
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
		/// Appended to every return of <c>TickManager.ExposeData</c>. The load path is <c>Game.LoadGame</c> into
		/// <c>Game.ExposeSmallComponents</c>, which scribes <c>tickManager</c> with <c>Scribe_Deep.Look</c>: that
		/// constructs a fresh instance, calls its <c>ExposeData</c>, and only then assigns the field. The
		/// instance published here is therefore the one that becomes <c>Game.tickManager</c>, and publishing
		/// from the last statement of the body means the counter was read back already. The window that stays
		/// open between this call and the field assignment holds nothing but the store itself, so no reader
		/// reaches the cache from inside it - the reason this is enough to be immediately correct rather than
		/// only eventually correct.
		/// </remarks>
		public static void Publish(TickManager manager)
		{
			_manager = manager;
		}

		/// <summary>
		/// Points the cache at the manager the game is ticking, if it is not already there.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Called once per tick from the <c>TickManager.DoSingleTick</c> prefix. This is the backstop, not a
		/// second publisher: <see cref="SetGame"/> and <see cref="Publish"/> are what make the cache correct at
		/// the moment the instance changes, and this only bounds how long a writer that was missed or dropped by
		/// the patch stage can answer from the wrong instance.
		/// </para>
		/// <para>
		/// Vanilla advances only the current game's manager, so the argument is the one <see cref="TicksGame"/>
		/// should hold. The cost is one call and one reference test per game tick, against two property hops the
		/// caller has already paid by the time it gets here.
		/// </para>
		/// </remarks>
		internal static void Revalidate(TickManager manager)
		{
			if (!ReferenceEquals(_manager, manager))
				_manager = manager;
		}
	}
}
