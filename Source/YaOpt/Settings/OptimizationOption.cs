using System;
using Verse;
using YaOpt.Defines;

namespace YaOpt.Settings
{
	public class OptimizationOption
	{
		/// <summary>
		/// The stored value, saved under <see cref="SettingId"/> and compared by
		/// <see cref="YaOptGlobal.AnyOptionChanged"/>. Behavior never reads it directly: <see
		/// cref="Enabled"/> narrows it and <see cref="Applied"/> snapshots that result.
		/// </summary>
		internal bool _enabled = true;

		/// <summary>
		/// The value the currently installed patch set was built from.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Refreshed by <see cref="YaOptGlobal.CaptureAppliedOptions"/> at every patch pass. A patch that
		/// gates its body at runtime must read this, not <see cref="Enabled"/>: the options can be edited
		/// while the game runs, but nothing re-applies the patches until the next save load, so a live read
		/// would answer differently from the patches that are actually installed. Read it as the past
		/// tense - "was enabled when the patches were built" - never as a live switch.
		/// </para>
		/// <para>
		/// This is not a second source of truth. The patch set itself is decided from <see cref="Enabled"/>
		/// at the same moment this value is written, so the two can only change together.
		/// </para>
		/// <para>
		/// Starts false and stays false until <see cref="YaOptGlobal.CaptureAppliedOptions"/> runs, which is
		/// the only writer. Every patched body is installed after the settings exist, so no reader ever
		/// sees it in that state.
		/// </para>
		/// </remarks>
		internal bool Applied;

		/// <summary>
		/// Settings-row label and the height it was measured to, kept so that scrolling the page neither
		/// rebuilds the rich-text string nor runs a text measurement per row. <see
		/// cref="YaOpt.Settings.SettingsPanel"/> fills them and invalidates through <see
		/// cref="YaOptGlobal.MarkerRevision"/>.
		/// </summary>
		internal string _label = string.Empty;

		internal float _labelHeight;

		internal float _labelWidth;

		internal int _labelRevision = -1;

		/// <summary>
		/// Text the settings search box matches against: the translated name, the translated description
		/// and the translated group header, joined once per language. Kept beside the label cache so a
		/// keystroke never resolves a translation for the whole page, and so the cost of building it is
		/// paid once per language rather than once per frame.
		/// </summary>
		internal string _searchText = string.Empty;

		internal int _searchRevision = -1;

		private bool _default = true;

		/// <summary>
		/// A detected foreign patch holds this option off. Rebuilt from the detection pass on every
		/// launch and never saved: it describes an installed patch set, not a player preference.
		/// </summary>
		private bool _conflictOff;

		/// <summary>
		/// The player turned this option on while a conflict held it off. Saved with the option, so a
		/// hand-made decision is not withdrawn when the conflict leaves and later comes back - which is
		/// what happens when the same save is opened with and without the other mod.
		/// </summary>
		internal bool _conflictOverride;

		public bool IsLockedOff => (Flags & OptimizationFlags.LockedOff) != 0;

		/// <summary>
		/// True while a detected conflict is the only thing keeping this option off, i.e. the player
		/// has neither turned it off nor overridden the conflict. The duplicate resolver uses this to
		/// tell "we are holding it down" from "the player does not want it".
		/// </summary>
		internal bool IsHeldOffByConflict => _conflictOff && !_conflictOverride;

		/// <summary>
		/// Whether the option is in force right now: <see cref="_enabled"/> narrowed by everything that can
		/// forbid it - <see cref="IsLockedOff"/>, multiplayer, a missing <see cref="RequiredMod"/>, the
		/// ban set, and a detected patch conflict the player has not overridden.
		/// </summary>
		/// <remarks>
		/// <para>
		/// This is what a patch pass installs from and what the settings row shows. It is not what a running
		/// patch body may gate on; that is <see cref="Applied"/>. Beside the timing, the ban-set lookup makes
		/// this too expensive for a per-tick gate.
		/// </para>
		/// <para>
		/// The conflict term is computed, never stored into <see cref="_enabled"/>: a soft ban must not
		/// overwrite the player's own value, or a save opened once without the other mod would come back
		/// with the manual enable silently reverted - and an option the player had deliberately turned off
		/// would come back on.
		/// </para>
		/// <para>
		/// The setter writes only the stored value. None of the conditions above can be set from here,
		/// and a setter call on a locked-off option is ignored.
		/// </para>
		/// </remarks>
		public bool Enabled
		{
			get
			{
				if (IsLockedOff)
					return false;
				if (!MultiplayerCompatibility && YaOptGlobal.IsMultiplayer)
					return false;
				if (!string.IsNullOrWhiteSpace(RequiredMod) && !YaOptGlobal.HasMod(RequiredMod))
					return false;
				if (CompatibilityDefines.CachedBannedOptimizations.Contains(SettingId))
					return false;
				if (!_enabled)
					return false;
				if (IsHeldOffByConflict)
					return false;
				return true;
			}
			set
			{
				if (IsLockedOff)
					return;
				SetByPlayer(value);
			}
		}

