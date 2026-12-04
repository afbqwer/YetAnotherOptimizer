using YaOpt.Defines;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Owns the patch-conflict detection for the precept tick skip.
	/// </summary>
	/// <remarks>
	/// The skip shares <c>OptIdeoCheck</c> with the <c>MemberWillingToDo</c> cache, so a conflict lowers the
	/// option default instead of hard-banning it; the player may still enable it and keep the restriction
	/// cache. The runtime gate additionally reads <see cref="PreceptTickCache.FindConflict"/> through
	/// <c>PrepatcherState</c>, so re-enabling the option cannot resurrect a skipping path that would lose a
	/// foreign patch.
	/// </remarks>
	/// <seealso cref="PreceptTickCache"/>
	internal static class PreceptTickCompatibility
	{
		private const string SettingId = nameof(YaOptSettings.OptIdeoCheck);

		internal static bool Refresh()
		{
			var reasons = PreceptTickCache.FindConflict();
			if (reasons == null || reasons.Count == 0)
				return false;

			return CompatibilityDefines.PatchConflict(SettingId, reasons);
		}
	}
}
