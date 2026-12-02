using YaOpt.Defines;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Owns the patch-conflict detection for the empty gene tick option.
	/// </summary>
	/// <remarks>
	/// The two tracker bodies are installed at load time and cannot be removed. A conflict therefore only
	/// closes the runtime gate, and the vanilla loops run unchanged. Skipping a loop bypasses any patch on
	/// <c>Gene.Tick</c>/<c>Gene.TickInterval</c> and any transpiler on the two tracker methods, which is
	/// why those are reported as conflicts.
	/// </remarks>
	/// <seealso cref="GeneTickSkip"/>
	internal static class GeneTickSkipCompatibility
	{
		private const string SettingId = nameof(YaOptSettings.OptSkipEmptyGeneTick);

		internal static bool Refresh()
		{
			var reasons = GeneTickSkip.FindConflict();
			if (reasons == null || reasons.Count == 0)
				return false;

			return CompatibilityDefines.PatchConflict(SettingId, reasons);
		}
	}
}
