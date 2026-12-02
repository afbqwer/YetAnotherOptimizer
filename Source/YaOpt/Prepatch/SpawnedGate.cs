namespace YaOpt.Prepatch
{
	/// <summary>
	/// One-shot latch for the load-time <c>Thing.Spawned</c> replacement.
	/// </summary>
	/// <remarks>
	/// CoreCLR folds a <c>static readonly</c> primitive into a constant once its type initializer
	/// has run, so the replacement getter has no per-read flag load and no branch to mispredict.
	/// <see cref="Lock"/> runs after conflict detection has settled the option; a read forced
	/// earlier still sees the loaded settings, and the null-settings case keeps the default (on)
	/// because the replacement body is already installed by then.
	/// </remarks>
	internal static class SpawnedGate
	{
		internal static readonly bool Active = Compute();

		private static bool Compute()
		{
			var settings = YaOptMod.Instance?.Settings;
			return PrepatcherState.ThingSpawnedPatched &&
				   (settings == null || settings.OptFastSpawned.Enabled);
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
