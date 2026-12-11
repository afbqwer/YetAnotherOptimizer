using System;
using System.Reflection;
using YaOpt.Defines;

namespace YaOpt.Helpers
{
	public static class RloCompatibility
	{
		private const string SettingsTypeName = "RimWorldLoadingOptimizer.RLOSettings";
		private const string Reason = "RimWorld Loading Optimizer (Texture lookup index)";

		private static bool _settingsSeen;
		private static bool _textureLookupWasEnabled;
		private static bool _textureLookupDisabled;
		private static bool _reported;

		public static object PrepareSettings(object settings)
		{
			if (settings == null || settings.GetType().FullName != SettingsTypeName)
				return settings;

			_settingsSeen = true;
			try
			{
				var field = settings.GetType().GetField("textureLookup",
					BindingFlags.Instance | BindingFlags.Public);
				if (field == null || field.FieldType != typeof(bool))
				{
					Report("RimWorld Loading Optimizer's Texture lookup index setting could not be read; YaOpt's overlapping texture caches stay locked.");
					return settings;
				}

				if ((bool)field.GetValue(settings))
				{
					field.SetValue(settings, false);
					_textureLookupWasEnabled = true;
					Report("RimWorld Loading Optimizer's Texture lookup index was disabled before its patches were installed. YaOpt's overlapping texture caches are locked for this session.");
				}
				_textureLookupDisabled = true;
			}
			catch (Exception ex)
			{
				Report("RimWorld Loading Optimizer's Texture lookup index could not be disabled: " + ex.Message +
					   " YaOpt's overlapping texture caches stay locked.");
			}
			return settings;
		}

		internal static bool Refresh()
		{
			var conflict = _settingsSeen && (_textureLookupWasEnabled || !_textureLookupDisabled);
			var changed = SetBan(nameof(YaOptSettings.OptGraphicTextureCache), conflict);
			changed |= SetBan(nameof(YaOptSettings.OptWorldMapTextureCache), conflict);
			return changed;
		}

		private static bool SetBan(string settingId, bool conflict)
		{
			var hasReason = CompatibilityDefines.CachedBannedBy.TryGetValue(settingId, out var existingReason);
			if (!conflict)
			{
				return hasReason && existingReason == Reason && CompatibilityDefines.Unban(settingId, "rlo");
			}

			if (hasReason)
				return false;

			CompatibilityDefines.Ban(settingId, Reason, "rlo");
			return true;
		}

		private static void Report(string message)
		{
			if (_reported)
				return;
			_reported = true;
			YaOptMod.Warning(message);
		}
	}
}
