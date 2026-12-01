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

		internal static string DescribeParallelPawnTick()
		{
			var parallel = AccessTools.TypeByName(ParallelType);
			if (parallel == null)
				return null;

			if (HasParallelPatch())
				return Reason + " is patched in";

			var enabled = TryReadEnabledSetting(parallel, out var known);
			if (!known)
				return Reason + " could not be read while " + OwnerPrefix + " is loaded";
			if (enabled)
				return Reason + " is enabled in its settings";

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

				var holderType = AccessTools.TypeByName(SettingsHolderType);
				var getter = holderType == null ? null : AccessTools.PropertyGetter(holderType, "Settings");
				if (getter == null)
					return false;

				var settings = getter.Invoke(null, null);
				if (settings == null)
				{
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
	}
}
