using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Writes WOWGAG's Performance Patch settings through the same objects its own settings window
	/// edits: <c>GUIPerformancePatch.GppMod.Settings</c> (backed by the static field
	/// <c>GppMod17.Settings</c>) with plain <c>bool</c> fields scribed by <c>GppSettings.ExposeData</c>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is deliberately not a Harmony-level intervention. GPP binds each feature to its field and
	/// detaches the patch itself when the field turns false (its per-frame <c>GppPatchToggle</c> sync:
	/// <c>DetachOwned</c> then clears the station's <c>Attached</c> flag), which is also what its own
	/// settings window does. Writing the field before GPP installs is the cleanest form: the install
	/// gate reads the field once and the station never attaches, so it never takes over a YaOpt patch.
	/// </para>
	/// <para>
	/// Unpatching GPP's methods directly is not an option: its <c>RecheckBody</c> ignores the setting
	/// and keeps stripping every owner-prefixed patch while <c>Attached</c> stays true, so a raw
	/// Unpatch leaves both sides half-installed.
	/// </para>
	/// <para>
	/// Every member here runs on the main thread; <see cref="TryPersist"/> is additionally gated on
	/// <see cref="Scribe.mode"/> so it is never called from inside another settings pass.
	/// </para>
	/// </remarks>
	internal sealed class GppToggle : IForeignToggle
	{
		internal const string GppModId = "wowgag.guiperformancepatch";

		/// <summary>The About.xml display name, used until the running mod list is published.</summary>
		private const string GppModNameFallback = "WOWGAG's Performance Patch";

		private static string _gppModName;

		/// <summary>
		/// The other mod's display name exactly as its About.xml spells it, for every player-visible
		/// string and log line that names it.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Read from <see cref="LoadedModManager.RunningMods"/> rather than from its Mod class: the content
		/// pack is published before any settings object exists, and this name is also needed by log lines
		/// written before that resolution. Their About name carries a tag prefix the short form we used to
		/// hard-code did not, so a fixed string here drifts the moment they rename.
		/// </para>
		/// <para>
		/// Only a successful lookup is cached. A call that lands before the mod list is filled, or on a
		/// session without the mod, must not latch the fallback for the rest of the run; the scan walks the
		/// running mod list and runs only on player-triggered paths, never per frame.
		/// </para>
		/// </remarks>
		internal static string GppModName
		{
			get
			{
				if (_gppModName != null)
					return _gppModName;

				try
				{
					var mods = LoadedModManager.RunningMods;
					if (mods != null)
					{
						foreach (var pack in mods)
						{
							if (pack == null || pack.PackageId != GppModId)
								continue;
							var name = pack.Name;
							if (!string.IsNullOrEmpty(name))
								_gppModName = name;
							break;
						}
					}
				}
				catch (Exception)
				{
					// The list is not published yet; the fallback below is the About name.
				}

				return _gppModName ?? GppModNameFallback;
			}
		}

		private const string SettingsHostType = "GUIPerformancePatch.GppMod17";

		private const string SettingsFacadeType = "GUIPerformancePatch.GppMod";

		private readonly Dictionary<string, FieldInfo> _fields = new Dictionary<string, FieldInfo>(8, StringComparer.Ordinal);

		private ModSettings _settings;

		private bool _resolved;

		private bool _warnedMissing;

		public string ModId => GppModId;

		public bool IsPresent
		{
			get
			{
				Resolve();
				return _settings != null;
			}
		}

		/// <summary>
		/// The settings object GPP itself mutates. Kept as <see cref="ModSettings"/> so the same instance
		/// is written back to disk instead of a copy.
		/// </summary>
		internal ModSettings Settings
		{
			get
			{
				Resolve();
				return _settings;
			}
		}

		public bool TryReadOn(string field, out bool on)
		{
			on = false;
			if (string.IsNullOrEmpty(field))
				return false;

			var info = Field(field);
			var settings = _settings;
			if (info == null || settings == null)
				return false;

			try
			{
				if (!(info.GetValue(settings) is bool value))
					return false;
				on = value;
				return true;
			}
			catch (Exception ex)
			{
				YaOptMod.Debug("GppToggle: reading " + field + " failed: " + ex.GetType().Name);
				return false;
			}
		}

		public bool TryReadListCount(string field, out int count)
		{
			count = 0;
			if (string.IsNullOrEmpty(field))
				return false;

			Resolve();
			var settings = _settings;
			if (settings == null)
				return false;

			try
			{
				var info = settings.GetType().GetField(field,
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				if (info == null || !(info.GetValue(settings) is ICollection<string> list))
					return false;
				count = list.Count;
				return true;
			}
			catch (Exception ex)
			{
				YaOptMod.Debug("GppToggle: reading the length of " + field + " failed: " + ex.GetType().Name);
				return false;
			}
		}

		public bool TrySetOff(string field)
		{
			if (string.IsNullOrEmpty(field))
				return false;

			var info = Field(field);
			var settings = _settings;
			if (info == null || settings == null)
				return false;

			try
			{
				info.SetValue(settings, false);
				return true;
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("Could not turn off " + GppModName + "." + field + ": " + ex.GetType().Name);
				return false;
			}
		}

		public bool TryPersist()
		{
			Resolve();
			var settings = _settings;
			if (settings == null)
				return false;
			if (!YaOptGlobal.IsInMainThread)
				return false;
			if (Scribe.mode != LoadSaveMode.Inactive)
				return false;

			try
			{
				settings.Write();
				return true;
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("Could not save " + GppModName + " settings: " + ex.GetType().Name);
				return false;
			}
		}

		private FieldInfo Field(string name)
		{
			Resolve();
			if (_fields.TryGetValue(name, out var info))
				return info;

			var settings = _settings;
			if (settings == null)
				return null;

			info = settings.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			_fields[name] = info;
			if (info == null || info.FieldType != typeof(bool))
			{
				YaOptMod.Warning(GppModName + " has no bool setting named " + name +
					"; that duplicate cannot be resolved automatically.");
				return null;
			}
			return info;
		}

		/// <summary>
		/// Resolves the settings object once, and only records success. A null result here means our mod was
		/// constructed before the foreign one, so the caller is allowed to ask again from the patch pass
		/// instead of being locked out by a flag that claims a failed lookup was final.
		/// </summary>
		private void Resolve()
		{
			if (_resolved)
				return;

			if (!YaOptGlobal.HasMod(GppModId))
			{
				// Absence is final: the mod list is fixed for the session.
				_resolved = true;
				return;
			}

			try
			{
				var host = AccessTools.TypeByName(SettingsHostType);
				var settings = host == null
					? null
					: AccessTools.Field(host, "Settings")?.GetValue(null) as ModSettings;
				if (settings == null)
				{
					var facade = AccessTools.TypeByName(SettingsFacadeType);
					settings = facade == null
						? null
						: AccessTools.Property(facade, "Settings")?.GetValue(null, null) as ModSettings;
				}

				if (settings == null)
				{
					// Stays unresolved so a later pass can try again; warned once so a mod that is present
					// but exposes no settings does not spam the log every pass.
					if (!_warnedMissing)
					{
						_warnedMissing = true;
						YaOptMod.Warning(GppModName + " is loaded but its settings object could not be reached " +
							"yet; the compatibility check will retry on the next patch pass.");
					}
					return;
				}

				_settings = settings;
				_resolved = true;
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("Could not read " + GppModName + " settings: " + ex.GetType().Name);
			}
		}
	}
}
