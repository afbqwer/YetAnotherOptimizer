using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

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
	/// "let us run" cannot be carried out while that parallel axis is on - it is held with a note, instead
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
		/// A gap this long between two draws means the page was closed and opened again. Frames come far
		/// faster than this, so the pass runs once per open instead of repeating while the page sits there.
		/// </summary>
		private const float PageOpenGap = 0.5f;

		private static readonly GppToggle Gpp = new GppToggle();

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

		/// <summary>
		/// Every capability still waiting for an answer. The window asks about all of them at once, so the
		/// queue is drained on the first pass rather than one item per dialog.
		/// </summary>
		private static readonly List<DuplicateCapability> PendingPrompts =
			new List<DuplicateCapability>(8);

		/// <summary>Methods each registered self setting's patch classes were attached to, as of the first patch pass.</summary>
		private static readonly Dictionary<string, List<MethodBase>> Targets =
			new Dictionary<string, List<MethodBase>>(16, StringComparer.Ordinal);

		private static bool _snapshotTaken;

		private static bool _earlyResolved;

		/// <summary>
		/// True once the main-menu pass has scanned the table this session. Sixteen rows plus the Harmony
		/// target snapshot is a visible cost, so the scan must not repeat on every menu frame.
		/// </summary>
		private static bool _menuScanDone;

		/// <summary>
		/// Set by the settings page's "recheck" button: open the window on the next menu frame even when the
		/// table has nothing waiting, so the player can read who runs what without forcing a conflict.
		/// </summary>
		private static bool _forcePrompt;

		private static bool _pendingPersist;

		private static string _persistFor;

		private static float _lastPageDrawAt = -1f;

		private static int SelfSideCount(DuplicateCapability cap)
		{
			return 1 + (cap.ExtraSelfSides == null ? 0 : cap.ExtraSelfSides.Length);
		}

		private static string SelfSettingIdAt(DuplicateCapability cap, int side)
		{
			return side == 0 ? cap.SelfSettingId : cap.ExtraSelfSides[side - 1].SettingId;
		}

		private static string SelfPatchAt(DuplicateCapability cap, int side)
		{
			return side == 0 ? cap.SelfPatch : cap.ExtraSelfSides[side - 1].Patch;
		}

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
					// The early pass runs before the foreign mod installs, so it is the first place where a
					// switch the player changed outside our window shows up.
					if (!SavedChoiceHolds(cap, saved.Value))
					{
						ForgetStaleChoice(cap, saved.Value);
						continue;
					}

					// "Later" names no side to carry out; it only keeps the row out of the queue.
					if (saved.Value == DuplicateOwner.Contested)
						continue;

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

			GppParallel.Refresh(Gpp);

			var caps = ForeignDuplicateRegistry.Capabilities;
			for (var i = 0; i < caps.Length; i++)
			{
				var cap = caps[i];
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

				// A saved answer is only restored while the live switches still say what that answer
				// assumed. If the player changed the other mod's settings by hand, the old answer is not
				// ours to re-impose: drop it and let the window ask again.
				if (saved.HasValue && !SavedChoiceHolds(cap, saved.Value))
				{
					ForgetStaleChoice(cap, saved.Value);
					saved = null;
				}

				// A retirement row has no YaOpt side, so "both on" cannot describe it. Applying a saved
				// choice re-applies the write through Apply; the menu scan queues it while the switch is on.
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
		/// Applies every answer from the summary window in one go: one set of writes, one re-patch. This is
		/// the only path that enables our option or writes a foreign switch on the "we run" side, and the
		/// window's single answer entry point.
		/// </summary>
		/// <param name="choices">One entry per row the player could answer.</param>
		/// <param name="forcePersist">
		/// True when the window changed something outside these choices as well - the "do not show this
		/// again" switch. Without it that edit would wait for the next settings window close, i.e. until
		/// after the restart this window asks for.
		/// </param>
		internal static void ApplyChoices(List<DuplicateChoice> choices, bool forcePersist = false)
		{
			if (choices == null)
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

			if (applied == 0 && !sigChanged && !forcePersist)
				return;

			// Deliberately no re-patch here. This batch is answered on the main menu, where the patch table
			// has not been built for a colony yet: the pass that matters runs when the game actually starts
			// (Patcher.CheckAndRePatchOnLoadGame), so patching now would only be undone by it.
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

			// "Later" is a stored answer, not an applied one: it names no side, so nothing is written and no
			// re-patch is asked for. It is persisted like the other answers, which is what keeps the row out
			// of the automatic queue; the settings page's recheck button is how it gets revisited.
			if (choice == DuplicateOwner.Contested)
			{
				settings.SetDuplicateChoice(cap.Name, choice);
				ParallelHeld.Remove(cap.Name);
				ParallelDefaults.Remove(cap.Name);
				SetNote(cap, null);
				return false;
			}

			settings.SetDuplicateChoice(cap.Name, choice);
			ParallelHeld.Remove(cap.Name);

			if (choice == DuplicateOwner.Self)
			{
				ParallelDefaults.Remove(cap.Name);
				ClearOwnConflict(cap);

				var sideCount = SelfSideCount(cap);
				for (var side = 0; side < sideCount; side++)
				{
					var option = settings.FindOption(SelfSettingIdAt(cap, side));
					if (option != null && !option.IsLockedOff)
						option.Enabled = true;
				}

				WriteForeignOff(cap);

				// The write changes their field, not their patch table: until they detach the patch - at
				// the next launch, when their install gate reads the field - our options stay unavailable
				// and nothing of ours runs. Say so on the row instead of letting "our side" be a label for
				// patches that are not there.
				var held = false;
				for (var side = 0; side < sideCount; side++)
				{
					var option = settings.FindOption(SelfSettingIdAt(cap, side));
					if (option != null && !option.Enabled)
					{
						held = true;
						break;
					}
				}
				if (held)
				{
					SetNote(cap, "YaOpt.Setting.Note.RestartRequired".Translate());
					YaOptMod.Log("Our side for " + cap.Name + " is written but not in force yet: " +
						GppToggle.GppModName + " still has its patch attached until the next launch.");
				}
			}
			else if (choice == DuplicateOwner.Foreign)
			{
				// Switching sides drops every trace of the "we run" bookkeeping, so a later change of
				// mind starts from zero instead of inheriting a spent reassert budget.
				ParallelDefaults.Remove(cap.Name);
				ApplyForeign(cap);
			}
			else
			{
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

			// No re-patch: the pass that matters runs when the game actually starts, and their parallel
			// switches are already re-read by GppParallel.Refresh inside TryDisable.

			// The dialog closed itself on this answer, so let the next menu frame scan the table again:
			// every row that was blocked is answerable now and has to show up live instead of staying
			// where the stale snapshot left it.
			ResetMenuScan();
			return anyWasOn;
		}

		/// <summary>
		/// Allows the once-per-session menu scan to run again. Called when something outside the scan
		/// changes what it would have found: the parallel answer above, and re-enabling the dialog.
		/// </summary>
		internal static void ResetMenuScan()
		{
			_menuScanDone = false;
		}

		/// <summary>
		/// Re-arms the menu scan and asks it to open the window even when nothing is waiting. Called from the
		/// settings page, where the player wants to see the table rather than be asked to decide.
		/// </summary>
		internal static void RequestPrompt()
		{
			_menuScanDone = false;
			_forcePrompt = true;
		}

		/// <summary>
		/// Flushes a queued foreign settings write at the first safe moment. Called when a patch pass
		/// finishes, which is where a saved answer can be applied again while the game already runs.
		/// </summary>
		internal static void FlushPendingIfSafe()
		{
			if (!_pendingPersist)
				return;

			if (!SafeForSettings)
				return;

			FlushPending();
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
			// Two bools, before the six menu guards: after the one scan and with nothing queued there is
			// nothing left to do on any later menu frame.
			if (_menuScanDone && !_pendingPersist)
				return;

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

			// The player asked to stop being asked. ResolveInPatchPass above already carried out every
			// saved answer and default, so suppressing the window never changes who runs what - it only
			// removes the question. Re-enabling it in the settings window calls ResetMenuScan.
			if (settings.SuppressDuplicateDialog)
			{
				_menuScanDone = true;
				return;
			}

			var clickable = CollectClickableRows();
			var sig = ComputePromptSignature();
			// "Recheck" from the settings page asks for the window even when nothing is waiting: the table
			// still answers "who runs this row right now", which is the whole point of looking.
			var forced = _forcePrompt;
			_forcePrompt = false;
			var changed = sig != null
				&& !string.Equals(sig, settings.DuplicatePromptSignature, StringComparison.Ordinal);
			var opened = false;

			if (sig != null && ((clickable.Count > 0 && changed) || forced))
			{
				if (clickable.Count > 0)
					LogPromptChange(sig, clickable);
				PendingPrompts.Clear();
				PendingPrompts.AddRange(clickable);
				ShowPrompt(forced);
				opened = true;
			}

			// Also set when the scan produced no row at all, so an empty table does not re-scan every menu
			// frame for the rest of the session.
			_menuScanDone = true;

			// One line per launch. "The window did not open" is otherwise indistinguishable from "there is
			// nothing to ask", and the two need different answers.
			LogScanSummary(clickable.Count, changed, forced, opened);
		}

		/// <summary>
		/// Consumes the deferred foreign-settings write. Both entry points call it behind their own state
		/// guard: <see cref="SafeForSettings"/> in game, <see cref="SafeForMenu"/> here.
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
				var touches = false;
				var sideCount = SelfSideCount(cap);
				for (var side = 0; side < sideCount; side++)
				{
					var option = settings.FindOption(SelfSettingIdAt(cap, side));
					if (option != null && (option.Category & category) > 0)
					{
						touches = true;
						break;
					}
				}
				if (!touches)
					continue;

				settings.ClearDuplicateChoice(cap.Name);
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
		private static void ShowPrompt(bool allowEmpty = false)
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
			// Empty on purpose when the player asked for the window: the table still reports which side
			// runs each row, and the dialog reads an empty queue as "nothing to answer".
			if (rows.Count == 0 && !allowEmpty)
				return;

			if (Find.WindowStack.WindowOfType<DuplicateChoiceDialog>() != null)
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
					WriteForeignOff(cap);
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
			var settings = YaOptGlobal.Settings;
			if (settings == null)
				return;

			var sideCount = SelfSideCount(cap);
			for (var side = 0; side < sideCount; side++)
			{
				var settingId = SelfSettingIdAt(cap, side);
				if (string.IsNullOrEmpty(settingId) || !settings.IsPatchConflictDefaulted(settingId))
					continue;

				var option = settings.FindOption(settingId);
				if (option == null || option.IsLockedOff)
					continue;

				option.Enabled = true;
			}
		}

		/// <summary>
		/// Lowers our own default through the existing conflict path: the row keeps a marker and a reason,
		/// the checkbox stays usable, and the recorded id keeps a later manual enable from being undone.
		/// </summary>
		private static void ApplyForeign(DuplicateCapability cap)
		{
			var sideCount = SelfSideCount(cap);
			for (var side = 0; side < sideCount; side++)
			{
				var settingId = SelfSettingIdAt(cap, side);
				if (string.IsNullOrEmpty(settingId))
					continue;
				CompatibilityDefines.PatchConflict(settingId, ConflictReason(cap));
			}
		}

		/// <summary>
		/// E3 default: the foreign side keeps a capability because its parallel workers are running.
		/// </summary>
		private static void ApplyParallelDefault(DuplicateCapability cap)
		{
			var reason = "YaOpt.Setting.Note.Parallel".Translate(GppToggle.GppModName, GppParallel.Describe());
			var sideCount = SelfSideCount(cap);
			for (var side = 0; side < sideCount; side++)
			{
				var settingId = SelfSettingIdAt(cap, side);
				if (string.IsNullOrEmpty(settingId))
					continue;
				CompatibilityDefines.PatchConflict(settingId, reason);
			}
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

			var sideCount = SelfSideCount(cap);
			for (var side = 0; side < sideCount; side++)
			{
				var settingId = SelfSettingIdAt(cap, side);
				if (string.IsNullOrEmpty(settingId))
					continue;

				CompatibilityDefines.ClearPatchConflict(settingId);

				var option = settings.FindOption(settingId);
				if (option != null && !option.IsLockedOff)
					option.Enabled = true;
			}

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

		private static void ClearOwnConflict(DuplicateCapability cap)
		{
			var sideCount = SelfSideCount(cap);
			for (var side = 0; side < sideCount; side++)
			{
				var settingId = SelfSettingIdAt(cap, side);
				if (string.IsNullOrEmpty(settingId))
					continue;
				CompatibilityDefines.ClearPatchConflict(settingId);
			}
		}

		/// <summary>
		/// Writes the foreign switch off for a row the player handed to us. Returns false when the switch
		/// could not be written.
		/// </summary>
		/// <remarks>
		/// The switch is written once per answer, never re-imposed. If it reads on again later, that is a
		/// fact the player created in the other mod's window, and the saved answer is dropped at the next
		/// patch pass instead of being restored over their edit. A
		/// <see cref="DuplicateCapability.RetireForeign"/> row writes its whole field even though that
		/// field is not surgical: every layer behind it is unwanted there, which is why the write is the
		/// row's purpose rather than a side effect on an unrelated feature.
		/// </remarks>
		private static bool WriteForeignOff(DuplicateCapability cap)
		{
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
			for (var i = 0; i < fields.Length; i++)
			{
				if (!Gpp.TrySetOff(fields[i]))
					return false;
			}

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

		/// <summary>
		/// The foreign side's own name for the switch behind this row, resolved at runtime.
		/// </summary>
		/// <remarks>
		/// <para>
		/// A row that names the foreign label carries the other mod's own translation key, so the player
		/// reads the name in the current language and in the wording the other mod's settings page uses -
		/// Kimi, French and German users each get their own string without us shipping a copy of it, and a
		/// rename on their side cannot leave us pointing at a stale name.
		/// </para>
		/// <para>
		/// Two failures fall back to our own <c>YaOpt.Duplicate.Row.&lt;Key&gt;.Foreign</c> key: RimWorld's
		/// <c>Translate</c> hands back the key itself when nothing is registered for it (their mod absent,
		/// or the key renamed), and the keyed table may not be populated yet when the patch pass records a
		/// conflict. The whole lookup is inside a try/catch for that second case - a missing language table
		/// must never throw while patches are being installed.
		/// </para>
		/// </remarks>
		internal static string ForeignName(DuplicateCapability cap)
		{
			if (cap == null)
				return string.Empty;

			var key = cap.ForeignLabelKey;
			if (!string.IsNullOrEmpty(key))
			{
				var translated = TranslateOrNull(key);
				if (translated != null)
					return translated;
			}

			var fallback = "YaOpt.Duplicate.Row." + cap.Key + ".Foreign";
			var own = TranslateOrNull(fallback);
			return own ?? fallback;
		}

		/// <summary>
		/// Translates one key, or returns null when it is unregistered or the language data is not ready.
		/// </summary>
		private static string TranslateOrNull(string key)
		{
			try
			{
				var text = key.Translate();
				if (text == null)
					return null;
				var value = text.ToString();
				if (string.IsNullOrEmpty(value) || string.Equals(value, key, StringComparison.Ordinal))
					return null;
				return value;
			}
			catch (Exception)
			{
				// The keyed table is swapped while the language reloads; a lookup during the patch pass can
				// land in that window. There is nothing to report: the caller falls back to our own key.
				return null;
			}
		}

		/// <summary>
		/// True while a row whose install waits for the other side's switch must keep its patch off.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The criterion is the switch, not any flag of the other mod's install machinery: its settings
		/// object exists from its <c>Mod</c> constructor, which the loader runs before any
		/// <c>StaticConstructorOnStartup</c> constructor, so the answer does not depend on which of the two
		/// mods installed its patches first. Its own "attached" flag would - that one is only set after its
		/// patch install ran, and our patch pass can come earlier, which would read "not there yet" as
		/// "no conflict".
		/// </para>
		/// <para>
		/// It also keeps the gate and the duplicate answer in step: choosing ours writes that switch off, so
		/// the next launch finds it off and installs - exactly the restart the dialog promises. A switch that
		/// cannot be read reads as on; a session without the other mod reads as nothing to wait for.
		/// </para>
		/// </remarks>
		internal static bool ForeignSwitchHoldsInstall(DuplicateCapability cap)
		{
			if (cap == null || !cap.InstallWaitsForForeignOff)
				return false;

			var fields = cap.ForeignFields;
			if (fields == null || fields.Length == 0 || !Gpp.IsPresent)
				return false;

			return !Gpp.TryReadOn(fields[0], out var on) || on;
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
		/// True while the live state still says what the saved answer assumed: "ours" means every listed
		/// switch is off, "theirs" means at least one is on and our own option is still down.
		/// </summary>
		/// <remarks>
		/// The our-side half of a "theirs" answer matters as much as their switches: lowering our default
		/// was half of that answer, so a player who switches our option back on has produced a state both
		/// sides describe as theirs, and the saved answer would keep the row silent forever while the two
		/// implementations run side by side.
		/// </remarks>
		private static bool SavedChoiceHolds(DuplicateCapability cap, DuplicateOwner choice)
		{
			// "Later" assumed nothing about either side, so nothing can invalidate it.
			if (choice == DuplicateOwner.Contested)
				return true;

			var fields = cap.ForeignFields;
			var anyOn = fields != null && fields.Length > 0 && AnyForeignOn(cap);

			if (choice == DuplicateOwner.Self)
				return !anyOn;
			if (!anyOn)
				return false;
			return !OurSideRuns(cap);
		}

		/// <summary>True while our own option for this row would actually install its patch.</summary>
		internal static bool OurSideRuns(DuplicateCapability cap)
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null)
				return false;

			var sideCount = SelfSideCount(cap);
			for (var side = 0; side < sideCount; side++)
			{
				var option = settings.FindOption(SelfSettingIdAt(cap, side));
				if (option != null && !option.IsLockedOff && option.Enabled)
					return true;
			}
			return false;
		}

		/// <summary>
		/// Drops a saved answer whose premise the player has changed in the other mod's own settings
		/// window. Keeping it would mean writing their switch back off every launch, i.e. deciding for
		/// them; without it the row becomes unanswered and the window asks again.
		/// </summary>
		private static void ForgetStaleChoice(DuplicateCapability cap, DuplicateOwner choice)
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null)
				return;

			settings.SetDuplicateChoice(cap.Name, DuplicateOwner.Contested);
			YaOptMod.Log(GppToggle.GppModName + " settings for " + cap.Name +
				" no longer match the saved answer (" + choice + "); dropping it and asking again.");
		}

		/// <summary>
		/// Drops the stripped-patch note from every row this resolver owns, so a note written before the
		/// last install cannot outlive a re-patch that may have restored the patches it complained about.
		/// </summary>
		/// <remarks>
		/// The page asks again on its next open, so a note that still applies comes back within a frame of
		/// the player looking at it, and one that no longer applies does not linger in the meantime.
		/// </remarks>
		internal static void ClearRuntimeSkipReasons()
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null)
				return;

			var caps = ForeignDuplicateRegistry.Capabilities;
			for (var i = 0; i < caps.Length; i++)
			{
				var cap = caps[i];
				var sideCount = SelfSideCount(cap);
				for (var side = 0; side < sideCount; side++)
				{
					var settingId = SelfSettingIdAt(cap, side);
					if (string.IsNullOrEmpty(settingId))
						continue;

					var option = settings.FindOption(settingId);
					if (option != null && option.RuntimeSkipReason.Length != 0 && IsOwnRuntimeSkipReason(option.RuntimeSkipReason))
						option.RuntimeSkipReason = string.Empty;
				}
			}
		}

		/// <summary>
		/// True only for the two notes this resolver writes. Capability rows can carry a note from another
		/// detector as well (<c>OptParallelMaterialUpdate</c> also reports a worker transpiler mismatch), and
		/// clearing that note would hide an install failure from the settings page.
		/// </summary>
		private static bool IsOwnRuntimeSkipReason(string reason)
		{
			if (reason == "YaOpt.Setting.Note.InstallWaitsForForeign".Translate().ToString())
				return true;
			return reason == "YaOpt.Setting.Note.PatchGone".Translate(GppToggle.GppModName).ToString();
		}

		/// <summary>
		/// Fills <see cref="OptimizationOption.RuntimeSkipReason" /> for options whose patches are no longer
		/// attached. A row that says "enabled" while nothing of ours runs has to say so instead of silently
		/// doing nothing.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The field is only read by the settings page, and a detached patch changes nothing about the
		/// simulation - the option is simply inert. The pass therefore runs on the first draw after that page
		/// opens, and a running colony pays nothing for a note nobody is looking at.
		/// </para>
		/// <para>
		/// Once per open, because the foreign mod settles its patch set before the page appears: it neither
		/// detaches nor re-attaches anything while a settings dialog is up, so a pass every second would keep
		/// answering the same question.
		/// </para>
		/// <para>
		/// The targets are recorded once by <see cref="SnapshotTargets" />, from the patch pass, by asking
		/// Harmony which of our patch classes own which method. That beats hardcoding a method name per row:
		/// the identity is whatever Harmony actually installed, including transpilers on compiler-generated
		/// lambdas that no name can reach.
		/// </para>
		/// </remarks>
		internal static void RefreshRuntimeSkipReasons()
		{
			var now = Time.realtimeSinceStartup;
			var justOpened = now - _lastPageDrawAt > PageOpenGap;
			_lastPageDrawAt = now;
			if (!justOpened)
				return;

			if (!Gpp.IsPresent)
				return;

			var settings = YaOptGlobal.Settings;
			if (settings == null)
				return;

			var caps = ForeignDuplicateRegistry.Capabilities;
			for (var i = 0; i < caps.Length; i++)
			{
				var cap = caps[i];
				var sideCount = SelfSideCount(cap);
				for (var side = 0; side < sideCount; side++)
				{
					var settingId = SelfSettingIdAt(cap, side);
					if (string.IsNullOrEmpty(settingId))
						continue;

					var option = settings.FindOption(settingId);
					if (option == null || option.IsLockedOff)
						continue;

					if (!option.Applied)
					{
						// A row whose install waits for the other side's switch: enabled, nothing of ours
						// attached, and the note is the restart the dialog already promised. This branch has to
						// live here rather than in the patch's own gate, because the install pass clears every
						// runtime skip reason right after the installs it just ran.
						if (option.Enabled && ForeignSwitchHoldsInstall(cap) &&
							(option.RuntimeSkipReason.Length == 0 || IsOwnRuntimeSkipReason(option.RuntimeSkipReason)))
						{
							var heldBy = "YaOpt.Setting.Note.InstallWaitsForForeign".Translate().ToString();
							if (option.RuntimeSkipReason != heldBy)
								option.RuntimeSkipReason = heldBy;
						}
						continue;
					}

					var owned = TargetsOf(settingId);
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

					if (lost)
					{
						var gone = "YaOpt.Setting.Note.PatchGone".Translate(GppToggle.GppModName).ToString();
						if (option.RuntimeSkipReason != gone)
							option.RuntimeSkipReason = gone;
					}
					else if (IsOwnRuntimeSkipReason(option.RuntimeSkipReason))
					{
						option.RuntimeSkipReason = string.Empty;
					}
				}
			}
		}

		/// <summary>
		/// Records, once per session, which methods each registered capability's patch classes own.
		/// </summary>
		/// <remarks>
		/// Called from the patch pass <em>after</em> the install, because before it nothing of ours is in
		/// Harmony's tables: the startup pass installs only the early patches, and the rows name the main
		/// ones. A snapshot taken any earlier records no target at all and the survival check then has
		/// nothing to hold against a later strip.
		/// </remarks>
		internal static void SnapshotTargets()
		{
			if (_snapshotTaken)
				return;
			_snapshotTaken = true;

			// The survival check is the only reader, and it returns before touching these targets when the
			// foreign mod is absent. Absence is final for the session, so a mod list without it never pays
			// this full-table scan.
			if (!YaOptGlobal.HasMod(GppToggle.GppModId))
				return;

			var caps = ForeignDuplicateRegistry.Capabilities;
			try
			{
				var ours = new HashSet<string>(StringComparer.Ordinal);
				if (YaOptMod.Instance?.Harmony != null)
					ours.Add(YaOptMod.Instance.Harmony.Id);
				if (YaOptMod.Instance?.EarlyHarmony != null)
					ours.Add(YaOptMod.Instance.EarlyHarmony.Id);

				// Class name to the self settings that name it, built once. PatchClassName cuts substrings, so
				// asking it per method would allocate one string per side per patched method.
				var byClass = new Dictionary<string, List<string>>(caps.Length, StringComparer.Ordinal);
				for (var i = 0; i < caps.Length; i++)
				{
					var cap = caps[i];
					var sideCount = SelfSideCount(cap);
					for (var side = 0; side < sideCount; side++)
					{
						var settingId = SelfSettingIdAt(cap, side);
						if (string.IsNullOrEmpty(settingId))
							continue;
						var className = PatchClassName(SelfPatchAt(cap, side));
						if (className == null)
							continue;
						if (!byClass.TryGetValue(className, out var settingIds))
						{
							settingIds = new List<string>(1);
							byClass[className] = settingIds;
						}
						if (!settingIds.Contains(settingId))
							settingIds.Add(settingId);
					}
				}

				foreach (var method in Harmony.GetAllPatchedMethods())
				{
					var info = Harmony.GetPatchInfo(method);
					if (info == null)
						continue;

					// One walk over this method's patches, not one walk over the whole capability table per
					// method: Patches.Owners rebuilds a hash set and a read-only list on every access.
					CollectTargets(info.Prefixes, ours, byClass, method);
					CollectTargets(info.Postfixes, ours, byClass, method);
					CollectTargets(info.Transpilers, ours, byClass, method);
				}

				// A side whose patch is a helper or a Prepatcher replacement leaves no Harmony record to hold
				// against a later strip, so its survival check cannot report anything. Say that once, instead
				// of letting the option look covered by a check that never runs for it.
				for (var i = 0; i < caps.Length; i++)
				{
					var cap = caps[i];
					var sideCount = SelfSideCount(cap);
					for (var side = 0; side < sideCount; side++)
					{
						var settingId = SelfSettingIdAt(cap, side);
						if (string.IsNullOrEmpty(settingId) || Targets.ContainsKey(settingId))
							continue;
						YaOptMod.Debug("No Harmony record for the self side of " + cap.Name + " (" +
							SelfPatchAt(cap, side) + "); the survival check skips this row.");
					}
				}
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("Could not snapshot patched targets for the survival check: " +
					ex.GetType().Name);
			}
		}

		/// <summary>
		/// Adds the method to every row whose patch class owns one of these patches.
		/// </summary>
		/// <remarks>
		/// Only the three collections the registry names are read, matching the row-side meaning of
		/// <c>SelfPatch</c>: a row points at a prefix, postfix or transpiler class.
		/// </remarks>
		private static void CollectTargets(IReadOnlyList<Patch> patches, HashSet<string> ours,
			Dictionary<string, List<string>> byClass, MethodBase method)
		{
			if (patches == null)
				return;

			for (var i = 0; i < patches.Count; i++)
			{
				var patch = patches[i];
				if (patch == null || !ours.Contains(patch.owner))
					continue;

				var owner = patch.PatchMethod?.DeclaringType;
				if (owner == null)
					continue;
				if (!byClass.TryGetValue(owner.Name, out var settingIds))
					continue;

				for (var j = 0; j < settingIds.Count; j++)
				{
					var settingId = settingIds[j];
					if (!Targets.TryGetValue(settingId, out var list))
					{
						list = new List<MethodBase>(2);
						Targets[settingId] = list;
					}
					if (!list.Contains(method))
						list.Add(method);
				}
			}
		}

		/// <summary>
		/// The patch class name a registry row names, e.g. <c>Patches/Verse_Thing_DoTick_TickDue.Transpiler</c>
		/// answers <c>Verse_Thing_DoTick_TickDue</c>. A multi-target row names its primary class first.
		/// </summary>
		private static string PatchClassName(string patch)
		{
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

		private static List<MethodBase> TargetsOf(string settingId)
		{
			return Targets.TryGetValue(settingId, out var list) ? list : null;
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
			var hasSetting = false;
			var sideCount = SelfSideCount(cap);
			for (var side = 0; side < sideCount; side++)
			{
				if (!string.IsNullOrEmpty(SelfSettingIdAt(cap, side)))
				{
					hasSetting = true;
					break;
				}
			}
			return hasSetting && SelfCanWin(cap);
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
			var settings = YaOptGlobal.Settings;
			if (settings == null)
				return false;

			var sideCount = SelfSideCount(cap);
			for (var side = 0; side < sideCount; side++)
			{
				var settingId = SelfSettingIdAt(cap, side);
				if (string.IsNullOrEmpty(settingId))
					continue;

				var option = settings.FindOption(settingId);
				if (option == null)
					continue;
				if (option.Enabled)
					return true;
				if (!cap.Surgical && !cap.RetireForeign)
					continue;
				if (CompatibilityDefines.IsForeignConflictBan(settingId))
					return true;

				// A default lowered by the ordinary patch-conflict path is not a lock either: the answer
				// clears that marker and turns the option back on, which is exactly the state the row then
				// reports.
				if (settings.IsPatchConflictDefaulted(settingId))
					return true;
			}
			return false;
		}

		/// <summary>
		/// True for the rows this resolver may arbitrate, i.e. the ones where both sides can run the same
		/// capability. <c>Yielded</c> rows are ones our side never competes for, so they are not questions
		/// and the window leaves them out rather than describing them with a status that cannot hold.
		/// </summary>
		internal static bool IsArbitrable(DuplicateCapability cap)
		{
			return cap.Relation == DuplicateRelation.Duplicate;
		}

		/// <summary>
		/// The single source of truth for whether a row can be answered in the window. The dialog's
		/// clickable flag is derived from the same set, so the two never disagree.
		/// </summary>
		/// <summary>
		/// True when this row could be answered at all: arbitrable, not held by a parallel axis, and both
		/// sides running it. Answered rows stay answerable - the settings page's recheck button opens the
		/// table over them so a decision can be read and revised - which is why this is separate from
		/// <see cref="IsClickable"/>.
		/// </summary>
		internal static bool IsAnswerable(DuplicateCapability cap)
		{
			if (YaOptGlobal.IsMultiplayer)
				return false;
			if (!IsArbitrable(cap))
				return false;
			if (GppParallel.Blocks(cap.ParallelAxis))
				return false;

			// A retirement row has no our-side option, so its trigger is the foreign switch still on;
			// every other row needs both sides running.
			return cap.RetireForeign ? AnyForeignOn(cap) : BothOn(cap);
		}

		/// <summary>
		/// The rows that still need an answer, i.e. the automatic question's queue. An answered row is not
		/// here - "later" included, since the window has no cancel button and "later" is the answer that
		/// stands in for one.
		/// </summary>
		private static bool IsClickable(DuplicateCapability cap)
		{
			if (!IsAnswerable(cap))
				return false;

			var settings = YaOptGlobal.Settings;
			if (settings == null)
				return false;

			return !settings.GetDuplicateChoice(cap.Name).HasValue;
		}

		/// <summary>Every registry row that still needs an answer, in registry order.</summary>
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
				var selfOn = OurSideRuns(cap) ? 1 : 0;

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
				var selfOnNow = OurSideRuns(cap) ? 1 : 0;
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

		/// <summary>
		/// One line per launch describing what the menu scan saw and why it did or did not open the window.
		/// The table is the only thing that writes another mod's switches, so "asked nothing" has to be
		/// distinguishable from "asked and was ignored" without turning on debug logging.
		/// </summary>
		private static void LogScanSummary(int clickable, bool changed, bool forced, bool opened)
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null)
				return;

			var caps = ForeignDuplicateRegistry.Capabilities;
			var ourOn = 0;
			var foreignOn = 0;
			var both = 0;
			var rows = 0;
			for (var i = 0; i < caps.Length; i++)
			{
				var cap = caps[i];
				if (!IsArbitrable(cap))
					continue;
				rows++;
				var selfOn = OurSideRuns(cap);
				var theirOn = AnyForeignOn(cap);
				if (selfOn) ourOn++;
				if (theirOn) foreignOn++;
				if (selfOn && theirOn) both++;
			}

			var verb = opened ? "opened" : "not opened";
			YaOptMod.Log("Compatibility scan " + verb + ": " + clickable + " row(s) waiting of " + rows +
				" arbitrable, our side on in " + ourOn + ", " + GppToggle.GppModName + " on in " + foreignOn +
				", both on in " + both + ", stored state " + (changed ? "differs" : "matches") +
				(forced ? ", forced by the settings page" : "") + ".");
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
					&& Find.WindowStack != null
					&& MenuStackIsFree;
			}
		}

		/// <summary>
		/// True unless a settings page is up. The question absorbs input and cannot be cancelled, so
		/// stacking it on top of the page it was queued from - the "recheck" button does exactly that - would
		/// bury the very page that turned it back on. Waiting one frame costs nothing: the menu keeps
		/// drawing until that page closes.
		/// Only the settings pages defer. Any other window on the stack (a notice, a message box) must not,
		/// or a single leftover window would silence the question for the rest of the session.
		/// </summary>
		private static bool MenuStackIsFree
		{
			get
			{
				// Indexer and Count rather than the Windows property: that one allocates a read-only wrapper
				// per call, and this runs on every menu frame.
				var stack = Find.WindowStack;
				for (var i = 0; i < stack.Count; i++)
				{
					var window = stack[i];
					if (window is DuplicateChoiceDialog)
						continue;
					if (window is Dialog_ModSettings || window is Dialog_Options)
						return false;
				}
				return true;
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
