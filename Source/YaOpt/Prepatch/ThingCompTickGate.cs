namespace YaOpt.Prepatch
{
	/// <summary>
	/// One-time gate for the empty-comp tick skip.
	/// </summary>
	/// <remarks>
	/// <c>OptSkipEmptyCompTick</c> requires a restart, so the answer cannot change while the game
	/// runs. A <c>static readonly</c> field lets CoreCLR fold the read and drop the branch from the
	/// per-thing walk, the same pattern as <see cref="SpawnedGate"/>.
	/// </remarks>
	internal static class ThingCompTickGate
	{
		internal static readonly bool Active =
			PrepatcherState.ComputeThingCompTickActive(YaOptMod.Instance?.Settings);

		/// <summary>Forces the one-time initialization once every gate has settled.</summary>
		internal static void Lock()
		{
			_ = Active;
		}
	}
}