		public bool Default
		{
			get => _default;
			set
			{
				_default = value;
				_enabled = value && !IsLockedOff;
			}
		}

		/// <summary>
		/// Holds the option off because a foreign patch was detected. Unlike a ban the player can still
		/// enable it, and doing so is remembered as an override.
		/// </summary>
		internal void HoldOffForConflict()
		{
			if (IsLockedOff)
				return;

			_conflictOff = true;
		}

		/// <summary>
		/// Drops the conflict hold, either because the pass no longer detects the patch or because the
		/// player's answer cleared it. The override goes with it: a hold that no longer exists has nothing
		/// to override, and a conflict detected later must be able to apply its own default again.
		/// </summary>
		internal void ClearConflictOff()
		{
			_conflictOff = false;
			_conflictOverride = false;
		}

		/// <summary>
		/// Records a click on the row's checkbox.
		/// </summary>
		/// <remarks>
		/// Enabling something a conflict holds off is a deliberate "on despite the warning", so it is
		/// recorded and saved; unticking it withdraws that. Enabling an option with no conflict records
		/// nothing, or every option the player ever touched would be permanently exempt from the check.
		/// </remarks>
		internal void SetByPlayer(bool value)
		{
			if (value)
				_conflictOverride |= _conflictOff;
			else
				_conflictOverride = false;

			_enabled = value;
		}

		/// <summary>
		/// Puts the option back to its shipped default and forgets any conflict override: a reset means
		/// "as shipped", and the shipped answer to a detected conflict is off.
		/// </summary>
		internal void ResetToDefault()
		{
			_conflictOverride = false;
			_enabled = _default && !IsLockedOff;
		}

		public string Name { get; set; } = string.Empty;

		public string Desc { get; set; } = string.Empty;

		public string NoteStability { get; set; } = string.Empty;

		public string NoteCompatibility { get; set; } = string.Empty;

		/// <summary>
		/// A pairing or setting change this option makes worth doing, shown as its own note. Unlike
		/// <see cref="NoteCompatibility"/> this is about how the option works with the rest of this mod rather
		/// than with a foreign one, so it reads as advice, not as a caveat.
		/// </summary>
		public string NoteSuggestion { get; set; } = string.Empty;

		public string NoteMultithread { get; set; } = string.Empty;

		public string RequiredMod { get; set; } = string.Empty;

		/// <summary>
		/// The group header this row is drawn under, within its <see cref="Category"/> page. An enum
		/// rather than the former free string, so two spellings cannot become two groups and the
		/// declaration order can define the reading order.
		/// </summary>
		public OptimizationSubCategory SubCategory { get; set; }

		public string SettingId { get; set; } = string.Empty;

		/// <summary>
		/// Concise reason this option is enabled but inactive for the current session, such as a foreign
		/// patch that closes one of its sub-paths. Empty means no runtime skip. The settings row shows
		/// the same marker as a patch conflict and lists the reason in the tooltip.
		/// </summary>
		public string RuntimeSkipReason { get; set; } = string.Empty;

		/// <summary>
		/// Display-only note from the duplicate-compatibility pass, such as the foreign mod re-enabling a
		/// switch often enough that automatic conflict resolution stopped. Unlike
		/// <see cref="RuntimeSkipReason"/> this never implies the option is inactive: it is shown when the
		/// option runs while something else does too, or when we stopped trying to prevent that.
		/// </summary>
		public string ArbitrationNote { get; set; } = string.Empty;

		/// <summary>
		/// True when the option is backed by a load-time Prepatcher free patch or an injected field,
		/// so a change only takes effect after the game is restarted.
		/// </summary>
		public bool RequiresRestart { get; set; }

		public OptimizationCategory Category { get; set; }

		public OptimizationFlags Flags { get; set; }

		public Func<YaOptSettings, bool> FuncShow { get; set; } = null;

		public Action<SettingsPanel, Listing_Standard, OptimizationOption> FuncPostDraw { get; set; } = null;

		/// <summary>
		/// Puts the sub-settings drawn by <see cref="FuncPostDraw"/> back to their shipped defaults.
		/// </summary>
		/// <remarks>
		/// The checkbox itself is not reset here: the caller owns that value. An option without
		/// sub-settings leaves this null.
		/// </remarks>
		public Action<YaOptSettings> FuncReset { get; set; } = null;

		public Action<YaOptSettings> FuncExposeData { get; set; } = null;

		public bool MultiplayerCompatibility => (Flags & OptimizationFlags.MultiplayerIncompatible) == 0;

		public void Validate()
		{
			if (IsLockedOff)
				_enabled = false;
		}

		public bool ShouldShow(YaOptSettings settings)
		{
			if (IsLockedOff)
				return false;
			if (!MultiplayerCompatibility && YaOptGlobal.IsMultiplayer)
				return false;
			if (!string.IsNullOrWhiteSpace(RequiredMod) && !YaOptGlobal.HasMod(RequiredMod))
				return false;
			if (FuncShow != null && !FuncShow(settings))
				return false;
			return true;
		}
	}
}