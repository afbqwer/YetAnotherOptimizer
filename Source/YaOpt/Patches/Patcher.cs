using RimWorld;
using System;
using System.Reflection;
using Verse;
using YaOpt.Helpers;
using YaOpt.Helpers.Pathfinding;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Manages the application and removal of Harmony patches for the mod.
	/// </summary>
	internal static class Patcher
	{
		/// <summary>
		/// Tracks whether patches have been applied at least once.
		/// </summary>
		private static bool _hasPatched;

		/// <summary>
		/// Initializes the patcher and queues patching as a long event.
		/// This method is called during game startup to apply patches with a loading screen.
		/// </summary>
		public static void Init()
		{
			LongEventHandler.QueueLongEvent(PatchOnStartup, "YaOpt.Loading.Patching".Translate(), false, null);
		}

		/// <summary>
		/// Applies patches during the startup loading phase.
		/// </summary>
		private static void PatchOnStartup()
		{
			var start = StartupTiming.Now();
			WorldMapOptimizationHelper.CheckConflicts();
			StartupTiming.Report("WorldMapOptimizationHelper.CheckConflicts (patching)", start);

			start = StartupTiming.Now();
			DefLookupCacheHelper.CheckConflicts();
			StartupTiming.Report("DefLookupCacheHelper.CheckConflicts (patching)", start);

			start = StartupTiming.Now();
			TryPatch(true, false);
			YaOptGlobal.MarkCompatibilitySettled();
			StartupTiming.Report("Patcher.TryPatch (startup total)", start);

			start = StartupTiming.Now();
			CompatibilityChecker.Check(false);
			StartupTiming.Report("CompatibilityChecker.Check (patching)", start);
		}

		/// <summary>
		/// Checks for setting changes and triggers re-patching when loading a game.
		/// Called from <see cref="YaOptMod.ClearCaches"/> when a save game is loaded.
		/// </summary>
		public static void CheckAndRePatchOnLoadGame()
		{
			// Compatibility detection is settled after the startup pass; only a cleared play data
			// window re-opens it.
			var start = StartupTiming.Now();
			if (!YaOptGlobal.CompatibilitySettled)
			{
				WorldMapOptimizationHelper.CheckConflicts();
				DefLookupCacheHelper.CheckConflicts();
			}
			StartupTiming.Report("Compatibility checks (load)", start);

			start = StartupTiming.Now();
			TryPatch(false, true);
			YaOptGlobal.MarkCompatibilitySettled();
			StartupTiming.Report("Patcher.TryPatch (load total)", start);

			start = StartupTiming.Now();
			CompatibilityChecker.Check(true);
			StartupTiming.Report("CompatibilityChecker.Check (load)", start);
		}

		/// <summary>
		/// Applies or reapplies all Harmony patches based on current settings. 
		/// If any errors occur during patching, a warning message is displayed to the player.
		/// </summary>
		public static void TryPatch(bool force, bool changeLongEventTitle, bool updateOptionSnapshot = true)
		{
			// Foreign patch detection is settled once after startup. Re-running the reflection on
			// every save load only repeats the same answers; a settled load re-patches from the
			// cached state only when an option changed.
			var compatibilityChanged = false;
			if (force || !YaOptGlobal.CompatibilitySettled)
			{
				var refreshStart = StartupTiming.Now();
				compatibilityChanged = RefreshCompatibility();
				StartupTiming.Report("Patcher.Refresh", refreshStart);
			}

			if (!force && !compatibilityChanged && !YaOptGlobal.AnyOptionChanged())
				return;

			if (changeLongEventTitle)
			{
				LongEventHandler.SetCurrentEventText("YaOpt.Loading.Patching".Translate());
			}

			var noError = true;
			var patchStart = StartupTiming.Now();
			try
			{
				YaOptMod.Debug("Preparing to run patcher");
				var assembly = Assembly.GetExecutingAssembly();
				var harmony = YaOptMod.Instance.Harmony;

				// Uninstall existing patches if already patched.
				if (_hasPatched)
				{
					YaOptMod.Debug("Uninstalling exist patches...");
					harmony.UnpatchAll(harmony.Id);
					_hasPatched = false;
				}

				// Decide whether the thing index can be maintained at all before any patch that
				// depends on it is applied; Prepare() of those patches reads the result and their
				// evaluation order is not something we control.
				ListerThingsHelper.EvaluateFastRemoveAvailability();

				// Apply Harmony patches from the current assembly.
				YaOptMod.Debug("Patching...");
				var corePatchesSucceeded = harmony.TryPatchAll(assembly);
				noError &= corePatchesSucceeded;
				if (corePatchesSucceeded)
				{
					// Caches may have been populated before their maintenance patches existed.
					ListerBuildingsCache.Invalidate();
					RefuelWorkCandidates.Invalidate();
				}
				_hasPatched = true;
				YaOptMod.Debug("Patcher complated");
			}
			catch (Exception ex)
			{
				YaOptMod.Error(ex.ToString());
				noError = false;
			}
			StartupTiming.Report("Harmony patch application", patchStart);
			if (!noError)
			{
				YaOptMod.Panic("Error(s) happened while patching. The game may not run properly.");
				Messages.Message("YaOpt.Message.ErrorWhilePatching".Translate().ToString(),
					null, MessageTypeDefOf.CautionInput, false);
			}

			if (updateOptionSnapshot)
				YaOptGlobal.CreateOptionSnapshot();
		}

		/// <summary>
		/// Runs the reflection-heavy compatibility detection. Returns true when an option was newly
		/// banned or unbanned, i.e. when patches have to be reapplied even if the player changed
		/// nothing.
		/// </summary>
		private static bool RefreshCompatibility()
		{
			var rloChanged = RloCompatibility.Refresh();
			var gppChanged = GppCompatibility.Refresh();
			// The empty comp option is banned by overlapping owners, and the Prepatcher gate below reads
			// that ban through the option, so it has to settle first.
			var emptyCompChanged = EmptyCompTickCompatibility.Refresh();
			var emptyHediffCompChanged = EmptyHediffCompTickCompatibility.Refresh();
			var verbTickChanged = VerbTickSkipCompatibility.Refresh();
			PrepatcherState.Refresh();
			var gridChanged = GridOptimizationCompat.Refresh();
			var pathfindingChanged = PathfindingOptimizationCompat.Refresh();
			GenerationOptimizationCompat.Refresh();
			QuestGenerationOptimizationCompat.Refresh();
			PawnGenerationIndexCompat.Refresh();
			PawnGearRebuildCompat.Refresh();
			PatchConflictDetector.Refresh();
			return rloChanged || gppChanged || emptyCompChanged || emptyHediffCompChanged ||
				verbTickChanged || gridChanged || pathfindingChanged;
		}
	}
}