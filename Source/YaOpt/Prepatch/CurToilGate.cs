namespace YaOpt.Prepatch
{
	/// <summary>
	/// One-shot latch for the load-time <c>JobDriver.CurToil</c> and <c>HaveCurToil</c> replacements.
	/// </summary>
	/// <remarks>
	/// CoreCLR folds a <c>static readonly</c> primitive into a constant once its type initializer
	/// has run, so the replacement getters have no per-read flag load and no branch to mispredict.
	/// <see cref="Lock"/> runs after conflict detection has settled the option; a read forced
	/// earlier still sees the loaded settings, and the null-settings case keeps the default (on)
	/// because the replacement bodies are already installed by then.
	/// </remarks>
	internal static class CurToilGate
	{
		internal static readonly bool Active = Compute();

		private static bool Compute()
		{
			var settings = YaOptMod.Instance?.Settings;
			return PrepatcherState.JobDriverCurToilPatched &&
				   (settings == null || settings.OptFastCurToil.Enabled);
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