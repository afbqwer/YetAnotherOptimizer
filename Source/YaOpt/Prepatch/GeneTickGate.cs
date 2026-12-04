using YaOpt.Helpers;

namespace YaOpt.Prepatch
{
	/// <summary>
	/// One-time gates for the empty-gene tick skip.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>OptSkipEmptyGeneTick</c> requires a restart, so the answers cannot change while the game
	/// runs. The fields are read by the IL prepended to <c>Pawn_GeneTracker</c>, so they stay public
	/// and <c>readonly</c>: CoreCLR can then fold each read into a constant and drop the branch.
	/// </para>
	/// <para>
	/// <see cref="GeneTickSkip.Evaluate"/> is called here because the phase availability depends on
	/// the Harmony patches other mods have applied; <see cref="Lock"/> forces this initialization at
	/// the point where the rest of the gates settle.
	/// </para>
	/// </remarks>
	public static class GeneTickGate
	{
		public static readonly bool TickActive;

		public static readonly bool IntervalActive;

		static GeneTickGate()
		{
			var active = PrepatcherState.ComputeGeneTickActive(YaOptMod.Instance?.Settings);
			if (active)
				GeneTickSkip.Evaluate();
			TickActive = active && GeneTickSkip.TickPhaseAvailable;
			IntervalActive = active && GeneTickSkip.IntervalPhaseAvailable;
		}

		/// <summary>Forces the one-time initialization once every gate has settled.</summary>
		internal static void Lock()
		{
			_ = TickActive;
			_ = IntervalActive;
		}
	}
}
