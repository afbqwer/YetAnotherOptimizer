using YaOpt.Helpers;

namespace YaOpt.Prepatch
{
	/// <summary>
	/// One-shot latch for the load-time thing-phase replacements.
	/// </summary>
	/// <remarks>
	/// CoreCLR folds a <c>static readonly</c> primitive into a constant once its type initializer has run,
	/// so every reader jitted after <see cref="Lock"/> carries no flag load and no branch. Until the gate is
	/// set the three replacement bodies answer the vanilla expression, which is also what a declined option
	/// leaves behind: off costs the same as no replacement at all. For the two <c>Gen</c> bodies that is
	/// because <see cref="PrepatcherMethods.ThingHashOffset"/> and
	/// <see cref="PrepatcherMethods.ThingHashOffsetTicks"/> combine the very constant the cache stores; for
	/// <c>Thing.DoTick</c> it is because <see cref="PrepatcherMethods.ThingTickDueVanilla"/> inlines back into
	/// the call site once the folded gate removes the other branch. The cache also has to be reachable: a
	/// field that cannot be written leaves the gate closed instead of letting a replacement read a field that
	/// is not there.
	/// </remarks>
	internal static class ThingPhaseGate
	{
		internal static readonly bool Active = Compute();

		private static bool Compute()
		{
			var settings = YaOptMod.Instance?.Settings;
			return ThingPhaseCache.Available &&
				   PrepatcherState.ThingPhasePatched &&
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
