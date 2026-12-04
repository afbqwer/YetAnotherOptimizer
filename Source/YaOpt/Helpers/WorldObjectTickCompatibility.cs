using YaOpt.Defines;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Owns the ban on the empty world-object tick option.
	/// </summary>
	/// <remarks>
	/// The replacement body is installed at load time and cannot be removed, and skipping a <c>DoTick</c>
	/// call also skips every foreign patch on it, so a detected conflict hard-bans the option instead of
	/// only lowering its default. A ban closes the gate, which makes the replacement fall back to the
	/// vanilla copy-and-tick.
	/// <para>
	/// GPP's idle world-object skip is reported before the per-method scan: it runs the holder loop from
	/// a boolean prefix and returns false, so the replacement is never entered and its own reason names
	/// the overlap instead of the raw patch owner. GPP's empty comp-tick skip on <c>WorldObject.Tick</c>
	/// is the opposite case and stays allowed; see <see cref="WorldObjectTickCache"/>.
	/// </para>
	/// </remarks>
	/// <seealso cref="WorldObjectTickCache"/>
	internal static class WorldObjectTickCompatibility
	{
		private const string SettingId = nameof(YaOptSettings.OptSkipEmptyWorldObjectTick);

		private static string _appliedReason;

		private static bool _bannedByThis;

		internal static bool Refresh()
		{
			var takeover = GppCompatibility.DescribeIdleWorldObjectTakeover();
			if (takeover != null)
				return ApplyBan(takeover);

			var reasons = WorldObjectTickCache.FindConflict();
			return ApplyBan(reasons == null || reasons.Count == 0 ? null : string.Join("; ", reasons));
		}

		private static bool ApplyBan(string conflict)
		{
			if (conflict != null)
			{
				if (_bannedByThis && _appliedReason == conflict)
					return false;

				CompatibilityDefines.Ban(SettingId, conflict);
				_bannedByThis = true;
				_appliedReason = conflict;
				return true;
			}

			if (!_bannedByThis)
				return false;

			_bannedByThis = false;
			_appliedReason = null;
			return CompatibilityDefines.Unban(SettingId);
		}
	}
}
