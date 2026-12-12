using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Defines;
using YaOpt.Patches;
using YaOpt.Settings;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Decides who owns a capability YaOpt shares with another mod, and carries that decision out:
	/// our own option is disabled through the ordinary conflict path, and the foreign switch is written
	/// only when the player explicitly asked for that side.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Timing matters more than the decision. GPP's stations read their switch once, when they install
	/// (<c>GppHeldTick</c> returns early unless the field is on, and its toggle branches on the same
	/// field). A write while a colony runs therefore only dismantles a station that is already attached,
	/// and it has to race the foreign mod's own recheck to survive - a half-fix wearing the label of a
	/// fix. So the switch is written from the main menu: the next launch's install gate reads false and
	/// the station is never attached, which is the only clean outcome. The dialog says as much and the
	/// player restarts.
	/// </para>
	/// <para>
	/// Two rules outrank the shipped default. E3: while the other mod's parallel ticking is on, its side
	/// keeps every capability that would otherwise run our code on its worker threads, because our caches
	/// assume the serial tick. And a saved player choice outranks both defaults, except that a choice of
	/// "let us run" cannot be carried out while that parallel axis is on - it is held and reported instead
	/// of silently writing the other mod's switch off.
	/// </para>
	/// <para>
	/// Per frame this costs a handful of boolean reads and one list comparison while a colony runs; the
	/// deferred write is flushed from <see cref="TickMenu"/> on the main menu and from
	/// <see cref="Tick"/> once a colony runs. The table scan behind the questions runs once per launch,
	/// not per frame.
	/// </para>
	/// </remarks>
	internal static class DuplicateResolver
	{
		/// <summary>
		/// How many times a choice of "let us run" is re-applied after the foreign mod turns the switch
		/// back on. The count resets every launch; after the cap the capability is left contested.
		/// </summary>
		internal const int MaxReassert = 3;

		/// <summary>First survival check, in ticks of play, after a load or a new game.</summary>
		private const int SurvivalFirstTick = 300;

		/// <summary>Repeat interval for the survival check.</summary>
		private const int SurvivalInterval = 2500;

		private static readonly GppToggle Gpp = new GppToggle();

		private static readonly Dictionary<string, int> Reasserts =
			new Dictionary<string, int>(StringComparer.Ordinal);

		private static readonly HashSet<string> Stopped =
			new HashSet<string>(StringComparer.Ordinal);

		/// <summary>
		/// Capabilities whose own option we turned off because the parallel rule applied. Kept apart from
		/// the persisted conflict defaults so switching parallel back off can restore them without
		/// guessing whether the player turned the option off by hand.
		/// </summary>
		private static readonly HashSet<string> ParallelDefaults =
			new HashSet<string>(StringComparer.Ordinal);

		/// <summary>Capabilities already warned about once, so the log gets one line each.</summary>
		private static readonly HashSet<string> ParallelHeld =
			new HashSet<string>(StringComparer.Ordinal);

		private static readonly HashSet<string> TakenOverLogged =
			new HashSet<string>(StringComparer.Ordinal);

		/// <summary>
		/// Every capability still waiting for an answer. The window asks about all of them at once, so the
		/// queue is drained on the first pass rather than one item per dialog.
		/// </summary>
		private static readonly List<DuplicateCapability> PendingPrompts =
			new List<DuplicateCapability>(8);

		/// <summary>Methods each capability's patch classes were attached to, as of the first patch pass.</summary>
		private static readonly Dictionary<string, List<MethodBase>> Targets =
			new Dictionary<string, List<MethodBase>>(16, StringComparer.Ordinal);

		private static bool _snapshotTaken;

		private static bool _earlyResolved;

		/// <summary>
		/// True once the main-menu pass has scanned the table this session. Sixteen rows plus the Harmony
		/// target snapshot is a visible cost, so the scan must not repeat on every menu frame.
		/// </summary>
		private static bool _menuScanDone;

		private static bool _pendingPatch;

		private static bool _pendingPersist;

		private static string _persistFor;

		private static int _survivalCheckedAt = -1;

		/// <summary>
		/// Attempts left in the post-write re-check. The foreign mod detaches its patches from its own
		/// settings poll rather than from our write, so one immediate re-check still sees the prefix
		/// attached and would leave the ban - and with it our option - off for the whole session.
		/// </summary>
		/// <remarks>
		/// Counted in calls of <see cref="Tick"/>, not in game ticks: the same code also runs on the main
		/// menu, where there is no tick manager to read, and no clock is needed for "try a few more times".
		/// One call is one game tick once a colony runs.
		/// </remarks>
		private static int _recheckAttemptsLeft;

		/// <summary>Calls still to skip before the next attempt; the detectors walk patch tables, so not every call.</summary>
		private static int _recheckGapLeft;

		/// <summary>How many times the post-write re-check runs before it gives up.</summary>
		private const int RecheckAttempts = 60;

		/// <summary>Calls between two attempts.</summary>
		private const int RecheckGap = 30;

		/// <summary>Foreign switch adapter, exposed so the dialog can name the mod and field.</summary>
		internal static IForeignToggle Foreign => Gpp;

		/// <summary>
		/// Applies every decision that does not need the player: a saved choice, and - for the two
		/// capabilities where GPP unpatchs us - the default of letting GPP own it.
		/// </summary>
		/// <remarks>
		/// Runs from the static constructor, ahead of GPP's batched install, so the foreign switch it
		/// writes is read by GPP's own install gate. A capability without a saved choice is not written
		/// here on our side of the table: writing another mod's config waits for the player's answer.
		/// </remarks>
		internal static void ResolveEarly()
		{
			if (_earlyResolved)
				return;
			_earlyResolved = true;

			var settings = YaOptGlobal.Settings;
			if (settings == null)
				return;
			if (!Gpp.IsPresent)
				return;

			GppParallel.Refresh(Gpp);

			var caps = ForeignDuplicateRegistry.Capabilities;
			for (var i = 0; i < caps.Length; i++)
			{
				var cap = caps[i];
				if (!IsArbitrable(cap))
					continue;

				var saved = settings.GetDuplicateChoice(cap.Name);
				if (saved.HasValue)
				{
					// A "let us run" answer cannot be carried out while their workers tick our targets.
					if (saved.Value != DuplicateOwner.Self || !GppParallel.Blocks(cap.ParallelAxis))
						Apply(cap, saved.Value);
					continue;
				}

				// E1 only: lowering our own default writes nothing foreign.
				if (cap.DefaultOwner == DuplicateOwner.Foreign)
					ApplyForeign(cap);
			}
		}

		/// <summary>
		/// Re-applies saved choices and raises the question where both sides are on and the player has
		/// not answered yet. Called from the patch pass, which is the moment the live option state is
		/// visible and still ahead of <see cref="YaOptGlobal.CaptureAppliedOptions"/>.
		/// </summary>
		internal static void ResolveInPatchPass()
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || !Gpp.IsPresent)
				return;

			// Recorded here, before the foreign mod can re-strip anything, so the survival check later has
			// the exact method identities Harmony installed.
			SnapshotTargets();
			GppParallel.Refresh(Gpp);

			var caps = ForeignDuplicateRegistry.Capabilities;
			for (var i = 0; i < caps.Length; i++)
			{
				var cap = caps[i];

				// Report rows carry no decision: they only make a stripped patch visible.
				if (cap.Relation == DuplicateRelation.TakenOver)
				{
					ReportTakenOver(cap);
					continue;
				}

				// Rows whose ownership an existing hard ban already settles stay read-only, so the table
				// never offers a choice the checkbox cannot carry out.
				if (cap.LockedByCounterpart)
				{
					ReportLocked(cap);
					continue;
				}

				if (!IsArbitrable(cap))
					continue;

				var saved = settings.GetDuplicateChoice(cap.Name);

				if (GppParallel.Blocks(cap.ParallelAxis))
				{
					// The parallel rule: the foreign side keeps it while its workers are running, and there is
					// no "ours anyway" path - our caches are written for the serial tick, so the only way to
					// our side is to turn their parallel options off first.
					if (saved.HasValue)
					{
						if (saved.Value == DuplicateOwner.Self)
							HoldForParallel(cap);
						else if (saved.Value == DuplicateOwner.Foreign)
							ApplyForeign(cap);
					}
					else if (cap.DefaultOwner == DuplicateOwner.Foreign)
					{
						ApplyForeign(cap);
					}
					else
					{
						ApplyParallelDefault(cap);
					}

					// Parallel-held rows are shown as a "parallel yield" status only; they never enter the
					// answer queue. The menu scan decides what is clickable from the live signature instead.
					continue;
				}

				// Parallel is gone: whatever we lowered because of it goes back to its normal default.
				ReleaseParallelDefault(cap);

				// A retirement row has no YaOpt side, so "both on" cannot describe it. Applying a saved
				// choice reasserts the write through Apply; the menu scan queues it while the switch is on.
				if (cap.RetireForeign)
				{
					if (saved.HasValue)
						Apply(cap, saved.Value);
					continue;
				}

				if (saved.HasValue)
				{
					Apply(cap, saved.Value);
					continue;
				}

				if (cap.DefaultOwner == DuplicateOwner.Foreign)
					ApplyForeign(cap);
			}
		}

		/// <summary>
		/// Records the player's answer and carries it out. Explicit choice is the only path that enables
		/// our option or writes a foreign switch on the "we run" side.
		/// </summary>
		internal static void SetChoice(DuplicateCapability cap, DuplicateOwner choice)
		{
			if (!ApplyChoice(cap, choice))
				return;

			_pendingPatch = true;
			YaOptGlobal.InvalidateMarkers();
		}

		/// <summary>
		/// Applies every answer from the summary window in one go: one set of writes, one re-patch.
		/// </summary>
		internal static void ApplyChoices(List<DuplicateChoice> choices)
		{
			if (choices == null || choices.Count == 0)
				return;

			var applied = 0;
			for (var i = 0; i < choices.Count; i++)
			{
				if (ApplyChoice(choices[i].Capability, choices[i].Owner))
					applied++;
			}

			// Always refresh the prompt signature after an answer batch: even when every row was answered
			// "later", the signature must land on disk so the window does not open again on the next
			// launch over the same clickable set.
			var settings = YaOptGlobal.Settings;
			var newSig = ComputePromptSignature();
			var sigChanged = false;
			if (settings != null && newSig != null)
			{
				sigChanged = !string.Equals(newSig, settings.DuplicatePromptSignature, StringComparison.Ordinal);
				settings.DuplicatePromptSignature = newSig;
			}

			if (applied == 0 && !sigChanged)
				return;

			_pendingPatch = true;
			YaOptGlobal.InvalidateMarkers();

			// The menu has no settings window behind it, and the game only writes mod settings when one closes,
			// so the answers are saved here: the restart this window asks for is the moment they must already
			// be on disk, and the next launch's ResolveEarly is what keeps the question from coming back.
			PersistOwnSettings();
		}

		/// <summary>
		/// Writes our own settings file, which is where every answer lives. Mirrors what the settings window
		/// does implicitly on close, and gives up quietly while a save is in flight.
		/// </summary>
		private static void PersistOwnSettings()
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || !YaOptGlobal.IsInMainThread || Scribe.mode != LoadSaveMode.Inactive)
				return;

			try
			{
				settings.Write();
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("Could not save YaOpt settings: " + ex.GetType().Name);
			}
		}

		private static bool ApplyChoice(DuplicateCapability cap, DuplicateOwner choice)
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || cap == null)
				return false;

			// The parallel rule outranks a "let us run" answer. Their implementation is written for its own
			// concurrency and ours is not, so while their workers tick our targets the capability has to stay
			// on their side; the answer is refused instead of stored, and the row stays unanswered.
			if (choice == DuplicateOwner.Self && GppParallel.Blocks(cap.ParallelAxis))
			{
				RejectSelfWhileParallel(cap);
				return false;
			}

			// "Later" is undecided: store nothing, change no switch, count no applied choice, and do not
			// trigger a re-patch. It returns false so ApplyChoices does not treat it as settled.
			if (choice == DuplicateOwner.Contested)
			{
				settings.SetDuplicateChoice(cap.Name, choice);
				ParallelHeld.Remove(cap.Name);
				Reasserts.Remove(cap.Name);
				Stopped.Remove(cap.Name);
				ParallelDefaults.Remove(cap.Name);
				SetNote(cap, null);
				return false;
			}

			settings.SetDuplicateChoice(cap.Name, choice);
			ParallelHeld.Remove(cap.Name);

			if (choice == DuplicateOwner.Self)
			{
				Reasserts.Remove(cap.Name);
				Stopped.Remove(cap.Name);
				ParallelDefaults.Remove(cap.Name);
				ClearOwnConflict(cap);

				var option = settings.FindOption(cap.SelfSettingId);
				if (option != null && !option.IsLockedOff)
					option.Enabled = true;

				WriteForeignOff(cap, out var wrote);
				if (wrote)
					RequestRecheck();
			}
			else if (choice == DuplicateOwner.Foreign)
			{
				// Switching sides drops every trace of the "we run" bookkeeping, so a later change of
				// mind starts from zero instead of inheriting a spent reassert budget.
				Reasserts.Remove(cap.Name);
				Stopped.Remove(cap.Name);
				ParallelDefaults.Remove(cap.Name);
				ApplyForeign(cap);
			}
			else
			{
				Reasserts.Remove(cap.Name);
				Stopped.Remove(cap.Name);
				ParallelDefaults.Remove(cap.Name);
				SetNote(cap, null);
			}

			return true;
		}

		/// <summary>
		/// Refuses our side while the foreign parallel ticks are running: the answer is not stored, our
		/// option stays on their side, and the row keeps asking until the parallel switch is turned off.
		/// </summary>
		private static void RejectSelfWhileParallel(DuplicateCapability cap)
		{
			ApplyParallelDefault(cap);
			SetNote(cap, "YaOpt.Setting.Note.ParallelMustYield".Translate(GppToggle.GppModName,
				GppParallel.Describe()));

			if (!ParallelHeld.Add(cap.Name))
				return;

			YaOptMod.Warning("Refused our side for " + cap.Name + ": " + GppToggle.GppModName +
				" runs parallel ticks (" + GppParallel.Describe() + "). Turn their parallel options off first; " +
				"our caches are written for the serial tick and would be reached from worker threads.");
		}

		/// <summary>
		/// Turns the foreign parallel axes off on the player's behalf, then re-runs the conflict check so the
		/// capabilities that were blocked by them can go back to our side.
		/// </summary>
		internal static bool DisableForeignParallel()
		{
			if (YaOptGlobal.IsMultiplayer)
				return false;

			if (!GppParallel.TryDisable(Gpp, out var anyWasOn))
				return false;

			// Clear the held markers; the next menu scan recomputes the clickable set now that the
			// workers are off, so held rows are not re-added to the queue here.
			var caps = ForeignDuplicateRegistry.Capabilities;
			for (var i = 0; i < caps.Length; i++)
			{
				var cap = caps[i];
				if (cap.ParallelAxis == GppParallelAxis.None)
					continue;
				ParallelHeld.Remove(cap.Name);
			}

			_pendingPersist = true;
			_persistFor = "YaOpt.Message.ParallelOff".Translate(GppToggle.GppModName).ToString();
			_pendingPatch = true;
			return anyWasOn;
		}

		/// <summary>
		/// Per-frame entry point while a colony runs. Flushes deferred work and keeps the survival check
		/// alive; it never opens the question window.
		/// </summary>
		/// <remarks>
		/// Asking while a colony runs would be a half-fix presented as a fix: the foreign switches are read
		/// when their patches install, so a write here only dismantles a station that is already attached,
		/// and it has to race that mod's own recheck. The question belongs on the main menu
		/// (<see cref="TickMenu"/>), where the answer reaches the next launch's install gate.
		/// </remarks>
		internal static void Tick()
		{
			if (!SafeForSettings)
				return;

			FlushPending();
			RunPendingRechecks();
			SurvivalCheck();
		}

		/// <summary>
		/// Per-frame entry point on the main menu: the only moment after mods installed and before a save
		/// loads, and therefore the only place where a written switch changes what actually installs.
		/// </summary>
		/// <remarks>
		/// The patch pass at startup can run before the foreign settings object exists, so the queue it
		/// leaves behind can be empty even though rows are waiting. The table is therefore scanned here
		/// instead - once per launch, and the scan is only reachable when its result could matter.
		/// </remarks>
		internal static void TickMenu()
		{
			if (!SafeForMenu)
				return;

			FlushPending();

			if (_menuScanDone)
				return;

			// No foreign mod, no question: absence is final for the session, so stop here instead of
			// re-testing the same answer on every menu frame.
			if (!YaOptGlobal.HasMod(GppToggle.GppModId))
			{
				_menuScanDone = true;
				return;
			}

			// Their settings object is not published yet; the next frame tries again instead of burning
			// the one scan this session gets.
			var settings = YaOptGlobal.Settings;
			if (settings == null || !Gpp.IsPresent)
				return;

			// Still applies saved choices and defaults, but no longer queues rows itself.
			ResolveInPatchPass();

			var clickable = CollectClickableRows();
			var sig = ComputePromptSignature();

			if (clickable.Count > 0 && sig != null
				&& !string.Equals(sig, settings.DuplicatePromptSignature, StringComparison.Ordinal))
			{
				LogPromptChange(sig, clickable);
				PendingPrompts.Clear();
				PendingPrompts.AddRange(clickable);
				ShowPrompt();
			}

			// Also set when the scan produced no row at all, so an empty table does not re-scan every menu
			// frame for the rest of the session.
			_menuScanDone = true;
		}

		/// <summary>
		/// Consumes the deferred foreign-settings write and the re-patch. Both entry points call it behind
		/// their own state guard: <see cref="SafeForSettings"/> in game, <see cref="SafeForMenu"/> here.
		/// </summary>
		private static void FlushPending()
		{
			if (_pendingPersist)
			{
				_pendingPersist = false;
				var target = _persistFor;
				_persistFor = null;
				if (Gpp.TryPersist())
				{
					if (!string.IsNullOrEmpty(target))
						Messages.Message(target, MessageTypeDefOf.TaskCompletion, false);
				}
				else
				{
					Messages.Message("YaOpt.Message.WriteFailed".Translate(GppToggle.GppModName),
						MessageTypeDefOf.NegativeEvent, false);
				}
			}

			if (_pendingPatch)
			{
				_pendingPatch = false;
				try
				{
					Patcher.TryPatch(true, false);
				}
				catch (Exception ex)
				{
					YaOptMod.Warning("Re-patching after a duplicate-choice change failed: " + ex);
				}
			}
		}

		/// <summary>
		/// Tick counter that also works on the main menu. <c>Find.TickManager</c> resolves through the
		/// current map, so reading it outside a loaded game throws instead of returning null.
		/// </summary>
		private static int NowTicks()
		{
			try
			{
				var manager = Find.TickManager;
				return manager?.TicksGame ?? 0;
			}
			catch (NullReferenceException)
			{
				return 0;
			}
		}

		/// <summary>
		/// Opens the post-write re-check: the detectors are re-run a bounded number of times so a ban that
		/// was only restating "their patch is attached" is lifted once they detach it.
		/// </summary>
		private static void RequestRecheck()
		{
			_recheckAttemptsLeft = RecheckAttempts;
			_recheckGapLeft = 0;
		}

		/// <summary>
		/// Re-runs the detectors a few times after a write and re-patches when one of them flipped. Counts
		/// its own calls, so it needs no clock and no tick manager; outside the window this is one comparison.
		/// </summary>
		private static void RunPendingRechecks()
		{
			if (_recheckAttemptsLeft <= 0)
				return;

			if (_recheckGapLeft > 0)
			{
				_recheckGapLeft--;
				return;
			}

			_recheckAttemptsLeft--;
			_recheckGapLeft = RecheckGap;
			try
			{
				Patcher.RefreshSettingsCompatibility();
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("Re-checking after a compatibility write failed: " + ex);
			}
		}

		/// <summary>
		/// True when the reassert cap stopped us; the settings row shows this instead of pretending the
		/// conflict resolution still holds.
		/// </summary>
		internal static bool IsStopped(DuplicateCapability cap)
		{
			return cap != null && Stopped.Contains(cap.Name);
		}

		internal static int ReassertCount(DuplicateCapability cap)
		{
			if (cap == null)
				return 0;
			return Reasserts.TryGetValue(cap.Name, out var count) ? count : 0;
		}

		/// <summary>Whether the player already answered this capability, in any session.</summary>
		internal static bool HasDecision(string capability)
		{
			var settings = YaOptGlobal.Settings;
			return settings != null && settings.GetDuplicateChoice(capability).HasValue;
		}

		/// <summary>
		/// Forgets the answers for every capability whose own option belongs to <paramref name="category"/>.
		/// Called when the player resets that settings tab, so the questions come back instead of staying
		/// answered by a choice nobody remembers making.
		/// </summary>
		internal static void ForgetChoicesFor(OptimizationCategory category)
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null)
				return;

			var caps = ForeignDuplicateRegistry.Capabilities;
			for (var i = 0; i < caps.Length; i++)
			{
				var cap = caps[i];
				var option = settings.FindOption(cap.SelfSettingId);
				if (option == null || (option.Category & category) <= 0)
					continue;

				settings.ClearDuplicateChoice(cap.Name);
				Reasserts.Remove(cap.Name);
				Stopped.Remove(cap.Name);
				ParallelDefaults.Remove(cap.Name);
				ParallelHeld.Remove(cap.Name);
				SetNote(cap, null);
			}

			// Resetting answers also invalidates the stored prompt signature, so the next menu scan
			// prompts over the fresh clickable set instead of comparing against a stale snapshot.
			settings.ClearDuplicatePromptSignature();

			YaOptGlobal.InvalidateMarkers();
		}

		/// <summary>
		/// Opens one window listing every capability that is still waiting for an answer.
		/// </summary>
		/// <remarks>
		/// Asked one row at a time this used to interrupt the player once per capability, and each answer
		/// triggered its own re-patch. The window now takes the whole queue and returns every answer in one
		/// call, so a save with eight shared features costs one dialog and one patch pass.
		/// </remarks>
		private static void ShowPrompt()
		{
			if (YaOptGlobal.Settings == null)
			{
				PendingPrompts.Clear();
				return;
			}

			// The queue was filled by CollectClickableRows, which already excluded answered, locked and
			// parallel-held rows; no second ownership filter belongs here.
			var rows = new List<DuplicateCapability>(PendingPrompts.Count);
			for (var i = 0; i < PendingPrompts.Count; i++)
			{
				var cap = PendingPrompts[i];
				if (cap != null && !rows.Contains(cap))
					rows.Add(cap);
			}

			PendingPrompts.Clear();
			if (rows.Count == 0)
				return;

			Find.WindowStack.Add(new DuplicateChoiceDialog(rows));
		}

		private static void Apply(DuplicateCapability cap, DuplicateOwner choice)
		{
			switch (choice)
			{
				case DuplicateOwner.Foreign:
					ApplyForeign(cap);
					break;
				case DuplicateOwner.Self:
					ClearOwnConflict(cap);
					ReassertOurSide(cap);
					WriteForeignOff(cap, out var wrote);
					if (wrote)
						RequestRecheck();
					break;
			}
		}

		/// <summary>
		/// Puts our option back on when the only reason it was off is a default this resolver applied.
		/// </summary>
		/// <remarks>
		/// Without this, a capability the conflict or the parallel rule lowered would stay off after the
		/// reason disappeared: the saved answer keeps saying "let us run" while the option it names is
		/// disabled, which is exactly the contradictory state this pass exists to prevent.
		/// </remarks>
		private static void ReassertOurSide(DuplicateCapability cap)
		{
			if (string.IsNullOrEmpty(cap.SelfSettingId))
				return;

			var settings = YaOptGlobal.Settings;
			if (settings == null || !settings.IsPatchConflictDefaulted(cap.SelfSettingId))
				return;

			var option = settings.FindOption(cap.SelfSettingId);
			if (option == null || option.IsLockedOff)
				return;

			option.Enabled = true;
		}

		/// <summary>
		/// Lowers our own default through the existing conflict path: the row keeps a marker and a reason,
		/// the checkbox stays usable, and the recorded id keeps a later manual enable from being undone.
		/// </summary>
		private static void ApplyForeign(DuplicateCapability cap)
		{
			if (string.IsNullOrEmpty(cap.SelfSettingId))
				return;
			CompatibilityDefines.PatchConflict(cap.SelfSettingId, ConflictReason(cap));
		}

		/// <summary>
		/// E3 default: the foreign side keeps a capability because its parallel workers are running.
		/// </summary>
		private static void ApplyParallelDefault(DuplicateCapability cap)
		{
			if (string.IsNullOrEmpty(cap.SelfSettingId))
				return;

			CompatibilityDefines.PatchConflict(cap.SelfSettingId,
				"YaOpt.Setting.Note.Parallel".Translate(GppToggle.GppModName, GppParallel.Describe()));
			ParallelDefaults.Add(cap.Name);
		}

		/// <summary>
		/// Undoes <see cref="ApplyParallelDefault"/> once the parallel axes are off again.
		/// </summary>
		private static void ReleaseParallelDefault(DuplicateCapability cap)
		{
			if (!ParallelDefaults.Remove(cap.Name))
				return;

			var settings = YaOptGlobal.Settings;
			if (settings == null)
				return;

			CompatibilityDefines.ClearPatchConflict(cap.SelfSettingId);
			settings.ClearPatchConflictDefault(cap.SelfSettingId);

			var option = settings.FindOption(cap.SelfSettingId);
			if (option != null && !option.IsLockedOff)
				option.Enabled = true;

			SetNote(cap, null);
			YaOptGlobal.InvalidateMarkers();
		}

		/// <summary>
		/// The player asked for our side, but the foreign parallel ticks are running: the answer is put on
		/// hold, our option stays off, and the row keeps showing why until their parallel switch is off.
		/// </summary>
		private static void HoldForParallel(DuplicateCapability cap)
		{
			SetNote(cap, "YaOpt.Setting.Note.ParallelHeld".Translate(GppToggle.GppModName,
				GppParallel.Describe()));

			if (ParallelHeld.Add(cap.Name))
			{
				YaOptMod.Warning("Held " + cap.Name + " on the foreign side: " + GppToggle.GppModName +
					" runs parallel ticks (" + GppParallel.Describe() + ") and our implementation is not " +
					"written for concurrent access.");
			}
		}

		/// <summary>
		/// Makes a runtime takeover visible: the capability is registered, so the fact that the other mod
		/// strips our patch from that method cannot stay a registry comment.
		/// </summary>
		private static void ReportTakenOver(DuplicateCapability cap)
		{
			var fields = cap.ForeignFields;
			if (fields == null || fields.Length == 0)
				return;
			if (!AnyForeignOn(cap))
			{
				SetNote(cap, null);
				return;
			}

			var fieldLabel = FieldList(cap);
			SetNote(cap, "YaOpt.Setting.Note.TakenOver".Translate(GppToggle.GppModName, fieldLabel));
			if (TakenOverLogged.Add(cap.Name))
			{
				YaOptMod.Warning("Our patch for " + cap.Name + " is stripped at runtime by " +
					GppToggle.GppModName + " (" + fieldLabel + "); " + cap.SelfSettingId +
					" therefore does not apply to " + cap.Target + ".");
			}
		}

		/// <summary>
		/// States, in the option's own row, that the counterpart's presence is what locks this capability.
		/// </summary>
		private static void ReportLocked(DuplicateCapability cap)
		{
			var option = YaOptGlobal.Settings?.FindOption(cap.SelfSettingId);
			var note = option != null && option.IsLockedOff
				? "YaOpt.Setting.Note.LockedPair".Translate(GppToggle.GppModName, cap.Target).ToString()
				: null;
			SetNote(cap, note);
		}

		private static void ClearOwnConflict(DuplicateCapability cap)
		{
			if (string.IsNullOrEmpty(cap.SelfSettingId))
				return;
			CompatibilityDefines.ClearPatchConflict(cap.SelfSettingId);
		}

		/// <summary>
		/// Writes the foreign switch off, honouring the reassert cap. Returns false when the switch could
		/// not be written, in which case the capability stays contested.
		/// </summary>
		/// <remarks>
		/// A <see cref="DuplicateCapability.RetireForeign"/> row writes its whole field even though that
		/// field is not surgical: every layer behind it is unwanted there, which is why the write is the
		/// row's purpose rather than a side effect on an unrelated feature.
		/// </remarks>
		private static bool WriteForeignOff(DuplicateCapability cap, out bool wrote)
		{
			wrote = false;
			var fields = cap.ForeignFields;
			if ((!cap.Surgical && !cap.RetireForeign) || fields == null || fields.Length == 0)
				return false;

			// Their settings file is per machine; writing it from one client of a multiplayer session
			// would change nobody else's behaviour and only desync the local UI.
			if (YaOptGlobal.IsMultiplayer)
				return false;

			// A multi-field capability counts as on while any of its switches is on; every listed field
			// is written off together.
			var anyOn = false;
			for (var i = 0; i < fields.Length; i++)
			{
				if (!Gpp.TryReadOn(fields[i], out var on))
					return false;
				if (on)
					anyOn = true;
			}
			if (!anyOn)
				return true;

			var fieldLabel = FieldList(cap);
			Reasserts.TryGetValue(cap.Name, out var count);
			count++;

			if (count > MaxReassert)
			{
				if (Stopped.Add(cap.Name))
				{
					YaOptMod.Warning(GppToggle.GppModName + " re-enabled " + fieldLabel + " after " +
						MaxReassert + " reasserts; leaving " + cap.Name + " contested.");
					SetNote(cap, "YaOpt.Setting.Arbitration.Stopped".Translate(GppToggle.GppModName, MaxReassert));
				}
				return false;
			}

			for (var i = 0; i < fields.Length; i++)
			{
				if (!Gpp.TrySetOff(fields[i]))
					return false;
			}

			Reasserts[cap.Name] = count;
			wrote = true;
			if (count >= 2)
			{
				YaOptMod.Warning(GppToggle.GppModName + " re-enabled " + fieldLabel +
					"; reasserted our choice for " + cap.Name + " (attempt " + count + " of " + MaxReassert + ").");
			}

			Stopped.Remove(cap.Name);
			SetNote(cap, null);
			_pendingPersist = true;
			_persistFor = "YaOpt.Message.ForeignOff".Translate(GppToggle.GppModName, fieldLabel)
				.ToString();
			return true;
		}

		/// <summary>Joins the row's foreign fields for a log or note; empty when the row has no field.</summary>
		private static string FieldList(DuplicateCapability cap)
		{
			var fields = cap.ForeignFields;
			if (fields == null || fields.Length == 0)
				return string.Empty;
			return string.Join(", ", fields);
		}

		/// <summary>True while any listed foreign switch reads on for this capability.</summary>
		private static bool AnyForeignOn(DuplicateCapability cap)
		{
			var fields = cap.ForeignFields;
			if (fields == null || fields.Length == 0)
				return false;
			for (var i = 0; i < fields.Length; i++)
			{
				if (Gpp.TryReadOn(fields[i], out var on) && on)
					return true;
			}
			return false;
		}

		/// <summary>
		/// Checks, a few hundred ticks into play, whether the patches our own table says are running are
		/// still attached. GPP keeps re-stripping its takeover targets every 250 ticks, so a row that says
		/// "enabled" while nothing of ours is attached has to become visible.
		/// </summary>
		/// <remarks>
		/// The targets are recorded once, from the patch pass, by asking Harmony which of our patch classes
		/// own which method. That beats hardcoding a method name per row: the identity is whatever Harmony
		/// actually installed, including transpilers on compiler-generated lambdas that no name can reach.
		/// </remarks>
		private static void SurvivalCheck()
		{
			var now = NowTicks();
			if (_survivalCheckedAt < 0)
			{
				_survivalCheckedAt = now + SurvivalFirstTick;
				return;
			}
			if (now < _survivalCheckedAt)
				return;
			_survivalCheckedAt = now + SurvivalInterval;

			if (!Gpp.IsPresent)
				return;

			var settings = YaOptGlobal.Settings;
			if (settings == null)
				return;

			var caps = ForeignDuplicateRegistry.Capabilities;
			for (var i = 0; i < caps.Length; i++)
			{
				var cap = caps[i];
				if (string.IsNullOrEmpty(cap.SelfSettingId))
					continue;

				var option = settings.FindOption(cap.SelfSettingId);
				if (option == null || !option.Applied || option.IsLockedOff)
					continue;

				var owned = TargetsOf(cap);
				if (owned == null || owned.Count == 0)
					continue;

				var lost = false;
				for (var j = 0; j < owned.Count; j++)
				{
					if (!StillOurs(owned[j]))
					{
						lost = true;
						break;
					}
				}

				var reason = lost
					? "YaOpt.Setting.Note.PatchGone".Translate(GppToggle.GppModName).ToString()
					: string.Empty;
				if (option.RuntimeSkipReason != reason)
					option.RuntimeSkipReason = reason;
			}
		}

		/// <summary>
		/// Records, once per session, which methods each registered capability's patch classes own.
		/// </summary>
		private static void SnapshotTargets()
		{
			if (_snapshotTaken)
				return;
			_snapshotTaken = true;

			var caps = ForeignDuplicateRegistry.Capabilities;
			try
			{
				var ours = new HashSet<string>(StringComparer.Ordinal);
				if (YaOptMod.Instance?.Harmony != null)
					ours.Add(YaOptMod.Instance.Harmony.Id);
				if (YaOptMod.Instance?.EarlyHarmony != null)
					ours.Add(YaOptMod.Instance.EarlyHarmony.Id);

				foreach (var method in Harmony.GetAllPatchedMethods())
				{
					var info = Harmony.GetPatchInfo(method);
					if (info == null)
						continue;

					for (var i = 0; i < caps.Length; i++)
					{
						var cap = caps[i];
						var className = PatchClassName(cap);
						if (className == null)
							continue;
						if (!OwnsClass(info, className, ours))
							continue;

						if (!Targets.TryGetValue(cap.Name, out var list))
						{
							list = new List<MethodBase>(2);
							Targets[cap.Name] = list;
						}
						if (!list.Contains(method))
							list.Add(method);
					}
				}
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("Could not snapshot patched targets for the survival check: " +
					ex.GetType().Name);
			}
		}

		private static bool OwnsClass(HarmonyLib.Patches info, string className, HashSet<string> ours)
		{
			if (info.Owners == null)
				return false;
			var anyOurs = false;
			foreach (var owner in info.Owners)
			{
				if (ours.Contains(owner))
				{
					anyOurs = true;
					break;
				}
			}
			if (!anyOurs)
				return false;

			if (Matches(info.Transpilers, className, ours)
				|| Matches(info.Prefixes, className, ours)
				|| Matches(info.Postfixes, className, ours))
				return true;
			return false;
		}

		private static bool Matches(IEnumerable<Patch> patches, string className, HashSet<string> ours)
		{
			if (patches == null)
				return false;
			foreach (var patch in patches)
			{
				if (patch?.PatchMethod?.DeclaringType == null)
					continue;
				if (!ours.Contains(patch.owner))
					continue;
				if (patch.PatchMethod.DeclaringType.Name == className)
					return true;
			}
			return false;
		}

		/// <summary>
		/// The patch class name a registry row names, e.g. <c>Patches/Verse_Thing_DoTick_TickDue.Transpiler</c>
		/// answers <c>Verse_Thing_DoTick_TickDue</c>. A multi-target row names its primary class first.
		/// </summary>
		private static string PatchClassName(DuplicateCapability cap)
		{
			var patch = cap.SelfPatch;
			if (string.IsNullOrEmpty(patch))
				return null;

			var plus = patch.IndexOf(" + ", StringComparison.Ordinal);
			if (plus > 0)
				patch = patch.Substring(0, plus);
			var slash = patch.LastIndexOf('/');
			if (slash >= 0)
				patch = patch.Substring(slash + 1);
			var dot = patch.IndexOf('.');
			if (dot > 0)
				patch = patch.Substring(0, dot);
			return patch.Length == 0 ? null : patch;
		}

		private static List<MethodBase> TargetsOf(DuplicateCapability cap)
		{
			return Targets.TryGetValue(cap.Name, out var list) ? list : null;
		}

		/// <summary>
		/// True while Harmony still lists one of our ids among the method's patch owners.
		/// </summary>
		private static bool StillOurs(MethodBase method)
		{
			var info = Harmony.GetPatchInfo(method);
			if (info?.Owners == null)
				return false;
			var harmonyId = YaOptMod.Instance?.Harmony?.Id;
			if (harmonyId != null && info.Owners.Contains(harmonyId))
				return true;
			var earlyId = YaOptMod.Instance?.EarlyHarmony?.Id;
			return earlyId != null && info.Owners.Contains(earlyId);
		}

		private static void SetNote(DuplicateCapability cap, string note)
		{
			var option = YaOptGlobal.Settings?.FindOption(cap.SelfSettingId);
			if (option != null && option.ArbitrationNote != note)
			{
				option.ArbitrationNote = note ?? string.Empty;
				YaOptGlobal.InvalidateMarkers();
			}
		}

		private static bool BothOn(DuplicateCapability cap)
		{
			if (!AnyForeignOn(cap))
				return false;
			if (string.IsNullOrEmpty(cap.SelfSettingId))
				return false;
			return SelfCanWin(cap);
		}

		/// <summary>
		/// True when answering "ours" can actually put our option in force. An option that is enabled
		/// already qualifies; so does one that is off only because a foreign patch is attached, since
		/// taking our side writes that switch off and the detector lifts the ban on its next pass. This
		/// is the difference between a row the player can answer and a row that silently belongs to the
		/// other mod.
		/// </summary>
		private static bool SelfCanWin(DuplicateCapability cap)
		{
			var option = YaOptGlobal.Settings?.FindOption(cap.SelfSettingId);
			if (option == null)
				return false;
			if (option.Enabled)
				return true;
			if (!cap.Surgical && !cap.RetireForeign)
				return false;
			if (CompatibilityDefines.IsForeignConflictBan(cap.SelfSettingId))
				return true;

			// A default lowered by the ordinary patch-conflict path is not a lock either: the answer
			// clears that marker and turns the option back on, which is exactly the state the row then
			// reports.
			return YaOptGlobal.Settings.IsPatchConflictDefaulted(cap.SelfSettingId);
		}

		private static bool IsArbitrable(DuplicateCapability cap)
		{
			return !cap.ReportOnly && cap.Relation == DuplicateRelation.Duplicate;
		}

		/// <summary>
		/// The single source of truth for whether a row can be answered in the window. The dialog's
		/// clickable flag is derived from the same set, so the two never disagree.
		/// </summary>
		private static bool IsClickable(DuplicateCapability cap)
		{
			if (YaOptGlobal.IsMultiplayer)
				return false;
			if (cap.Relation == DuplicateRelation.TakenOver)
				return false;
			if (cap.LockedByCounterpart)
				return false;
			if (!IsArbitrable(cap))
				return false;
			if (GppParallel.Blocks(cap.ParallelAxis))
				return false;

			var settings = YaOptGlobal.Settings;
			if (settings == null)
				return false;
			if (settings.GetDuplicateChoice(cap.Name).HasValue)
				return false;

			// A retirement row has no our-side option, so its trigger is the foreign switch still on;
			// every other row needs both sides running.
			return cap.RetireForeign ? AnyForeignOn(cap) : BothOn(cap);
		}

		/// <summary>Every registry row that can be answered right now, in registry order.</summary>
		private static List<DuplicateCapability> CollectClickableRows()
		{
			var list = new List<DuplicateCapability>();
			var caps = ForeignDuplicateRegistry.Capabilities;
			for (var i = 0; i < caps.Length; i++)
			{
				if (IsClickable(caps[i]))
					list.Add(caps[i]);
			}
			return list;
		}

		/// <summary>
		/// Stable snapshot of the table's prompt-relevant state, one segment per row in registry order:
		/// <c>name|clickable|field bits|blocked|self option on</c>, joined by <c>;</c>, with a row-count
		/// prefix. ASCII digits and the registry name only; no culture-sensitive formatting.
		/// Returns null when the snapshot cannot be computed (no settings, or the foreign mod absent).
		/// </summary>
		private static string ComputePromptSignature()
		{
			var settings = YaOptGlobal.Settings;
			if (!Gpp.IsPresent || settings == null)
				return null;

			var caps = ForeignDuplicateRegistry.Capabilities;
			var sb = new StringBuilder();
			sb.Append(caps.Length).Append(';');

			for (var i = 0; i < caps.Length; i++)
			{
				var cap = caps[i];
				var clickable = IsClickable(cap) ? 1 : 0;
				var blocked = GppParallel.Blocks(cap.ParallelAxis) ? 1 : 0;
				var option = settings.FindOption(cap.SelfSettingId);
				var selfOn = option != null && option.Enabled ? 1 : 0;

				var fields = cap.ForeignFields;
				var fieldBits = new StringBuilder();
				if (fields != null)
				{
					for (var f = 0; f < fields.Length; f++)
					{
						if (f > 0)
							fieldBits.Append(',');
						fieldBits.Append(Gpp.TryReadOn(fields[f], out var on) && on ? 1 : 0);
					}
				}

				if (i > 0)
					sb.Append(';');
				sb.Append(cap.Name).Append('|').Append(clickable).Append('|')
					.Append(fieldBits).Append('|').Append(blocked).Append('|').Append(selfOn);
			}

			return sb.ToString();
		}

		/// <summary>
		/// Logs what changed between the stored signature and the live one before the prompt opens.
		/// Covers added/removed clickable rows and field, parallel-axis and option flips.
		/// </summary>
		private static void LogPromptChange(string newSignature, List<DuplicateCapability> clickable)
		{
			var settings = YaOptGlobal.Settings;
			var oldSignature = settings != null ? settings.DuplicatePromptSignature : null;

			YaOptMod.Log("clickable set changed, prompting again: stored signature "
				+ SignatureSummary(oldSignature) + ", live signature " + SignatureSummary(newSignature)
				+ ", " + clickable.Count + " clickable row(s).");

			var oldSegments = ParseSignature(oldSignature);
			var currentClickable = new HashSet<string>(StringComparer.Ordinal);
			for (var i = 0; i < clickable.Count; i++)
				currentClickable.Add(clickable[i].Name);

			var added = new List<string>();
			var removed = new List<string>();
			var flips = new List<string>();

			var caps = ForeignDuplicateRegistry.Capabilities;
			for (var i = 0; i < caps.Length; i++)
			{
				var cap = caps[i];
				var old = oldSegments != null && oldSegments.TryGetValue(cap.Name, out var oldSeg)
					? oldSeg : null;
				var nowClickable = currentClickable.Contains(cap.Name);

				if (nowClickable && (old == null || old.Clickable == 0))
					added.Add(cap.Name);
				if (!nowClickable && old != null && old.Clickable == 1)
					removed.Add(cap.Name);

				if (old == null)
					continue;

				var blockedNow = GppParallel.Blocks(cap.ParallelAxis) ? 1 : 0;
				var option = settings?.FindOption(cap.SelfSettingId);
				var selfOnNow = option != null && option.Enabled ? 1 : 0;
				var fields = cap.ForeignFields;
				var fieldBitsNow = FieldBits(cap, fields);

				if (old.Blocked != blockedNow)
					flips.Add(cap.Name + " parallel-axis " + old.Blocked + "->" + blockedNow);
				if (old.SelfOn != selfOnNow)
					flips.Add(cap.Name + " our option " + old.SelfOn + "->" + selfOnNow);
				if (old.Fields != fieldBitsNow)
					flips.Add(cap.Name + " foreign fields " + old.Fields + "->" + fieldBitsNow);
			}

			if (added.Count > 0)
				YaOptMod.Log("New clickable rows: " + string.Join(", ", added));
			if (removed.Count > 0)
				YaOptMod.Log("Clickable rows no longer pending: " + string.Join(", ", removed));
			if (flips.Count > 0)
				YaOptMod.Log("State flips: " + string.Join("; ", flips));
		}

		private static string SignatureSummary(string signature)
		{
			if (string.IsNullOrEmpty(signature))
				return "(none)";
			var prefixEnd = signature.IndexOf(';');
			var prefix = prefixEnd < 0 ? signature : signature.Substring(0, prefixEnd);
			return prefix + " (" + signature.Length + " chars)";
		}

		private static Dictionary<string, SignatureSegment> ParseSignature(string signature)
		{
			if (string.IsNullOrEmpty(signature))
				return null;
			var result = new Dictionary<string, SignatureSegment>(StringComparer.Ordinal);
			var segments = signature.Split(';');
			for (var i = 1; i < segments.Length; i++)
			{
				var parts = segments[i].Split('|');
				if (parts.Length < 5)
					continue;
				result[parts[0]] = new SignatureSegment
				{
					Clickable = ParseBit(parts[1]),
					Fields = parts[2],
					Blocked = ParseBit(parts[3]),
					SelfOn = ParseBit(parts[4])
				};
			}
			return result;
		}

		private static int ParseBit(string value)
		{
			return value == "1" ? 1 : 0;
		}

		private static string FieldBits(DuplicateCapability cap, string[] fields)
		{
			if (fields == null || fields.Length == 0)
				return string.Empty;
			var sb = new StringBuilder();
			for (var f = 0; f < fields.Length; f++)
			{
				if (f > 0)
					sb.Append(',');
				sb.Append(Gpp.TryReadOn(fields[f], out var on) && on ? 1 : 0);
			}
			return sb.ToString();
		}

		private sealed class SignatureSegment
		{
			internal int Clickable;
			internal string Fields;
			internal int Blocked;
			internal int SelfOn;
		}

		private static string ConflictReason(DuplicateCapability cap)
		{
			return GppToggle.GppModName + " (" + FieldList(cap) + ")";
		}

		private static bool SafeForSettings
		{
			get
			{
				return YaOptGlobal.IsInMainThread
					&& Scribe.mode == LoadSaveMode.Inactive
					&& Current.ProgramState == ProgramState.Playing;
			}
		}

		/// <summary>
		/// The question window's home state: past mod install, before any save loads. Everything written
		/// here is read by the next launch's install gates, which is the whole point of asking here.
		/// </summary>
		private static bool SafeForMenu
		{
			get
			{
				return YaOptGlobal.IsInMainThread
					&& Scribe.mode == LoadSaveMode.Inactive
					&& Current.ProgramState != ProgramState.Playing
					&& !LongEventHandler.AnyEventNowOrWaiting
					&& Find.WindowStack != null;
			}
		}
	}

	/// <summary>One row of the summary window: a capability and the owner the player picked for it.</summary>
	internal struct DuplicateChoice
	{
		internal DuplicateCapability Capability;

		internal DuplicateOwner Owner;
	}
}
