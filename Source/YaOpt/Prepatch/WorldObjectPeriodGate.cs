namespace YaOpt.Prepatch
{
	/// <summary>
	/// One-time gate for the replaced <c>WorldObject.UpdateRateTicks</c> getter.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The getter body is replaced while mod assemblies load, so the checkbox cannot be followed at runtime; a
	/// <c>static readonly</c> field lets CoreCLR fold the read, and a declined option costs exactly the vanilla
	/// expression with no branch left behind.
	/// </para>
	/// <para>
	/// The number is not latched: <see cref="YaOpt.Helpers.WorldObjectTickScheduler.Interval"/> is what the
	/// replacement reports, and the slider moves it at the next ring rebuild. Only whether the period may be
	/// raised at all is fixed at load.
	/// </para>
	/// </remarks>
	internal static class WorldObjectPeriodGate
	{
		internal static readonly bool Active = Compute();

		private static bool Compute()
		{
			var settings = YaOptMod.Instance?.Settings;
			return PrepatcherState.WorldObjectPeriodPatched &&
				   (settings == null || settings.OptSlowWorldObjectTick.Enabled);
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
