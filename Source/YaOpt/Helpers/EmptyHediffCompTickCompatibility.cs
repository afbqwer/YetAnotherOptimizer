using YaOpt;
using YaOpt.Defines;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Owns the ban on the empty hediff comp tick option.
	/// </summary>
	/// <remarks>
	/// Several detectors can justify disabling this option, and <see cref="CompatibilityDefines"/> keeps
	/// one ban per setting id, so this helper tracks the reason it applied and never lifts a ban it did not
	/// set. The free patch is installed at load time and cannot be removed; a ban only closes the gate, so
	/// the replacement body falls back to the vanilla loop.
	/// </remarks>
	/// <seealso cref="HediffCompTickCache"/>
	internal static class EmptyHediffCompTickCompatibility
	{
		private const string SettingId = nameof(YaOptSettings.OptSkipEmptyHediffCompTick);

		private static string _appliedReason;

		private static bool _bannedByThis;

		internal static bool Refresh()
		{
			return ApplyBan(HediffCompTickCache.FindConflict());
		}

		private static bool ApplyBan(string conflict)
		{
			var option = YaOptMod.Instance?.Settings?.OptSkipEmptyHediffCompTick;
			if (conflict != null)
			{
				if (_bannedByThis && _appliedReason == conflict)
					return false;

				CompatibilityDefines.Ban(SettingId, conflict, "empty-hediff-comp");
				_bannedByThis = true;
				_appliedReason = conflict;

				// The row has to show the conflict even though the gate also closes: a log-only failure
				// would leave an enabled-looking option with no explanation.
				if (option != null)
				{
					option.RuntimeSkipReason = conflict;
					YaOptGlobal.InvalidateMarkers();
				}
				return true;
			}

			if (!_bannedByThis)
				return false;

			_bannedByThis = false;
			_appliedReason = null;
			var removed = CompatibilityDefines.Unban(SettingId, "empty-hediff-comp");

			// Recovery clears the marker; the state refresh re-evaluates any remaining gate failure on
			// its next pass and repopulates its own reason if the fast path still cannot run.
			if (removed && option != null)
			{
				option.RuntimeSkipReason = string.Empty;
				YaOptGlobal.InvalidateMarkers();
			}
			return removed;
		}
	}
}
