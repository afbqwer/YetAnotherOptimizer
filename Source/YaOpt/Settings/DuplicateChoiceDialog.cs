using System;
using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Settings
{
	/// <summary>
	/// Compatibility-check window: one row per capability both sides can actually run, every answerable one
	/// pickable, the rest shown read-only with their current status. One Apply commits every answer at once.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Shown from <see cref="DuplicateResolver.TickMenu"/> on the main menu, never from a static constructor
	/// (no UI loop, <see cref="Scribe.mode"/> still loading, localization table not ready) and never while a
	/// colony runs: the switches this window writes are read when the other mod's patches install, so an
	/// in-game answer could only dismantle stations that are already attached. It closes only through Apply,
	/// so "decide later" stays a recorded answer instead of a dismissed dialog.
	/// </para>
	/// <para>
	/// The window never decides anything itself; <see cref="DuplicateResolver.ApplyChoices"/> performs the
	/// writes and queues one re-patch for the whole batch, which keeps every side effect on the main thread
	/// outside OnGUI. Read-only rows never reach that batch: only answerable rows are pickable.
	/// </para>
	/// <para>
	/// Answerable is a property of the live table, not of the queue that opened the window: a row answered
	/// "later" keeps both sides running, so it stays pickable here and can be revised when the settings page
	/// asks for the table again. The automatic question, by contrast, only queues rows with no answer at all.
	/// </para>
	/// <para>
	/// Rows whose capability sits on a parallel axis are listed read-only with their own status, and a
	/// banner above them says why: our caches are written for the serial tick, so while that axis is on
	/// those rows are not this window's to give. The banner also offers the one way through, which is
	/// turning their parallel options off.
	/// </para>
	/// <para>
	/// Every pickable row starts on its saved answer, or on "ours" when there is none - the side the mod
	/// already prefers, so applying an untouched row still does what it always did: our optimization runs
	/// and that one foreign switch is written off at the next launch. Rows a parallel axis covers need no
	/// answer from the player - that rule already sends them to the other side, because their implementation
	/// is written for its workers and ours is not.
	/// </para>
	/// </remarks>
	internal sealed class DuplicateChoiceDialog : Window
	{
		/// <summary>Current resolution state of one row; drives the read-only status word, never the choice enum.</summary>
		private enum RowStatus
		{
			/// <summary>Our option runs, and the row has no foreign field to write.</summary>
			SelfOwned,

			/// <summary>Our option runs; the foreign field can be written off if needed.</summary>
			SelfByWrite,

			/// <summary>The foreign side holds the capability today.</summary>
			ForeignOwned,

			/// <summary>The parallel axis holds ours; while it stays on theirs keeps the capability.</summary>
			ParallelYield,

			/// <summary>Both sides are on and the player has not answered; only appears on a pickable row.</summary>
			Undecided,

			/// <summary>Neither side is running: our option is off and their switch reads off.</summary>
			Neither
		}

		/// <summary>Everything the window needs about one capability, resolved once at construction.</summary>
		private sealed class Row
		{
			internal DuplicateCapability Cap;
			internal DuplicateOwner Selection;
			internal RowStatus Status;
			internal bool Clickable;
			internal string Badge;
			internal string Title;
			internal string ForeignLabel;
			internal string Tip;
			internal string StatusText;
			internal string LabelSelf;
			internal string LabelForeign;
			internal string LabelUndecided;
		}

		// Layout. Preferred size first; the viewport wins over it, because this window absorbs input and can
		// be closed only by its own Apply button, so a footer outside the screen is a hard stop. The minimums
		// are nonsense guards for degenerate resolutions, not layout requirements - the columns shrink
		// proportionally instead of being pushed off the right edge.
		private const float WindowWidth = 980f;
		private const float WindowHeight = 680f;
		private const float MinWindowWidth = 320f;
		private const float MinWindowHeight = 260f;
		private const float TitleHeight = 30f;
		private const float IntroLineHeight = 18f;
		private const float ColumnHeadHeight = 22f;
		private const float FooterHeight = 68f;
		private const float RowHeight = 36f;
		private const float RowGap = 6f;
		private const float BadgeWidth = 48f;
		private const float ForeignWidth = 180f;
		private const float StatusWidth = 280f;
		private const float ParallelSectionHeight = 82f;

		private static readonly Color ForeignColor = new Color(1f, 1f, 1f, 0.75f);
		private static readonly Color DisabledColor = new Color(1f, 1f, 1f, 0.4f);
		private static readonly Color SeparatorColor = new Color(1f, 1f, 1f, 0.08f);

		private readonly List<Row> _rows = new List<Row>(23);

		private Vector2 _scroll;

		private bool _anyBlocked;

		/// <summary>Measured on the last draw, so the scroll view covers the banner instead of clipping it.</summary>
		private float _parallelSectionHeight = ParallelSectionHeight;

		/// <summary>Column widths for the current window size; set once per draw and read by every row.</summary>
		private float _titleWidth;
		private float _foreignColumnWidth;
		private float _statusColumnWidth;

		/// <summary>Top of the column-heading band, below whatever height the intro actually needed.</summary>
		private float _headY;

		/// <summary>The footer's "do not ask again" state, written on Apply.</summary>
		private bool _suppress;

		// Shell strings resolved once; the locale cannot change while the window is open.
		private string _title;
		private string _intro;
		private string _suppressHint;
		private string _suppressLabel;
		private string _colSelf;
		private string _colForeign;
		private string _colStatus;
		private string _applyKey;
		private string _allSelf;
		private string _allForeign;
		private string _allLater;
		private string _closeLabel;
		private string _parallelRule;
		private string _parallelHold;
		private string _parallelDisable;
		private string _noOption;
		private string _sameName;
		private string _summaryCount;
		private string _selfBuiltin;
		private string _axisPawnTick;
		private string _axisWorkScan;
		private string _axisRender;
		private string _axisPawnComp;
		private string _axisMapPost;
		private string _parallelAxisTip;
		private string _retireClosed;

		internal DuplicateChoiceDialog(IReadOnlyList<DuplicateCapability> pending)
		{
			forcePause = true;
			absorbInputAroundWindow = true;
			closeOnCancel = false;
			doCloseX = false;
			onlyOneOfTypeAllowed = true;
			layer = WindowLayer.Dialog;

			// The resolver decides which rows the window opens for; which rows are editable comes from the
			// live table below, so a row answered "later" - or one the recheck button asked to see - is
			// still pickable even though it was not in the queue.
			var pendingSet = new HashSet<string>(StringComparer.Ordinal);
			for (var i = 0; i < pending.Count; i++)
			{
				if (pending[i] != null)
					pendingSet.Add(pending[i].Name);
			}

			var settings = YaOptGlobal.Settings;
			var foreign = DuplicateResolver.Foreign;
			var caps = ForeignDuplicateRegistry.Capabilities;

			_title = "YaOpt.Duplicate.Title".Translate().ToString();
			_intro = "YaOpt.Duplicate.Intro".Translate(GppToggle.GppModName).ToString();
			_suppressLabel = "YaOpt.Duplicate.Suppress".Translate().ToString();
			_suppressHint = "YaOpt.Duplicate.SuppressHint".Translate().ToString();
			_colSelf = "YaOpt.Duplicate.ColumnSelf".Translate().ToString();
			_colForeign = "YaOpt.Duplicate.ColumnForeign".Translate(GppToggle.GppModName).ToString();
			_colStatus = "YaOpt.Duplicate.Column.Choose".Translate().ToString();
			_allSelf = "YaOpt.Duplicate.SelectAllSelf".Translate().ToString();
			_allForeign = "YaOpt.Duplicate.SelectAllForeign".Translate().ToString();
			_allLater = "YaOpt.Duplicate.SelectAllLater".Translate().ToString();
			_closeLabel = "YaOpt.Duplicate.Close".Translate().ToString();
			_applyKey = "YaOpt.Duplicate.Apply";
			_parallelRule = "YaOpt.Duplicate.ParallelRule".Translate().ToString();
			_parallelHold = "YaOpt.Duplicate.Parallel".Translate(GppToggle.GppModName).ToString();
			_parallelDisable = "YaOpt.Duplicate.ParallelDisable".Translate(GppToggle.GppModName).ToString();
			_noOption = "YaOpt.Duplicate.NoOption".Translate().ToString();
			_sameName = "YaOpt.Duplicate.SameName".Translate().ToString();
			_selfBuiltin = "YaOpt.Duplicate.SelfBuiltin".Translate().ToString();
			_axisPawnTick = "YaOpt.Duplicate.Axis.PawnTick".Translate().ToString();
			_axisWorkScan = "YaOpt.Duplicate.Axis.WorkScan".Translate().ToString();
			_axisRender = "YaOpt.Duplicate.Axis.Render".Translate().ToString();
			_axisPawnComp = "YaOpt.Duplicate.Axis.PawnComp".Translate().ToString();
			_axisMapPost = "YaOpt.Duplicate.Axis.MapPost".Translate().ToString();
			_parallelAxisTip = "YaOpt.Duplicate.ParallelAxisTip".Translate().ToString();
			_retireClosed = "YaOpt.Duplicate.RetireClosed".Translate().ToString();

			var labelSelf = "YaOpt.Duplicate.ChooseSelf".Translate().ToString();
			var labelRetire = "YaOpt.Duplicate.ChooseRetire".Translate().ToString();
			var labelForeign = "YaOpt.Duplicate.ChooseForeign".Translate().ToString();
			var labelUndecided = "YaOpt.Duplicate.ChooseUndecided".Translate().ToString();

			_suppress = settings != null && settings.SuppressDuplicateDialog;

			var built = new List<Row>(caps.Length);
			for (var i = 0; i < caps.Length; i++)
			{
				var cap = caps[i];
				// Yielded rows are not questions: our side never competes for them, so the statuses below
				// would describe them as something they are not.
				if (!DuplicateResolver.IsArbitrable(cap))
					continue;

				var option = settings?.FindOption(cap.SelfSettingId);
				var saved = settings?.GetDuplicateChoice(cap.Name);
				var foreignOn = ForeignAnyOn(foreign, cap);
				var blocked = GppParallel.Blocks(cap.ParallelAxis);
				var clickable = pendingSet.Contains(cap.Name) || DuplicateResolver.IsAnswerable(cap);
				var status = DeriveStatus(cap, option, foreignOn, blocked, clickable);

				string title;
				if (option != null)
					title = option.Name.Translate().ToString();
				else if (!string.IsNullOrEmpty(cap.SelfPatch))
					title = RowText(cap, "SelfName") + " · " + _selfBuiltin;
				else
					title = _noOption;

				// The foreign name comes from the other mod's own translation key when the row declares
				// one, so the player reads it in their language and in that mod's own wording; our key is
				// only the fallback for a mod that is absent or has renamed the label.
				var foreignLabel = DuplicateResolver.ForeignName(cap);
				if (title != _noOption && title.Trim() == foreignLabel.Trim())
					foreignLabel = foreignLabel + _sameName;

				var tip = BuildTip(cap, foreignOn, foreignLabel);
				if (blocked && cap.ParallelAxis != GppParallelAxis.None)
					tip += "\n" + _parallelAxisTip.Translate(AxisName(cap.ParallelAxis)).ToString();

				var row = new Row
				{
					Cap = cap,
					// A saved answer wins; otherwise the default is "ours", the side the resolver also
					// prefers. Only a parallel axis sends a row the other way, and those rows are not
					// pickable at all, so no row here starts on "theirs".
					Selection = saved.HasValue ? saved.Value : DuplicateOwner.Self,
					Status = status,
					Clickable = clickable,
					Badge = BadgeText(option != null ? option.Category : cap.Category),
					Title = title,
					ForeignLabel = foreignLabel,
					Tip = tip,
					StatusText = StatusText(status),
					LabelSelf = cap.RetireForeign ? labelRetire : labelSelf,
					LabelForeign = labelForeign,
					LabelUndecided = labelUndecided
				};
				built.Add(row);
				_anyBlocked |= blocked;
			}

			// Answerable rows first, read-only ones last. The pickable part is what the player came for, and
			// a row they cannot move only explains its own state - keeping it in registry order would have
			// put it between questions and pushed the ones still open off the visible area.
			for (var i = 0; i < built.Count; i++)
			{
				if (built[i].Clickable)
					_rows.Add(built[i]);
			}
			for (var i = 0; i < built.Count; i++)
			{
				if (!built[i].Clickable)
					_rows.Add(built[i]);
			}

			_summaryCount = "YaOpt.Duplicate.Summary.Count".Translate(_rows.Count).ToString();
		}

		public override Vector2 InitialSize
		{
			get
			{
				// The screen wins over the preferred size, unconditionally. This window absorbs input and has
				// neither a close box nor an escape key, so a footer pushed past the bottom edge (a small GUI
				// at a high UI scale) would leave the player with no way to answer - and no way to reach the
				// options screen that could lower the scale. The floors only stop degenerate sizes, they
				// are not allowed to exceed the viewport.
				var w = Mathf.Clamp((float)UI.screenWidth - 24f, MinWindowWidth, WindowWidth);
				var h = Mathf.Clamp((float)UI.screenHeight - 24f, MinWindowHeight, WindowHeight);
				return new Vector2(w, h);
			}
		}

		// Status derivation order, top to bottom; an earlier rule wins. Every branch that can see a closed
		// foreign switch answers "neither side is on" rather than "theirs", so the read-only column never
		// claims a capability is in use when nothing runs it.
		// 1. A parallel axis that blocks ours holds the capability on their side, whatever was chosen.
		// 2. A retirement row has no YaOpt implementation: the switch state is the whole status.
		// 3. Our option is hard locked off, so the foreign side keeps it - if it is still on.
		// 4. No implementation of ours at all: same reading.
		// 5. Their switch is on: either an open question (pickable) or theirs for good (not pickable).
		// 6. Their switch is off: ours when our option runs, otherwise neither side runs.
		private static RowStatus DeriveStatus(DuplicateCapability cap, OptimizationOption option,
			bool foreignOn, bool blocked, bool clickable)
		{
			if (blocked)
				return RowStatus.ParallelYield;

			if (cap.RetireForeign)
				return !foreignOn ? RowStatus.Neither
					: clickable ? RowStatus.Undecided : RowStatus.ForeignOwned;

			if (option != null && option.IsLockedOff)
				return foreignOn ? RowStatus.ForeignOwned : RowStatus.Neither;

			if (!SelfImplemented(cap, option))
				return foreignOn ? RowStatus.ForeignOwned : RowStatus.Neither;

			if (foreignOn)
				return clickable ? RowStatus.Undecided : RowStatus.ForeignOwned;

			return OursRunning(cap, option)
				? (Writable(cap) ? RowStatus.SelfByWrite : RowStatus.SelfOwned)
				: RowStatus.Neither;
		}

		/// <summary>True when the row names a YaOpt implementation, either an option or a built-in helper.</summary>
		private static bool SelfImplemented(DuplicateCapability cap, OptimizationOption option)
		{
			return option != null || !string.IsNullOrEmpty(cap.SelfPatch);
		}

		/// <summary>True when our implementation would run right now; a built-in row has no option to ask.</summary>
		private static bool OursRunning(DuplicateCapability cap, OptimizationOption option)
		{
			return option != null
				? DuplicateResolver.OurSideRuns(cap)
				: !string.IsNullOrEmpty(cap.SelfPatch);
		}

		/// <summary>True when this row has a foreign switch that answering "ours" would write off.</summary>
		private static bool Writable(DuplicateCapability cap)
		{
			return cap.WritesField && cap.ForeignFields != null && cap.ForeignFields.Length > 0;
		}

		private string AxisName(GppParallelAxis axis)
		{
			switch (axis)
			{
				case GppParallelAxis.PawnTick:
					return _axisPawnTick;
				case GppParallelAxis.WorkScan:
					return _axisWorkScan;
				case GppParallelAxis.Render:
					return _axisRender;
				case GppParallelAxis.PawnComp:
					return _axisPawnComp;
				case GppParallelAxis.MapPost:
					return _axisMapPost;
				default:
					return string.Empty;
			}
		}

		private static string BadgeText(OptimizationCategory category)
		{
			string key;
			switch (category)
			{
				case OptimizationCategory.Fps:
					key = "YaOpt.Setting.Tab.Fps";
					break;
				case OptimizationCategory.Tps:
					key = "YaOpt.Setting.Tab.Tps";
					break;
				case OptimizationCategory.Misc:
					key = "YaOpt.Setting.Tab.Misc";
					break;
				default:
					key = "YaOpt.Setting.Tab.Main";
					break;
			}
			return "【" + key.Translate().ToString() + "】";
		}

		private static string RowText(DuplicateCapability cap, string suffix)
		{
			return ("YaOpt.Duplicate.Row." + cap.Key + "." + suffix).Translate().ToString();
		}

		/// <summary>
		/// Row text that names the foreign side, filling <c>{0}</c> with the resolved foreign label.
		/// </summary>
		/// <remarks>
		/// Only used where the row declares <see cref="DuplicateCapability.ForeignLabelKey"/>: the other
		/// rows' templates carry no placeholder, and passing one through <c>Format</c> would break on a
		/// stray brace in a translation. For a naming row the placeholder is filled with the same name the
		/// label on the row shows, so the two cannot disagree.
		/// </remarks>
		private static string RowText(DuplicateCapability cap, string suffix, string foreignLabel)
		{
			if (string.IsNullOrEmpty(cap.ForeignLabelKey))
				return RowText(cap, suffix);

			var template = ("YaOpt.Duplicate.Row." + cap.Key + "." + suffix).Translate().ToString();
			try
			{
				return string.Format(template, foreignLabel);
			}
			catch (FormatException)
			{
				// A translation with an unbalanced brace: show it verbatim rather than throw while drawing.
				return template;
			}
		}

		private string BuildTip(DuplicateCapability cap, bool foreignOn, string foreignLabel)
		{
			var tip = RowText(cap, "Tip", foreignLabel);
			// The sentence describes a finished state, so it belongs on the row only while the switch it
			// talks about really is closed; a row that is still asking has not been retired yet.
			if (cap.RetireForeign && !foreignOn)
				tip += "\n" + _retireClosed;
			var fields = cap.ForeignFields;
			if (fields != null && fields.Length > 0)
				tip += "\n" + "YaOpt.Duplicate.TipField".Translate(string.Join(" / ", fields)).ToString();
			return tip;
		}

		private static bool ForeignAnyOn(IForeignToggle foreign, DuplicateCapability cap)
		{
			var fields = cap.ForeignFields;
			if (foreign == null || fields == null || fields.Length == 0)
				return false;
			for (var i = 0; i < fields.Length; i++)
			{
				if (foreign.TryReadOn(fields[i], out var on) && on)
					return true;
			}
			return false;
		}

		private static string StatusText(RowStatus status)
		{
			switch (status)
			{
				case RowStatus.SelfOwned:
					return "YaOpt.Duplicate.Status.SelfOwned".Translate().ToString();
				case RowStatus.SelfByWrite:
					return "YaOpt.Duplicate.Status.SelfByWrite".Translate().ToString();
				case RowStatus.ParallelYield:
					return "YaOpt.Duplicate.Status.ParallelYield".Translate().ToString();
				case RowStatus.Undecided:
					return "YaOpt.Duplicate.Status.Undecided".Translate().ToString();
				case RowStatus.Neither:
					return "YaOpt.Duplicate.Status.Neither".Translate().ToString();
				default:
					return "YaOpt.Duplicate.Status.ForeignOwned".Translate().ToString();
			}
		}

		public override void DoWindowContents(Rect inRect)
		{
			// Belt and braces around the guard the resolver applies when it opens this window: a program
			// state change while the window is up would otherwise leave a modal that pauses a colony and
			// writes foreign switches at the one moment the writes cannot work.
			if (Current.ProgramState == ProgramState.Playing
				|| LongEventHandler.AnyEventNowOrWaiting
				|| YaOptGlobal.IsMultiplayer)
			{
				Close();
				return;
			}

			Text.Font = GameFont.Medium;
			Widgets.Label(new Rect(0f, 0f, inRect.width, TitleHeight), _title);
			Text.Font = GameFont.Small;

			// Measured rather than assumed: the intro names the other mod and localises, so two lines here
			// and one there must not push the column headings over the table on a narrow window.
			var introHeight = Mathf.Max(IntroLineHeight, Text.CalcHeight(_intro, inRect.width));
			Widgets.Label(new Rect(0f, TitleHeight, inRect.width, introHeight), _intro);

			Text.Font = GameFont.Tiny;
			var hintHeight = Mathf.Max(IntroLineHeight, Text.CalcHeight(_suppressHint, inRect.width));
			GUI.color = ForeignColor;
			Widgets.Label(new Rect(0f, TitleHeight + introHeight, inRect.width, hintHeight), _suppressHint);
			GUI.color = Color.white;
			Text.Font = GameFont.Small;

			_headY = TitleHeight + introHeight + hintHeight + 2f;
			var listTop = _headY + ColumnHeadHeight;
			var listRect = new Rect(0f, listTop, inRect.width,
				Mathf.Max(60f, inRect.height - listTop - FooterHeight));
			var scrollbarWidth = GUI.skin != null && GUI.skin.verticalScrollbar != null
				? GUI.skin.verticalScrollbar.fixedWidth
				: 24f;
			var width = Mathf.Max(200f, listRect.width - scrollbarWidth);

			ComputeColumns(width);
			DrawColumnHeadings(width);

			var contentHeight = _rows.Count * (RowHeight + RowGap);
			if (_anyBlocked)
				contentHeight += _parallelSectionHeight;
			var view = new Rect(0f, 0f, width, contentHeight);
			Widgets.BeginScrollView(listRect, ref _scroll, view);

			var y = 0f;
			// The banner explains why the blocked rows sit on the other side, so it belongs directly above
			// the read-only block instead of above the questions the player is here to answer.
			var bannerDrawn = !_anyBlocked;
			for (var i = 0; i < _rows.Count; i++)
			{
				if (!bannerDrawn && !_rows[i].Clickable)
				{
					y = DrawParallelSection(width, y);
					_parallelSectionHeight = y;
					bannerDrawn = true;
				}

				DrawRow(_rows[i], new Rect(0f, y, width, RowHeight), width);
				y += RowHeight + RowGap;
			}

			if (!bannerDrawn)
			{
				y = DrawParallelSection(width, y);
				_parallelSectionHeight = y;
			}

			Widgets.EndScrollView();

			DrawFooter(inRect);
		}

		/// <summary>
		/// Shares the width between the three columns proportionally. Fixed widths would sum past a small
		/// window's width - the title would take a negative share, and the status column would put its radios
		/// off the right edge - so every column gets a proportional slice with a floor, and the title takes
		/// whatever is left, keeping a visible minimum.
		/// </summary>
		private void ComputeColumns(float width)
		{
			_statusColumnWidth = Mathf.Clamp(width * 0.32f, 200f, StatusWidth);
			_foreignColumnWidth = Mathf.Clamp(width * 0.2f, 80f, ForeignWidth);
			_titleWidth = Mathf.Max(80f,
				width - BadgeWidth - 6f - _foreignColumnWidth - _statusColumnWidth);
		}

		private void DrawColumnHeadings(float width)
		{
			var headY = _headY;
			var titleRect = new Rect(BadgeWidth + 6f, headY, _titleWidth, ColumnHeadHeight);
			var foreignRect = new Rect(width - _foreignColumnWidth - _statusColumnWidth, headY,
				_foreignColumnWidth, ColumnHeadHeight);
			var statusRect = new Rect(width - _statusColumnWidth, headY, _statusColumnWidth, ColumnHeadHeight);

			Text.Font = GameFont.Tiny;
			Text.Anchor = TextAnchor.MiddleCenter;
			Widgets.Label(titleRect, _colSelf);
			Widgets.Label(foreignRect, _colForeign);
			Widgets.Label(statusRect, _colStatus);
			Text.Anchor = TextAnchor.UpperLeft;
			Text.Font = GameFont.Small;
		}

		private void DrawRow(Row row, Rect rect, float width)
		{
			if (Mouse.IsOver(rect))
				Widgets.DrawHighlight(rect);

			Widgets.DrawLineHorizontal(0f, rect.y + RowHeight - 1f, width, SeparatorColor);

			var titleRect = new Rect(BadgeWidth + 6f, rect.y, _titleWidth, RowHeight);
			var foreignRect = new Rect(width - _foreignColumnWidth - _statusColumnWidth, rect.y,
				_foreignColumnWidth, RowHeight);
			var statusRect = new Rect(width - _statusColumnWidth, rect.y, _statusColumnWidth, RowHeight);

			Text.Anchor = TextAnchor.MiddleCenter;
			Text.Font = GameFont.Tiny;
			Widgets.Label(new Rect(0f, rect.y, BadgeWidth, RowHeight), row.Badge);

			Text.Anchor = TextAnchor.MiddleLeft;
			Text.Font = GameFont.Small;
			var prevColor = GUI.color;
			if (row.Title == _noOption)
				GUI.color = DisabledColor;
			Widgets.Label(titleRect, row.Title);
			GUI.color = prevColor;

			// One line with an ellipsis: their labels run to three wrapped lines in English, and a fixed
			// row height would cut the last one off. The full wording is in the row tooltip.
			Text.Font = GameFont.Tiny;
			GUI.color = ForeignColor;
			Widgets.LabelEllipses(foreignRect, row.ForeignLabel);
			GUI.color = Color.white;
			Text.Font = GameFont.Small;

			if (row.Clickable)
				DrawRadios(row, statusRect);
			else
			{
				Text.Anchor = TextAnchor.MiddleRight;
				Widgets.Label(statusRect, row.StatusText);
			}

			Text.Anchor = TextAnchor.UpperLeft;
			TooltipHandler.TipRegion(rect, new TipSignal(row.Tip));
		}

		private void DrawRadios(Row row, Rect rect)
		{
			var cell = (rect.width - 16f) / 3f;
			DrawRadio(row, new Rect(rect.x, rect.y, cell, rect.height), DuplicateOwner.Self, row.LabelSelf);
			DrawRadio(row, new Rect(rect.x + cell + 8f, rect.y, cell, rect.height),
				DuplicateOwner.Foreign, row.LabelForeign);
			DrawRadio(row, new Rect(rect.x + (cell + 8f) * 2f, rect.y, cell, rect.height),
				DuplicateOwner.Contested, row.LabelUndecided);
		}

		/// <summary>
		/// One radio. The whole cell is clickable, so a click on the label counts too; the button sits on the
		/// cell's right edge and the labels stay short enough not to reach it.
		/// </summary>
		private static void DrawRadio(Row row, Rect rect, DuplicateOwner owner, string label)
		{
			if (!Widgets.RadioButtonLabeled(rect, label, row.Selection == owner, false))
				return;
			row.Selection = owner;
		}

		private float DrawParallelSection(float width, float y)
		{
			// Measured, not assumed: both sentences are long in English and wrap at a small window width,
			// and a 18 px band would cut them in half.
			var ruleHeight = Mathf.Max(18f, Text.CalcHeight(_parallelRule, width));
			Widgets.Label(new Rect(0f, y, width, ruleHeight), _parallelRule);
			y += ruleHeight + 4f;

			var holdHeight = Mathf.Max(18f, Text.CalcHeight(_parallelHold, width));
			Widgets.Label(new Rect(0f, y, width, holdHeight), _parallelHold);
			y += holdHeight + 4f;

			if (Widgets.ButtonText(new Rect(0f, y, Mathf.Min(320f, width), 28f), _parallelDisable))
			{
				// Turning their parallel off re-queues every held capability; the resolver reopens this
				// window with those rows live instead of showing a stale "blocked" state.
				if (DuplicateResolver.DisableForeignParallel())
					Close();
				else
					Messages.Message("YaOpt.Message.ParallelOffFailed".Translate(GppToggle.GppModName),
						MessageTypeDefOf.NegativeEvent, false);
			}
			y += 32f;

			Widgets.DrawLineHorizontal(0f, y, width);
			return y + RowGap;
		}

		private void DrawFooter(Rect inRect)
		{
			var clickable = 0;
			for (var i = 0; i < _rows.Count; i++)
			{
				if (_rows[i].Clickable)
					clickable++;
			}

			// Three bulk buttons, so a player who wants one answer everywhere does not have to click every
			// row. They only move the radio selection; Apply still commits, so a bulk answer can be reviewed
			// first. "Later" exists because this window cannot be cancelled: it is the whole-table form of
			// the per-row "later", not a second way to leave.
			// Their width gives way first on a small window, so the row never runs off the left edge.
			const float buttonsHeight = 34f;
			var bulkWidth = Mathf.Max(0f, Mathf.Min(132f, (inRect.width - 190f - 24f) / 3f));
			var buttonsY = inRect.height - buttonsHeight - 8f;
			var applyRect = new Rect(inRect.width - 190f, buttonsY, 190f, buttonsHeight);
			var laterRect = new Rect(applyRect.x - 8f - bulkWidth, buttonsY, bulkWidth, buttonsHeight);
			var foreignRect = new Rect(laterRect.x - 8f - bulkWidth, buttonsY, bulkWidth, buttonsHeight);
			var selfRect = new Rect(foreignRect.x - 8f - bulkWidth, buttonsY, bulkWidth, buttonsHeight);

			var footerTop = inRect.height - FooterHeight;
			var leftWidth = Mathf.Max(0f, selfRect.x - 8f);

			Text.Font = GameFont.Small;
			var suppress = _suppress;
			// Full width, and near-text so the box lands right after the label: the button row below leaves
			// only ~150 px on the left at the smallest allowed window, which would cut this label in half.
			Widgets.CheckboxLabeled(new Rect(0f, footerTop + 2f, inRect.width, 24f),
				_suppressLabel, ref suppress, placeCheckboxNearText: true);
			if (suppress != _suppress)
				_suppress = suppress;

			// Tiny, and only the table total: the count of answerable rows is already on the Apply button,
			// so repeating the restart note from the intro here would be the second copy of one sentence.
			Text.Font = GameFont.Tiny;
			GUI.color = ForeignColor;
			Widgets.Label(new Rect(0f, buttonsY + 9f, leftWidth, 18f), _summaryCount);
			GUI.color = Color.white;
			Text.Font = GameFont.Small;

			if (clickable > 0)
			{
				if (Widgets.ButtonText(selfRect, _allSelf))
					SetAll(DuplicateOwner.Self);
				if (Widgets.ButtonText(foreignRect, _allForeign))
					SetAll(DuplicateOwner.Foreign);
				if (Widgets.ButtonText(laterRect, _allLater))
					SetAll(DuplicateOwner.Contested);
			}

			// Nothing answerable means no question: this table was opened on purpose from the settings page,
			// so the only honest action is leaving. "Apply (0)" would promise a decision that is not there,
			// and the bulk buttons would all do nothing.
			var applyLabel = clickable > 0 ? _applyKey.Translate(clickable).ToString() : _closeLabel;
			if (Widgets.ButtonText(applyRect, applyLabel))
			{
				Apply();
			}
		}

		/// <summary>
		/// Sets every answerable row to one answer. Read-only rows keep their state: they have no answer to
		/// give, and moving their unseen selection would only make the bulk button lie.
		/// </summary>
		private void SetAll(DuplicateOwner owner)
		{
			for (var i = 0; i < _rows.Count; i++)
			{
				if (_rows[i].Clickable)
					_rows[i].Selection = owner;
			}
		}

		private void Apply()
		{
			var choices = new List<DuplicateChoice>(_rows.Count);
			for (var i = 0; i < _rows.Count; i++)
			{
				var row = _rows[i];
				if (!row.Clickable)
					continue;

				choices.Add(new DuplicateChoice
				{
					Capability = row.Cap,
					Owner = row.Selection
				});
			}

			var settings = YaOptGlobal.Settings;
			var suppressChanged = false;
			if (settings != null && settings.SuppressDuplicateDialog != _suppress)
			{
				settings.SuppressDuplicateDialog = _suppress;
				suppressChanged = true;
			}

			// The batch writes the settings file only when it changed something itself, so the suppression
			// switch asks it to persist even when every row went out as "later".
			DuplicateResolver.ApplyChoices(choices, suppressChanged);
			Close();
		}
	}
}
