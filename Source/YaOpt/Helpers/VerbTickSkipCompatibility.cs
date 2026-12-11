using YaOpt.Defines;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Owns the detection that disables verb tick skipping.
	/// </summary>
	/// <remarks>
	/// The <c>VerbsTick</c> body is replaced at load time and cannot be removed, so a conflict can only
	/// close the runtime gate; the thrown-away replacement body then runs the vanilla loop. A foreign
	/// patch on <c>Verb.VerbTick</c> is the dangerous case, because skipping the call skips the patch with
	/// it, which is why it is reported as a patch conflict rather than a hard ban.
	/// </remarks>
	/// <seealso cref="VerbTrackSkip"/>
	internal static class VerbTickSkipCompatibility
	{
		private const string SettingId = nameof(YaOptSettings.OptVerbTickSkip);

		private static string _appliedReason;

		private static bool _bannedByThis;

		internal static bool Refresh()
		{
			return ApplyBan(VerbTrackSkip.FindConflict());
		}

		private static bool ApplyBan(string conflict)
		{
			if (conflict != null)
			{
				if (_bannedByThis && _appliedReason == conflict)
					return false;

				// A patch on Verb.VerbTick cannot be preserved while the call it lives on is skipped, so this
				// is a hard ban rather than an enableable default.
				CompatibilityDefines.Ban(SettingId, conflict, "verb-tick");
				_bannedByThis = true;
				_appliedReason = conflict;
				return true;
			}

			if (!_bannedByThis)
				return false;

			_bannedByThis = false;
			_appliedReason = null;
			return CompatibilityDefines.Unban(SettingId, "verb-tick");
		}
	}
}
