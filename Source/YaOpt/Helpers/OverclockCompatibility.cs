using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Detects Overclock's experimental parallel pawn ticking.
	/// </summary>
	/// <remarks>
	/// Overclock (Harmony owner <c>soap.overclock</c>, <c>soap.overclock.ppt</c> for the prepatch pass)
	/// hooks <c>TickList.Tick</c> with <c>Overclock.Optimisations.ParallelPawnTicks.TickPrefix</c> and then
	/// ticks pawns on worker threads. Comp ticks would run concurrently there, and the per-thing stamp that
	/// <see cref="ThingCompTickCache"/> writes is not synchronized, so any form of it disables the option.
	///
	/// The feature is off by default, so an attached patch is the reliable signal. The settings dictionary
	/// is consulted as well because Overclock may prepatch after YaOpt installed its own patches, and a
	/// recorded prepatch failure means the worker threads never start.
	/// </remarks>
	internal static class OverclockCompatibility
	{
		private const string OwnerPrefix = "soap.overclock";

		private const string ParallelType = "Overclock.Optimisations.ParallelPawnTicks";

		private const string ParallelMethod = "TickPrefix";

		private const string SettingsHolderType = "Overclock.OverclockMod";

		private const string ParallelSettingKey = "parallelPawnTicks";

		private const string Reason = "Overclock parallel pawn ticking";

		private static string _verdict;

		private static bool _scanned;

		/// <summary>
		/// Drops the per-pass memo so the next probe reads the current patch state. Called at the start of
		/// every compatibility pass.
		/// </summary>
		internal static void ResetScanCache()
		{
			_scanned = false;
			_verdict = null;
		}

		/// <summary>
		/// Explains why the comp tick walk must stay off, or null.
		/// </summary>
		/// <remarks>
		/// Memoized for the pass: three detectors ask the same question, and when Overclock is not
		/// installed every ask is a guaranteed miss that walks the whole cached type table.
		/// </remarks>
		internal static string DescribeParallelPawnTick()
		{
			if (_scanned)
				return _verdict;

			_scanned = true;

			var parallel = AccessTools.TypeByName(ParallelType);
			if (parallel == null)
				return null;

			if (HasParallelPatch())
				return _verdict = Reason + " is patched in";

			var enabled = TryReadEnabledSetting(parallel, out var known);
			if (!known)
				return _verdict = Reason + " could not be read while " + OwnerPrefix + " is loaded";
			if (enabled)
				return _verdict = Reason + " is enabled in its settings";

			return null;
		}

		/// <summary>
		/// Looks for the prepatch hook on <c>TickList.Tick</c> rather than trusting Overclock's own
		/// <c>Prepatched</c> flag, which stays set even when the patch installation failed.
		/// </summary>
		private static bool HasParallelPatch()
		{
			var target = AccessTools.Method(typeof(TickList), nameof(TickList.Tick));
			var info = target == null ? null : Harmony.GetPatchInfo(target);
			if (info == null)
				return false;

			foreach (var patch in info.Prefixes)
			{
				if (patch?.owner == null || !patch.owner.StartsWith(OwnerPrefix, StringComparison.Ordinal))
					continue;
				if (patch.PatchMethod?.DeclaringType?.FullName != ParallelType)
					continue;
				if (patch.PatchMethod.Name == ParallelMethod)
					return true;
			}
			return false;
		}

		/// <summary>
		/// Reads <c>OverclockMod.Settings.optimisations["parallelPawnTicks"]</c>. <paramref name="known"/>
		/// reports whether the state could be determined at all, so an unreadable newer version is treated
		/// as a conflict instead of silently allowing both implementations.
		/// </summary>
		private static bool TryReadEnabledSetting(Type parallel, out bool known)
		{
			known = false;
			try
			{
				// A recorded prepatch failure unpatched the hook again, so no worker thread will run.
				var failureField = AccessTools.Field(parallel, "prepatchFailure");
				if (failureField == null)
					return false;
				if (failureField.GetValue(null) is string failure && failure.Length > 0)
				{
					known = true;
					return false;
				}

				var settings = GetSettings();
				if (settings == null)
				{
					// The mod is loaded but its settings object is not available yet; nothing can be
					// running off the main thread before it is, so this is not a conflict.
					known = true;
					return false;
				}

				var holder = settings.GetType().GetField("optimisations",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				if (holder?.GetValue(settings) is not IDictionary table)
					return false;

				known = true;
				if (!table.Contains(ParallelSettingKey))
					return false;

				return table[ParallelSettingKey] is bool flag && flag;
			}
			catch (Exception)
			{
				known = false;
				return false;
			}
		}

		/// <summary>
		/// Resolves <c>OverclockMod.Settings</c>. The 1.7 build exposes it as a public static field on
		/// <c>Overclock.OverclockMod</c> of type <c>Overclock.OverclockSettings</c>; earlier builds used a
		/// static property with the settings class nested, so both shapes are accepted.
		/// </summary>
		private static object GetSettings()
		{
			var holderType = AccessTools.TypeByName(SettingsHolderType);
			if (holderType == null)
				return null;

			var field = AccessTools.Field(holderType, "Settings");
			if (field != null)
				return field.GetValue(null);

			var getter = AccessTools.PropertyGetter(holderType, "Settings");
			return getter?.Invoke(null, null);
		}
	}
}
