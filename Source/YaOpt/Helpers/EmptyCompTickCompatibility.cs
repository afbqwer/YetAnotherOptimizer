using YaOpt.Defines;
using YaOpt.Patches;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Owns the ban on the empty comp tick option.
	/// </summary>
	/// <remarks>
	/// Several detectors can justify disabling this option, and <see cref="CompatibilityDefines"/> keeps
	/// one ban per setting id, so this helper tracks the reason it applied and never lifts a ban it did not
	/// set. A conflict found while ticking is a separate latch: the walk already stopped itself, and only
	/// this helper decides when the reason disappeared and the patches have to go back on.
	/// </remarks>
	/// <seealso cref="ThingCompTickCache"/>
	internal static class EmptyCompTickCompatibility
	{
		private const string SettingId = nameof(YaOptSettings.OptSkipEmptyCompTick);

		private static string _appliedReason;

		private static bool _bannedByThis;

		private static int _lastUiRefreshFrame = -1;

		internal static bool Refresh()
		{
			var conflict = ThingCompTickCache.FindConflict();
			var changed = ApplyBan(conflict);
			changed |= ReleaseRuntimeBlock(conflict);
			return changed;
		}

		/// <summary>
		/// Lets a player turn the conflicting mod off without restarting: while the option window is open,
		/// an attached or detached patch re-applies the patches when the answer flips.
		/// </summary>
		internal static void RefreshFromSettingsWindow()
		{
			var frame = UnityEngine.Time.frameCount;
			if (frame == _lastUiRefreshFrame)
				return;
			_lastUiRefreshFrame = frame;

			if (Refresh())
				Patcher.TryPatch(true, false);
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

		/// <summary>
		/// The walk stops itself as soon as a conflict appears between installs, because a prefix that is
		/// already attached cannot be withdrawn from inside a tick. Once the reason is gone the latch has to
		/// be cleared and the patches reinstalled, or the option would stay dead for the rest of the session.
		/// </summary>
		private static bool ReleaseRuntimeBlock(string conflict)
		{
			if (!ThingCompTickCache.Blocked || conflict != null)
				return false;

			ThingCompTickCache.Reset();
			return true;
		}
	}
}
