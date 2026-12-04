namespace YaOpt.Prepatch
{
	/// <summary>
	/// One-time gate for the all-melee tracker shortcut.
	/// </summary>
	/// <remarks>
	/// <c>OptSkipAllMeleeVerbTick</c> requires a restart, so its answer cannot change while the game
	/// runs. A <c>static readonly</c> field lets CoreCLR fold the read and drop the branch, which
	/// matters because the value is read inside <see cref="YaOpt.Helpers.VerbTrackSkip.Audit"/>: with
	/// the option off the audit costs exactly what it did before. The gate also requires the parent
	/// <c>OptVerbTickSkip</c>, because without its load-time body replacement there is no walk to skip.
	/// </remarks>
	internal static class AllMeleeVerbGate
	{
		internal static readonly bool Active =
			PrepatcherState.ComputeAllMeleeVerbSkipActive(YaOptMod.Instance?.Settings);

		/// <summary>Forces the one-time initialization once every gate has settled.</summary>
		internal static void Lock()
		{
			_ = Active;
		}
	}
}
