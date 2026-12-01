namespace YaOpt.Helpers
{
	/// <summary>
	/// Runtime gate for the world-pawn shortcuts prepended to <c>WorldPawnsUtility.IsWorldPawn</c> and
	/// <c>Pawn.Suspended</c>.
	/// </summary>
	/// <remarks>
	/// The rewritten bodies live in Assembly-CSharp, so the flag has to stay public and must not be
	/// renamed without updating the free patch in <c>PrepatcherFreePatches</c>. A pawn that is on a map
	/// is removed from <c>WorldPawns</c> during <c>Pawn.SpawnSetup</c>, so both checks can answer "not a
	/// world pawn" from the map association alone; every other pawn falls through to the vanilla body.
	/// </remarks>
	/// <seealso cref="Prepatch.PrepatcherFreePatches"/>
	public static class WorldPawnFast
	{
		/// <summary>
		/// True when the prepended fast paths are active. Read directly by the rewritten
		/// Assembly-CSharp bodies, so it must remain public.
		/// </summary>
		public static bool Active;
	}
}
