namespace YaOpt.Prepatch
{
	/// <summary>
	/// One-time gate for the empty world-object comp tick skip.
	/// </summary>
	/// <remarks>
	/// <c>OptSkipEmptyWorldObjectTick</c> requires a restart, so the answer cannot change while the
	/// game runs. A <c>static readonly</c> field lets CoreCLR fold the read and drop the branch from
	/// the per-object walk, the same pattern as <see cref="ThingCompTickGate"/>.
	/// </remarks>
	internal static class WorldObjectCompTickGate
	{
		internal static readonly bool Active =
			PrepatcherState.ComputeWorldObjectCompTickActive(YaOptMod.Instance?.Settings);

		/// <summary>Forces the one-time initialization once every gate has settled.</summary>
		internal static void Lock()
		{
			_ = Active;
		}
	}
}
