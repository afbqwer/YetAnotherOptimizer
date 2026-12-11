using YaOpt.Defines;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Owns the ban on the empty world-object comp tick option.
	/// </summary>
	/// <remarks>
	/// The two replaced bodies are installed at load time and cannot be removed, and skipping a
	/// <c>CompTick</c> or <c>CompTickInterval</c> call also skips every foreign patch on it, so a
	/// detected conflict hard-bans the option instead of only lowering its default. A ban closes the
	/// gate, which makes the replacements fall back to the vanilla walk.
	/// </remarks>
	/// <seealso cref="WorldObjectCompTickCache"/>
	internal static class WorldObjectTickCompatibility
	{
		private const string SettingId = nameof(YaOptSettings.OptSkipEmptyWorldObjectTick);

		private static string _appliedReason;

		private static bool _bannedByThis;

		internal static bool Refresh()
		{
			return ApplyBan(WorldObjectCompTickCache.FindConflict());
		}

		private static bool ApplyBan(string conflict)
		{
			if (conflict != null)
			{
				if (_bannedByThis && _appliedReason == conflict)
					return false;

				CompatibilityDefines.Ban(SettingId, conflict, "world-object-tick");
				_bannedByThis = true;
				_appliedReason = conflict;
				return true;
			}

			if (!_bannedByThis)
				return false;

			_bannedByThis = false;
			_appliedReason = null;
			return CompatibilityDefines.Unban(SettingId, "world-object-tick");
		}
	}
}
