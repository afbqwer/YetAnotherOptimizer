using System;
using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Settings
{
	/// <summary>
	/// Compatibility-check window: one row per shared capability, the waiting ones pickable, the rest
	/// shown read-only with their current status. One Apply commits every answer at once.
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
	/// outside OnGUI. Read-only rows never reach that batch: only rows the resolver queued for an answer
	/// are pickable.
	/// </para>
	/// <para>
	/// Rows whose capability sits on a parallel axis are marked at the top. Their "let us run" radio is
	/// greyed out while that axis is on, because our caches are written for the serial tick; the banner
	/// offers the one way through, which is turning their parallel options off.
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

			/// <summary>The foreign side takes the method over; report only, nothing to write.</summary>
			ReportOnlyTakenOver,

			/// <summary>No settled owner yet; waiting for the player's decision. Only appears on a pickable row.</summary>
			Undecided,

			/// <summary>Version-forced off; shown only in a settings tooltip, never in this list.</summary>
			VersionForcedOff
		}

		/// <summary>Everything the window needs about one capability, resolved once at construction.</summary>
		private sealed class Row
		{
			internal DuplicateCapability Cap;
			internal DuplicateOwner Selection;
			internal RowStatus Status;
			internal bool Blocked;
			internal bool Clickable;
			internal bool HasOption;
			internal string Badge;
			internal string Title;
			internal string ForeignLabel;
			internal string Tip;
			internal string StatusText;
			internal string LabelSelf;
			internal string LabelForeign;
			internal string LabelUndecided;
		}

		// Layout constants. The offline preview renders the same numbers so the two match.
		private const float WindowWidth = 980f;
		private const float WindowHeight = 680f;
		private const float Padding = 12f;
		private const float TitleHeight = 30f;
		private const float IntroHeight = 18f;
		private const float ColumnHeadHeight = 22f;
		private const float FooterHeight = 46f;
		private const float RowHeight = 36f;
		private const float RowGap = 6f;
		private const float BadgeWidth = 48f;
		private const float ForeignWidth = 180f;
		private const float StatusWidth = 280f;

		private static readonly Color ForeignColor = new Color(1f, 1f, 1f, 0.75f);
		private static readonly Color DisabledColor = new Color(1f, 1f, 1f, 0.4f);
		private static readonly Color SeparatorColor = new Color(1f, 1f, 1f, 0.08f);

		private readonly List<Row> _rows = new List<Row>(23);

		private Vector2 _scroll;

		private bool _anyBlocked;

		// Shell strings resolved once; the locale cannot change while the window is open.
		private string _title;
		private string _intro;
		private string _colSelf;
		private string _colForeign;
		private string _colStatus;
		private string _applyHint;
		private string _applyKey;
		private string _allSelf;
		private string _allForeign;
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
			_colSelf = "YaOpt.Duplicate.ColumnSelf".Translate().ToString();
			_colForeign = "YaOpt.Duplicate.ColumnForeign".Translate(GppToggle.GppModName).ToString();
			_colStatus = "YaOpt.Duplicate.Column.Choose".Translate().ToString();
			_applyHint = "YaOpt.Duplicate.ApplyHint".Translate().ToString();
			_allSelf = "YaOpt.Duplicate.SelectAllSelf".Translate().ToString();
			_allForeign = "YaOpt.Duplicate.SelectAllForeign".Translate().ToString();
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
			_parallelAxisTip = "YaOpt.Duplicate.ParallelAxisTip".Translate().ToString();
			_retireClosed = "YaOpt.Duplicate.RetireClosed".Translate().ToString();

			var labelSelf = "YaOpt.Duplicate.ChooseSelf".Translate().ToString();
			var labelRetire = "YaOpt.Duplicate.ChooseRetire".Translate().ToString();
			var labelForeign = "YaOpt.Duplicate.ChooseForeign".Translate().ToString();
			var labelUndecided = "YaOpt.Duplicate.ChooseUndecided".Translate().ToString();

			for (var i = 0; i < caps.Length; i++)
			{
				var cap = caps[i];
				var option = settings?.FindOption(cap.SelfSettingId);
				var saved = settings?.GetDuplicateChoice(cap.Name);
				var foreignOn = ForeignAnyOn(foreign, cap);
				var blocked = GppParallel.Blocks(cap.ParallelAxis);
				var clickable = pendingSet.Contains(cap.Name);
				// Only rows the player can actually change are drawn. A row that is handed over, yielded,
				// hard-locked or already settled has no answer to give, so showing it would be a status line
				// in a window that only accepts decisions. Those states stay in the settings panel notes.
				if (!clickable)
					continue;
				var status = DeriveStatus(cap, option, saved, foreignOn, blocked, clickable);

				string title;
				if (option != null)
					title = option.Name.Translate().ToString();
				else if (!string.IsNullOrEmpty(cap.SelfPatch))
					title = RowText(cap, "SelfName") + " · " + _selfBuiltin;
				else
					title = _noOption;

				var foreignLabel = RowText(cap, "Foreign");
				if (title != _noOption && title.Trim() == foreignLabel.Trim())
					foreignLabel = foreignLabel + _sameName;

				var tip = BuildTip(cap);
				if (blocked && cap.ParallelAxis != GppParallelAxis.None)
					tip += "\n" + _parallelAxisTip.Translate(AxisName(cap.ParallelAxis)).ToString();

				var row = new Row
				{
					Cap = cap,
					Selection = saved.HasValue ? saved.Value : cap.DefaultOwner,
					Status = status,
					Blocked = blocked,
					Clickable = clickable,
					HasOption = option != null,
					Badge = BadgeText(option != null ? option.Category : cap.Category),
					Title = title,
					ForeignLabel = foreignLabel,
					Tip = tip,
					StatusText = StatusText(status),
					LabelSelf = cap.RetireForeign ? labelRetire : labelSelf,
					LabelForeign = labelForeign,
					LabelUndecided = labelUndecided
				};
				_rows.Add(row);
				_anyBlocked |= blocked;
			}

			_summaryCount = "YaOpt.Duplicate.Summary.Count".Translate(_rows.Count).ToString();
		}

		public override Vector2 InitialSize => new Vector2(WindowWidth, WindowHeight);

		// Status derivation order, top to bottom; an earlier rule wins:
		// 1. A parallel axis that blocks ours holds the capability on their side.
		// 2. A TakenOver row is handed to the foreign mod at runtime; report only.
		// 3. Our option is hard locked off, so the foreign side keeps it.
		// 4. A retirement row has no YaOpt implementation: its action is writing the foreign switch off.
		// 5. A saved choice settles the row: Self (by field when one exists), Foreign, or Contested.
		// 6. Default owner is Foreign.
		// 7. Writable field and theirs is currently on: no settled owner yet.
		// 8. Remaining rows: ours (by field when one exists).
		// "Undecided" is only drawn on a pickable row; a row that cannot be answered here falls back to
		// the owner its real switch state describes. A row with neither an option nor a SelfPatch has no
		// YaOpt implementation, so it never reads "ours".
		private static RowStatus DeriveStatus(DuplicateCapability cap, OptimizationOption option,
			DuplicateOwner? saved, bool foreignOn, bool blocked, bool clickable)
		{
			var selfImpl = option != null || !string.IsNullOrEmpty(cap.SelfPatch);

			if (blocked && cap.ParallelAxis != GppParallelAxis.None)
				return RowStatus.ParallelYield;

			if (cap.Relation == DuplicateRelation.TakenOver)
				return RowStatus.ReportOnlyTakenOver;

			if (cap.LockedByCounterpart || (option != null && option.IsLockedOff))
				return RowStatus.ForeignOwned;

			if (cap.RetireForeign)
			{
				// A retirement row has no YaOpt implementation. Its only action is writing the foreign
				// switch off; once that answer is saved the switch is closed and the capability reads as
				// theirs, never as ours.
				if (saved.HasValue)
				{
					switch (saved.Value)
					{
						case DuplicateOwner.Foreign:
						case DuplicateOwner.Self:
							return RowStatus.ForeignOwned;
						case DuplicateOwner.Contested:
							return clickable ? RowStatus.Undecided : RowStatus.ForeignOwned;
						default:
							return RowStatus.ForeignOwned;
					}
				}
				return foreignOn && clickable ? RowStatus.Undecided : RowStatus.ForeignOwned;
			}

			if (saved.HasValue)
			{
				switch (saved.Value)
				{
					case DuplicateOwner.Foreign:
						return RowStatus.ForeignOwned;
					case DuplicateOwner.Contested:
						return clickable ? RowStatus.Undecided : RowStatus.ForeignOwned;
					default:
						if (!selfImpl)
							return RowStatus.ForeignOwned;
						return cap.WritesField ? RowStatus.SelfByWrite : RowStatus.SelfOwned;
				}
			}

			if (cap.DefaultOwner == DuplicateOwner.Foreign)
				return RowStatus.ForeignOwned;

			if (cap.WritesField && foreignOn)
				return clickable ? RowStatus.Undecided : RowStatus.ForeignOwned;

			if (!selfImpl)
				return RowStatus.ForeignOwned;

			return cap.WritesField ? RowStatus.SelfByWrite : RowStatus.SelfOwned;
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
					return "parPawnComps";
				case GppParallelAxis.MapPost:
					return "parMapPost";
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

		private string BuildTip(DuplicateCapability cap)
		{
			var tip = RowText(cap, "Tip");
			if (cap.RetireForeign)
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
			string key;
			switch (status)
			{
				case RowStatus.SelfOwned:
					key = "YaOpt.Duplicate.Status.SelfOwned";
					break;
				case RowStatus.SelfByWrite:
					key = "YaOpt.Duplicate.Status.SelfByWrite";
					break;
				case RowStatus.ForeignOwned:
					key = "YaOpt.Duplicate.Status.ForeignOwned";
					break;
				case RowStatus.ParallelYield:
					key = "YaOpt.Duplicate.Status.ParallelYield";
					break;
				case RowStatus.ReportOnlyTakenOver:
					key = "YaOpt.Duplicate.Status.ReportOnlyTakenOver";
					break;
				case RowStatus.Undecided:
					key = "YaOpt.Duplicate.Status.Undecided";
					break;
				default:
					key = "YaOpt.Duplicate.Status.VersionForcedOff";
					break;
			}
			return key.Translate().ToString();
		}

		public override void DoWindowContents(Rect inRect)
		{
			Text.Font = GameFont.Medium;
			Widgets.Label(new Rect(0f, 0f, inRect.width, TitleHeight), _title);
			Text.Font = GameFont.Small;

			Widgets.Label(new Rect(0f, TitleHeight, inRect.width, IntroHeight), _intro);

			var listTop = TitleHeight + IntroHeight + 4f;
			var listRect = new Rect(0f, listTop + ColumnHeadHeight, inRect.width,
				inRect.height - listTop - ColumnHeadHeight - FooterHeight);
			var scrollbarWidth = GUI.skin != null && GUI.skin.verticalScrollbar != null
				? GUI.skin.verticalScrollbar.fixedWidth
				: 24f;
			var width = listRect.width - scrollbarWidth;

			DrawColumnHeadings(width);

			var view = new Rect(0f, 0f, width, _rows.Count * (RowHeight + RowGap));
			Widgets.BeginScrollView(listRect, ref _scroll, view);

			var y = 0f;
			if (_anyBlocked)
				y = DrawParallelSection(width, y);

			for (var i = 0; i < _rows.Count; i++)
			{
				DrawRow(_rows[i], new Rect(0f, y, width, RowHeight), width);
				y += RowHeight + RowGap;
			}

			Widgets.EndScrollView();

			DrawFooter(inRect);
		}

		private void DrawColumnHeadings(float width)
		{
			var headY = TitleHeight + IntroHeight + 2f;
			var titleRect = new Rect(BadgeWidth + 6f, headY, width - BadgeWidth - 6f - ForeignWidth - StatusWidth, ColumnHeadHeight);
			var foreignRect = new Rect(width - ForeignWidth - StatusWidth, headY, ForeignWidth, ColumnHeadHeight);
			var statusRect = new Rect(width - StatusWidth, headY, StatusWidth, ColumnHeadHeight);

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

			var titleRect = new Rect(BadgeWidth + 6f, rect.y,
				width - BadgeWidth - 6f - ForeignWidth - StatusWidth, RowHeight);
			var foreignRect = new Rect(width - ForeignWidth - StatusWidth, rect.y, ForeignWidth, RowHeight);
			var statusRect = new Rect(width - StatusWidth, rect.y, StatusWidth, RowHeight);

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

			Text.Font = GameFont.Tiny;
			GUI.color = ForeignColor;
			Widgets.Label(foreignRect, row.ForeignLabel);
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
			DrawRadio(row, new Rect(rect.x + cell + 8f, rect.y, cell, rect.height), DuplicateOwner.Foreign, row.LabelForeign);
			DrawRadio(row, new Rect(rect.x + (cell + 8f) * 2f, rect.y, cell, rect.height),
				DuplicateOwner.Contested, row.LabelUndecided);
		}

		private void DrawRadio(Row row, Rect rect, DuplicateOwner owner, string label)
		{
			var disabled = row.Blocked;
			var prev = GUI.color;
			if (disabled)
				GUI.color = DisabledColor;

			if (Widgets.RadioButton(rect.x, rect.y + (RowHeight - 22f) / 2f, row.Selection == owner) && !disabled)
				row.Selection = owner;

			Widgets.Label(new Rect(rect.x + 26f, rect.y, rect.width - 26f, RowHeight), label);
			GUI.color = prev;
		}

		private float DrawParallelSection(float width, float y)
		{
			Widgets.Label(new Rect(0f, y, width, 18f), _parallelRule);
			y += 22f;

			Widgets.Label(new Rect(0f, y, width, 18f), _parallelHold);
			y += 22f;

			if (Widgets.ButtonText(new Rect(0f, y, Mathf.Min(320f, width), 28f), _parallelDisable))
			{
				// Turning their parallel off re-queues every held capability; closing here lets the resolver
				// reopen the window with those rows live instead of showing a stale "blocked" state.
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
			var y = inRect.height - FooterHeight + 8f;
			var clickable = 0;
			for (var i = 0; i < _rows.Count; i++)
			{
				if (_rows[i].Clickable)
					clickable++;
			}

			// Two bulk buttons, so a player who wants one side everywhere does not have to click every row.
			// They only move the radio selection; Apply still commits, so a bulk answer can be reviewed first.
			const float bulkWidth = 132f;
			var applyRect = new Rect(inRect.width - 190f, y, 190f, 34f);
			var foreignRect = new Rect(applyRect.x - 8f - bulkWidth, y, bulkWidth, 34f);
			var selfRect = new Rect(foreignRect.x - 8f - bulkWidth, y, bulkWidth, 34f);

			Text.Font = GameFont.Tiny;
			Widgets.Label(new Rect(0f, y + 6f, selfRect.x - 8f, 30f), _summaryCount + "  " + _applyHint);
			Text.Font = GameFont.Small;

			if (Widgets.ButtonText(selfRect, _allSelf))
				SetAll(DuplicateOwner.Self);
			if (Widgets.ButtonText(foreignRect, _allForeign))
				SetAll(DuplicateOwner.Foreign);

			if (Widgets.ButtonText(applyRect, _applyKey.Translate(clickable).ToString()))
			{
				Apply();
			}
		}

		/// <summary>Sets every drawn row to one side. Blocked rows are not drawn, so they cannot be touched.</summary>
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

			DuplicateResolver.ApplyChoices(choices);
			Close();
		}
	}
}
