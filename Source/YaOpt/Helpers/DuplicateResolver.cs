using System;
using System.Collections.Generic;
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
	/// Timing matters more than the decision. GPP's stations read their setting once in
	/// <c>Install()</c> and again inside the patch body, but their <c>RecheckBody</c> ignores it and keeps
	/// stripping every owner-prefixed patch while the station is attached. Writing the field from our
	/// static constructor therefore happens before GPP's deferred install and the station never attaches,
	/// which is the only race-free window. Writing it later still works - GPP's own per-frame
	/// <c>GppPatchToggle</c> detaches the station within its 30-frame window - but a load or a 250-tick
	/// recheck can strip our patch in between, so the reassert counter below exists for that case.
	/// </para>
	/// <para>
	/// Nothing here runs per tick beyond a few boolean checks; the dialog and the settings flush are
	/// deferred to <see cref="Tick"/>, which is called from the UIRoot update patch.
	/// </para>
	/// </remarks>
	internal static class DuplicateResolver
	{
		/// <summary>
		/// How many times a choice of "let us run" is re-applied after the foreign mod turns the switch
		/// back on. The count resets every launch; after the cap the capability is left contested.
		/// </summary>
		internal const int MaxReassert = 3;

		private static readonly GppToggle Gpp = new GppToggle();

		private static readonly Dictionary<string, int> Reasserts =
			new Dictionary<string, int>(StringComparer.Ordinal);

		private static readonly HashSet<string> Stopped =
			new HashSet<string>(StringComparer.Ordinal);

		private static readonly List<DuplicateCapability> PendingPrompts =
			new List<DuplicateCapability>(4);

		private static bool _earlyResolved;

		private static bool _pendingPatch;

		private static bool _pendingPersist;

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

			var caps = ForeignDuplicateRegistry.Capabilities;
			for (var i = 0; i < caps.Length; i++)
			{
				var cap = caps[i];
				if (!IsArbitrable(cap))
					continue;
				if (!Gpp.IsPresent)
					continue;

				var saved = settings.GetDuplicateChoice(cap.Name);
				if (saved.HasValue)
				{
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

			var caps = ForeignDuplicateRegistry.Capabilities;
			for (var i = 0; i < caps.Length; i++)
			{
				var cap = caps[i];
				if (!IsArbitrable(cap))
					continue;

				var saved = settings.GetDuplicateChoice(cap.Name);
				if (saved.HasValue)
				{
					Apply(cap, saved.Value);
					continue;
				}

				if (cap.DefaultOwner == DuplicateOwner.Foreign)
					ApplyForeign(cap);

				// Only a capability we would otherwise run is worth asking about. An E1 row has already
				// lowered our default, so it is never "both on" and never interrupts the player.
				if (cap.DefaultOwner != DuplicateOwner.Foreign
					&& BothOn(cap) && !AlreadyQueued(cap) && !YaOptGlobal.IsMultiplayer)
					PendingPrompts.Add(cap);
			}
		}

		/// <summary>
		/// Records the player's answer and carries it out. Explicit choice is the only path that enables
		/// our option or writes a foreign switch on the "we run" side.
		/// </summary>
		internal static void SetChoice(DuplicateCapability cap, DuplicateOwner choice)
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || cap == null)
				return;

			settings.SetDuplicateChoice(cap.Name, choice);
			if (choice == DuplicateOwner.Self)
			{
				Reasserts.Remove(cap.Name);
				Stopped.Remove(cap.Name);
				ClearOwnConflict(cap);

				var option = settings.FindOption(cap.SelfSettingId);
				if (option != null && !option.IsLockedOff)
					option.Enabled = true;

				WriteForeignOff(cap);
			}
			else if (choice == DuplicateOwner.Foreign)
			{
				ApplyForeign(cap);
			}

			_pendingPatch = true;
			_pendingPersist = true;
			YaOptGlobal.InvalidateMarkers();
		}

		/// <summary>
		/// Per-frame entry point. Does nothing but a few flag checks until something is queued.
		/// </summary>
		internal static void Tick()
		{
			if (_pendingPersist && SafeForSettings)
			{
				_pendingPersist = false;
				Gpp.TryPersist();
			}

			if (_pendingPatch && SafeForSettings)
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

			if (PendingPrompts.Count > 0 && SafeForDialog)
				ShowNextPrompt();
		}

		/// <summary>
		/// True when the reassert cap stopped us; the settings row shows this instead of pretending the
		/// arbitration still holds.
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

		private static void ShowNextPrompt()
		{
			var cap = PendingPrompts[0];
			PendingPrompts.RemoveAt(0);

			var settings = YaOptGlobal.Settings;
			if (settings == null || settings.GetDuplicateChoice(cap.Name).HasValue)
				return;

			Find.WindowStack.Add(new DuplicateChoiceDialog(cap));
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
					WriteForeignOff(cap);
					break;
			}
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
		private static bool WriteForeignOff(DuplicateCapability cap)
		{
			if (!cap.Surgical || string.IsNullOrEmpty(cap.ForeignField))
				return false;

			if (!Gpp.TryReadOn(cap.ForeignField, out var on))
				return false;
			if (!on)
				return true;

			Reasserts.TryGetValue(cap.Name, out var count);
			count++;

			if (count > MaxReassert)
			{
				if (Stopped.Add(cap.Name))
				{
					YaOptMod.Warning(GppToggle.GppModName + " re-enabled " + cap.ForeignField + " after " +
						MaxReassert + " reasserts; leaving " + cap.Name + " contested.");
					SetNote(cap, "YaOpt.Setting.Arbitration.Stopped".Translate(GppToggle.GppModName, MaxReassert));
				}
				return false;
			}

			if (!Gpp.TrySetOff(cap.ForeignField))
				return false;

			Reasserts[cap.Name] = count;
			if (count >= 2)
			{
				YaOptMod.Warning(GppToggle.GppModName + " re-enabled " + cap.ForeignField +
					"; reasserted our choice for " + cap.Name + " (attempt " + count + " of " + MaxReassert + ").");
			}

			Stopped.Remove(cap.Name);
			SetNote(cap, null);
			_pendingPersist = true;
			return true;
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
			if (!Gpp.TryReadOn(cap.ForeignField, out var foreignOn) || !foreignOn)
				return false;
			if (string.IsNullOrEmpty(cap.SelfSettingId))
				return false;
			var option = YaOptGlobal.Settings?.FindOption(cap.SelfSettingId);
			return option != null && option.Enabled;
		}

		private static bool AlreadyQueued(DuplicateCapability cap)
		{
			for (var i = 0; i < PendingPrompts.Count; i++)
			{
				if (PendingPrompts[i] == cap)
					return true;
			}
			return false;
		}

		private static bool IsArbitrable(DuplicateCapability cap)
		{
			return !cap.ReportOnly && cap.Relation == DuplicateRelation.Duplicate;
		}

		private static string ConflictReason(DuplicateCapability cap)
		{
			return GppToggle.GppModName + " (" + cap.ForeignField + ")";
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

		private static bool SafeForDialog
		{
			get
			{
				return SafeForSettings
					&& Current.Game != null
					&& !LongEventHandler.AnyEventNowOrWaiting
					&& Find.WindowStack != null;
			}
		}
	}
}
