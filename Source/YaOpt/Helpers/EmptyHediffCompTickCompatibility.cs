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
			if (conflict != null)
			{
				if (_bannedByThis && _appliedReason == conflict)
					return false;

				CompatibilityDefines.Ban(SettingId, conflict, "empty-hediff-comp");
				_bannedByThis = true;
				_appliedReason = conflict;
				return true;
			}

			if (!_bannedByThis)
				return false;

			_bannedByThis = false;
			_appliedReason = null;
			return CompatibilityDefines.Unban(SettingId, "empty-hediff-comp");
		}
	}
}
