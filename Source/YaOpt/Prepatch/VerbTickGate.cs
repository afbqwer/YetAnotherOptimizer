namespace YaOpt.Prepatch
{
	/// <summary>
	/// One-time gate for the verb tick shortcut.
	/// </summary>
	/// <remarks>
	/// <c>OptVerbTickSkip</c> requires a restart, so its answer cannot change while the game runs.
	/// A <c>static readonly</c> field lets CoreCLR fold the read in the patched body and drop the
	/// branch, the same way <see cref="SpawnedGate"/> does for <c>Thing.Spawned</c>. A conflict
	/// discovered after startup therefore takes effect on the next restart, which is the same rule
	/// the setting already follows.
	/// </remarks>
	public static class VerbTickGate
	{
		// Public because the patched Assembly-CSharp reads the field directly; see GeneTickGate.
		public static readonly bool Active =
			PrepatcherState.ComputeVerbTickSkipActive(YaOptMod.Instance?.Settings);

		/// <summary>Forces the one-time initialization once every gate has settled.</summary>
		internal static void Lock()
		{
			_ = Active;
		}
	}
}
