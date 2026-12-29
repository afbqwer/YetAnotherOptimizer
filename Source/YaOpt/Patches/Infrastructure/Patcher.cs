using RimWorld;
using System;
using System.Collections.Generic;
using System.Reflection;
using Verse;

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

			// Foreign transpilers are removed here, not from TryPatch: the removal is one-way for
			// the session, so a re-patch on save load must not try to repeat it.
			HatweakerPositionPatch.TryRemove();

			start = StartupTiming.Now();
			CompatibilityChecker.Check(false);
			StartupTiming.Report("CompatibilityChecker.Check (patching)", start);

			// Defs are loaded and the option gates are settled; build the stage tables on the main thread
			// before anything can call StageAtSeverity from a render worker.
			start = StartupTiming.Now();
			StageSeverity.Prewarm();
			StartupTiming.Report("StageSeverity.Prewarm", start);

			// Same reasoning as the stage tables: the def data a VEF clean-pawn verdict needs is loaded
			// now, and building the tables here keeps that cost off the first tick that rebuilds a cache.
			start = StartupTiming.Now();
			VEFScalingCleanPawn.Prewarm();
			StartupTiming.Report("VEFScalingCleanPawn.Prewarm", start);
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

				// Sole writer of Applied, placed after every decision that runs before the install pass
				// (bans, conflict defaults, the host checks above) so a patched body gates on the value its
				// Prepare() is decided from. It cannot move later: Prepare() runs inside TryPatchAll and
				// already reads the option. What this placement buys is that the window below holds no
				// state change - every Ban and PatchConflict call in the mod sits above this line, and no
				// Prepare() writes option state - so the two values stay equal for the whole pass.
				YaOptGlobal.CaptureAppliedOptions();

				// Apply Harmony patches from the current assembly.
				YaOptMod.Debug("Patching...");
				var corePatchesSucceeded = harmony.TryPatchAll(assembly);
				noError &= corePatchesSucceeded;
				if (corePatchesSucceeded)
				{
					// Two closed instances of one generic method share a body; both patches report success
					// and only the last one survives. Report it here, where the target list is complete.
					var genericStart = StartupTiming.Now();
					PatchConflictGuard.CheckSharedGenericTargets(harmony);
					StartupTiming.Report("shared generic target check", genericStart);

					// Caches may have been populated before their maintenance patches existed.
					ListerBuildingsCache.Invalidate();
					RefuelWorkCandidates.Invalidate();

					// Now that our own patches are in Harmony's tables, the survival check can be told
					// which methods they own. Recording it before this point finds nothing.
					DuplicateResolver.SnapshotTargets();

					// A note written before this install may describe a state this install just changed.
					DuplicateResolver.ClearRuntimeSkipReasons();

					// ...including a refusal this very pass recorded: that row is one of the cleared ones, so
					// the note for an install that just refused itself has to be written after the clearing.
					PortraitBakeBatcher.ApplyInstallNote();
					ParallelPreDrawHelper.ApplyInstallNote();
					PortraitPreDrawBatcher.ApplyInstallNote();

					// A saved answer applied again during this pass sets their switch, and the file write
					// behind it waits for a safe moment. This is that moment when the pass ran in game; at
					// startup the menu hook does it.
					DuplicateResolver.FlushPendingIfSafe();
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

			// The pass can re-decide the facts the settings labels render: the fast-removal conflict, the
			// beauty refusal and every detected patch conflict.
			YaOptGlobal.InvalidateMarkers();

			if (updateOptionSnapshot)
				YaOptGlobal.CreateOptionSnapshot();
		}

		/// <summary>
		/// Re-runs the detectors whose answer can change while the game is running and reapplies the
		/// patches when one of them flipped.
		/// </summary>
		/// <remarks>
		/// The settings window calls this once as it opens rather than every frame. GPP and Overclock only
		/// change a feature from their own window, which means this one closed in between, so a per-frame
		/// rescan could only repeat answers. One pass still walks several dozen Harmony patch tables and
		/// probes types that are absent on most installs.
		/// </remarks>
		internal static void RefreshSettingsCompatibility()
		{
			GppCompatibility.ResetScanCache();
			OverclockCompatibility.ResetScanCache();

			// One flipped detector is what turns opening this window into a full uninstall/install pass
			// (about a second on a large mod list), so the log names the ones that flipped.
			var changedBy = new List<string>(8);
			Mark(GppCompatibility.Refresh(), "GppCompatibility", changedBy);
			// The empty comp options are banned through the same detectors and the Prepatcher gate reads
			// those bans, so all four settle before a single re-patch.
			Mark(EmptyCompTickCompatibility.Refresh(), "EmptyCompTickCompatibility", changedBy);
			Mark(EmptyHediffCompTickCompatibility.Refresh(), "EmptyHediffCompTickCompatibility", changedBy);
			Mark(VerbTickSkipCompatibility.Refresh(), "VerbTickSkipCompatibility", changedBy);
			Mark(GeneTickSkipCompatibility.Refresh(), "GeneTickSkipCompatibility", changedBy);
			Mark(PreceptTickCompatibility.Refresh(), "PreceptTickCompatibility", changedBy);
			Mark(WorldObjectTickCompatibility.Refresh(), "WorldObjectTickCompatibility", changedBy);
			// The tale options are banned by the same foreign-patch rule, so they settle before the
			// single re-patch as well.
			Mark(TaleCompatibility.Refresh(), "TaleCompatibility", changedBy);

			if (changedBy.Count == 0)
				return;

			YaOptMod.Log("[Settings] re-patching because " + string.Join(", ", changedBy) + " changed");
			TryPatch(true, false);
		}

		private static void Mark(bool changed, string name, List<string> changedBy)
		{
			if (changed && !changedBy.Contains(name))
				changedBy.Add(name);
	}

		/// <summary>
		/// Runs the reflection-heavy compatibility detection. Returns true when an option was newly
		/// banned or unbanned, i.e. when patches have to be reapplied even if the player changed
		/// nothing.
		/// </summary>
		private static bool RefreshCompatibility()
		{
			GppCompatibility.ResetScanCache();
			OverclockCompatibility.ResetScanCache();

			// Each detector is timed on its own. With debug logging off a report costs one timestamp read,
			// and a session that feels slow needs this split before any of it can be attributed.
			var start = StartupTiming.Now();
			var rloChanged = RloCompatibility.Refresh();
			StartupTiming.Report("compat: RloCompatibility", start);

			start = StartupTiming.Now();
			var gppChanged = GppCompatibility.Refresh();
			StartupTiming.Report("compat: GppCompatibility", start);

			// The empty comp option is banned by overlapping owners, and the Prepatcher gate below reads
			// that ban through the option, so it has to settle first.
			start = StartupTiming.Now();
			var emptyCompChanged = EmptyCompTickCompatibility.Refresh();
			StartupTiming.Report("compat: EmptyCompTickCompatibility", start);

			start = StartupTiming.Now();
			var emptyHediffCompChanged = EmptyHediffCompTickCompatibility.Refresh();
			StartupTiming.Report("compat: EmptyHediffCompTickCompatibility", start);

			start = StartupTiming.Now();
			var verbTickChanged = VerbTickSkipCompatibility.Refresh();
			StartupTiming.Report("compat: VerbTickSkipCompatibility", start);

			start = StartupTiming.Now();
			var geneTickChanged = GeneTickSkipCompatibility.Refresh();
			StartupTiming.Report("compat: GeneTickSkipCompatibility", start);

			start = StartupTiming.Now();
			var preceptTickChanged = PreceptTickCompatibility.Refresh();
			StartupTiming.Report("compat: PreceptTickCompatibility", start);

			start = StartupTiming.Now();
			var worldObjectTickChanged = WorldObjectTickCompatibility.Refresh();
			StartupTiming.Report("compat: WorldObjectTickCompatibility", start);

			// Runs before CaptureAppliedOptions in TryPatch, so a ban placed here is already visible to
			// Prepare() when the patch pass that follows decides whether to install the tale patches.
			start = StartupTiming.Now();
			var taleChanged = TaleCompatibility.Refresh();
			StartupTiming.Report("compat: TaleCompatibility", start);

			// PatchConflictDetector.Refresh runs this a second time at its end, so this line only holds the
			// first recomputation; the second one shows up inside that detector's own line.
			start = StartupTiming.Now();
			PrepatcherState.Refresh();
			StartupTiming.Report("compat: PrepatcherState (first)", start);

			start = StartupTiming.Now();
			var gridChanged = GridOptimizationCompat.Refresh();
			StartupTiming.Report("compat: GridOptimizationCompat", start);

			start = StartupTiming.Now();
			var lightingChanged = LightingOptimizationCompat.Refresh();
			StartupTiming.Report("compat: LightingOptimizationCompat", start);

			start = StartupTiming.Now();
			var pathfindingChanged = PathfindingOptimizationCompat.Refresh();
			StartupTiming.Report("compat: PathfindingOptimizationCompat", start);

			start = StartupTiming.Now();
			GenerationOptimizationCompat.Refresh();
			StartupTiming.Report("compat: GenerationOptimizationCompat", start);

			start = StartupTiming.Now();
			QuestGenerationOptimizationCompat.Refresh();
			StartupTiming.Report("compat: QuestGenerationOptimizationCompat", start);

			start = StartupTiming.Now();
			PawnGenerationIndexCompat.Refresh();
			StartupTiming.Report("compat: PawnGenerationIndexCompat", start);

			start = StartupTiming.Now();
			PawnGearRebuildCompat.Refresh();
			StartupTiming.Report("compat: PawnGearRebuildCompat", start);

			start = StartupTiming.Now();
			PatchConflictDetector.Refresh();
			StartupTiming.Report("compat: PatchConflictDetector (includes second PrepatcherState)", start);

			// Last, so every conflict recorded above is already in place: the conflict-resolution pass reads the
			// live option state and may lower a default. It must stay above CaptureAppliedOptions in
			// TryPatch, which is where this method is called from.
			start = StartupTiming.Now();
			DuplicateResolver.ResolveInPatchPass();
			StartupTiming.Report("compat: DuplicateResolver", start);

			return rloChanged || gppChanged || emptyCompChanged || emptyHediffCompChanged ||
				verbTickChanged || geneTickChanged || preceptTickChanged || worldObjectTickChanged ||
				taleChanged || gridChanged || lightingChanged || pathfindingChanged;
		}
	}
}