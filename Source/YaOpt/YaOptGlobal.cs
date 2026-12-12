using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Threading;
using Verse;
using YaOpt.Helpers;
using YaOpt.Settings;

namespace YaOpt
{
	/// <summary>
	/// Provides global access to mod state, settings, and platform capabilities.
	/// </summary>
	/// <remarks>
	/// This static class serves as a central hub for accessing mod state and checking
	/// platform capabilities. It caches various flags and provides convenient access
	/// to the mod instance and settings.
	/// </remarks>
	public static class YaOptGlobal
	{
		/// <summary>
		/// Gets a value indicating whether debug logging is enabled.
		/// </summary>
		public static bool IsDebug => Settings?.DebugLogging == true;

		/// <summary>
		/// Gets a value indicating whether the Multiplayer mod is active.
		/// </summary>
		/// <remarks>
		/// Some optimizations are incompatible with multiplayer and are automatically disabled
		/// when this flag is true.
		/// </remarks>
		public static bool IsMultiplayer { get; internal set; }

		/// <summary>
		/// Gets a value indicating whether all required libraries have been loaded.
		/// </summary>
		public static bool IsLibraryLoaded { get; internal set; }

		/// <summary>
		/// Gets a value indicating whether the current thread is the Unity main thread.
		/// </summary>
		public static bool IsInMainThread => _isInMainThread;

		/// <summary>
		/// Gets a value indicating whether idle check throttle is enabled.
		/// </summary>
		/// <seealso cref="YaOpt.Helpers.IdleHelper"/>
		/// <seealso cref="YaOpt.YaOptSettings.OptIdleThrottle"/>
		public static bool IsIdleThrottleEnabled { get; internal set; }

		/// <summary>
		/// Gets the singleton mod instance.
		/// </summary>
		public static YaOptMod Mod => YaOptMod.Instance;

		/// <summary>
		/// The mod settings, assigned once by the <see cref="YaOptMod"/> constructor before any patch runs.
		/// </summary>
		/// <remarks>
		/// A field rather than a property over <see cref="YaOptMod.Instance"/>: this is read on every stat
		/// query and every draw call, and the instance hop is the only thing the indirection contributes.
		/// Writable only from inside this assembly, so no other mod can replace or clear it, and no game
		/// code can reach it before the constructor has run.
		/// </remarks>
		internal static YaOptSettings Settings;

		/// <summary>
		/// Gets the main Harmony instance for patching.
		/// </summary>
		public static Harmony Harmony => YaOptMod.Instance.Harmony;

		private static readonly Dictionary<string, bool> _modLookup = new Dictionary<string, bool>();

		[ThreadStatic]
		private static bool _isInMainThread;

		private static readonly Dictionary<OptimizationOption, bool> _optionSnapshot =
			new Dictionary<OptimizationOption, bool>();

		/// <summary>
		/// Checks whether a type with the specified full name exists in the loaded assemblies.
		/// </summary>
		/// <remarks>
		/// Results are cached for performance. This method is useful for soft dependency checks.
		/// </remarks>
		public static bool HasType(string typeFullName)
		{
			return TypeLookup.Get(typeFullName) != null;
		}

		/// <summary>
		/// Checks whether a mod with the specified identifier is active.
		/// </summary>
		/// <remarks>
		/// Results are cached for performance. Use this method to conditionally enable
		/// compatibility features based on other mods' presence.
		/// </remarks>
		public static bool HasMod(string modId)
		{
			if (!_modLookup.TryGetValue(modId, out var result))
			{
				result = ModLister.GetActiveModWithIdentifier(modId, ignorePostfix: true) != null;
				_modLookup[modId] = result;
			}
			return result;
		}

		/// <summary>
		/// Creates a snapshot of all optimization option states.
		/// </summary>
		/// <remarks>
		/// The snapshot is used by <see cref="AnyOptionChanged"/> to detect when settings
		/// have been modified and patches need to be reapplied. This should be called
		/// after patches are applied.
		/// </remarks>
		/// <seealso cref="AnyOptionChanged"/>
		public static void CreateOptionSnapshot()
		{
			if (Settings == null)
				return;

			foreach (var option in Settings.AllOptimizations)
			{
				if ((option.Flags & OptimizationFlags.NoSnapshot) == 0)
				{
					_optionSnapshot[option] = option._enabled;
				}
			}
			IsIdleThrottleEnabled = Settings.OptIdleThrottle.Enabled;
		}

		/// <summary>
		/// Recomputes <see cref="OptimizationOption.Applied"/> for every option. Sole writer of that field.
		/// </summary>
		/// <remarks>
		/// Called once at startup and at the end of every patch pass, immediately before the install pass
		/// itself, so the value a patched body gates on is the one its <c>Prepare</c> was decided from.
		/// A hot path reads this field instead of <c>Enabled</c> because the options can be edited while
		/// the game runs and only a reload plus a patch pass puts the new values into effect.
		/// </remarks>
		internal static void CaptureAppliedOptions()
		{
			var settings = Settings;
			if (settings == null)
				return;

			var options = settings.AllOptimizations;
			for (var i = 0; i < options.Count; i++)
			{
				var option = options[i];
				option.Applied = option.Enabled;
			}
		}

		/// <summary>
		/// Marks the current thread as the Unity main thread during startup.
		/// </summary>
		internal static void MarkAsMainThread()
		{
			if (!UnityData.IsInMainThread)
			{
				YaOptMod.Error($"Thread {Thread.CurrentThread.Name} is not the Unity main thread, " +
							   $"but MarkAsMainThread was called within it.");
			}
			_isInMainThread = true;
		}

		/// <summary>
		/// Checks whether any optimization option has changed since the last snapshot.
		/// </summary>
		/// <remarks>
		/// Two answers, because two things can move without the stored value moving: the player's own
		/// checkbox (the snapshot), and the conditions around it - a newly detected patch conflict holds an
		/// option off, and the hold is a computed term that no stored value records. The second comparison
		/// asks the question the patch pass actually cares about: is the set we would install now different
		/// from the set the installed patches were built from.
		/// </remarks>
		/// <seealso cref="CreateOptionSnapshot"/>
		public static bool AnyOptionChanged()
		{
			foreach (var pair in _optionSnapshot)
			{
				if (pair.Key._enabled != pair.Value)
					return true;
				if (pair.Key.Applied != pair.Key.Enabled)
					return true;
			}
			return false;
		}

		/// <summary>
		/// Bumped whenever a fact the settings labels render from can have changed: a ban, a lifted ban,
		/// a detected patch conflict, or a patch pass that may have re-decided the prepatch gates.
		/// </summary>
		/// <seealso cref="InvalidateMarkers"/>
		/// <seealso cref="YaOpt.Settings.SettingsPanel"/>
		internal static int MarkerRevision { get; private set; }

		/// <summary>
		/// Tells the settings panel its cached label text and measured row heights are stale.
		/// </summary>
		internal static void InvalidateMarkers()
		{
			MarkerRevision++;
		}

		/// <summary>
		/// Whether foreign-patch compatibility detection has run for the current patch set.
		/// </summary>
		/// <remarks>
		/// Foreign patches are installed during mod and static-constructor loading and do not change
		/// between save loads, so the reflection-heavy detection only runs once and
		/// <c>CompatibilityDefines</c> keeps the result. Clearing the play data or hot-reloading
		/// defs re-opens the window.
		/// </remarks>
		internal static bool CompatibilitySettled { get; private set; }

		internal static void MarkCompatibilitySettled()
		{
			CompatibilitySettled = true;
		}

		internal static void InvalidateCompatibility()
		{
			CompatibilitySettled = false;
		}
	}
}