namespace YaOpt.Prepatch
{
	/// <summary>
	/// One-shot latch for the load-time <c>GenTicks.IsTickInterval</c> body replacement.
	/// </summary>
	/// <remarks>
	/// CoreCLR folds a <c>static readonly</c> primitive into a constant once its type initializer has run,
	/// so every reader jitted after <see cref="Lock"/> carries no flag load and no branch. Until the gate
	/// is set the replacement body is the vanilla expression itself, which is also what a declined option
	/// leaves behind: off costs the same as no replacement at all.
	/// </remarks>
	internal static class TickIntervalGate
	{
		internal static readonly bool Active = Compute();

		private static bool Compute()
		{
			var settings = YaOptMod.Instance?.Settings;
			return PrepatcherState.TickIntervalPatched &&
				   (settings == null || settings.OptFastTickInterval.Enabled);
		}

		/// <summary>
		/// Forces the one-time initialization at the point where every gate is settled.
		/// </summary>
		internal static void Lock()
		{
			_ = Active;
		}
	}
}
