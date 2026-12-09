namespace YaOpt.Prepatch
{
	/// <summary>
	/// One-shot latch for the load-time thing-phase replacements.
	/// </summary>
	/// <remarks>
	/// CoreCLR folds a <c>static readonly</c> primitive into a constant once its type initializer has run,
	/// so every reader jitted after <see cref="Lock"/> carries no flag load and no branch. Until the gate is
	/// set the replacement bodies are the vanilla expressions themselves, which is also what a declined
	/// option leaves behind: off costs the same as no replacement at all.
	/// </remarks>
	internal static class ThingPhaseGate
	{
		internal static readonly bool Active = Compute();

		private static bool Compute()
		{
			var settings = YaOptMod.Instance?.Settings;
			return PrepatcherState.ThingPhasePatched &&
				   (settings == null || settings.OptFastThingPhase.Enabled);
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
