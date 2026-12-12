using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Settings
{
	/// <summary>
	/// Asks about every shared capability in one window: one row per capability, one Apply for all answers.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Shown from <see cref="DuplicateResolver.Tick"/> only after the game is running: a window cannot be
	/// opened from a static constructor (no UI loop, <see cref="Scribe.mode"/> still loading, localization
	/// table not ready). It closes only through Apply, so "decide later" stays a recorded answer instead of a
	/// dismissed dialog.
	/// </para>
	/// <para>
	/// The window never decides anything itself; <see cref="DuplicateResolver.ApplyChoices"/> performs the
	/// writes and queues one re-patch for the whole batch, which keeps every side effect on the main thread
	/// outside OnGUI.
	/// </para>
	/// <para>
	/// Rows whose capability sits on a parallel axis are grouped in a section at the top. Their "let us run"
	/// radio is greyed out while that axis is on, because our caches are written for the serial tick; the
	/// section offers the one way through, which is turning their parallel options off.
	/// </para>
	/// </remarks>
	internal sealed class DuplicateChoiceDialog : Window
	{
		/// <summary>Everything the window needs about one capability, measured once per width.</summary>
		private sealed class Row
		{
			internal DuplicateCapability Cap;
			internal DuplicateOwner Selection;
			internal bool Blocked;
			internal string SelfName;
			internal string Title;
			internal float Height;
		}

		private const float RowGap = 10f;

		private const float RadioLine = 26f;

		private readonly List<Row> _rows = new List<Row>(8);

		private Vector2 _scroll;

		private float _contentHeight;

		private bool _anyBlocked;

		internal DuplicateChoiceDialog(IReadOnlyList<DuplicateCapability> capabilities)
		{
			forcePause = true;
			absorbInputAroundWindow = true;
			closeOnCancel = false;
			doCloseX = false;
			onlyOneOfTypeAllowed = true;
			layer = WindowLayer.Dialog;

			var settings = YaOptGlobal.Settings;
			for (var i = 0; i < capabilities.Count; i++)
			{
				var cap = capabilities[i];
				if (cap == null)
					continue;

				var option = settings?.FindOption(cap.SelfSettingId);
				var selfName = option != null
					? option.Name.Translate().ToString()
					: "YaOpt.Duplicate.NoSelfName".Translate().ToString();
				var blocked = GppParallel.Blocks(cap.ParallelAxis);

				_rows.Add(new Row
				{
					Cap = cap,
					// While their workers run there is one honest answer, so it is the one shown as selected.
					Selection = blocked ? DuplicateOwner.Foreign : cap.DefaultOwner,
					Blocked = blocked,
					SelfName = selfName,
					Title = "YaOpt.Duplicate.RowTitle".Translate(selfName, cap.Target).ToString()
				});
				_anyBlocked |= blocked;
			}
		}

		public override Vector2 InitialSize => new Vector2(980f, 680f);

		public override void DoWindowContents(Rect inRect)
		{
			Text.Font = GameFont.Medium;
			Widgets.Label(new Rect(0f, 0f, inRect.width, 34f),
				"YaOpt.Duplicate.Title".Translate(GppToggle.GppModName).ToString());
			Text.Font = GameFont.Small;

			var listRect = new Rect(0f, 40f, inRect.width, inRect.height - 40f - 46f);
			var width = listRect.width - 20f;

			Measure(width);

			var view = new Rect(0f, 0f, width, _contentHeight);
			Widgets.BeginScrollView(listRect, ref _scroll, view);

			var y = 0f;
			if (_anyBlocked)
				y = DrawParallelSection(width, y);

			for (var i = 0; i < _rows.Count; i++)
			{
				var row = _rows[i];
				DrawRow(row, new Rect(0f, y, width, row.Height), width);
				y += row.Height + RowGap;
			}

			Widgets.EndScrollView();

			DrawFooter(inRect);
		}

		/// <summary>
		/// Row heights depend on the rationale, which wraps differently per row width, so they are measured
		/// with the same calls the draw pass makes instead of being fixed numbers.
		/// </summary>
		private void Measure(float width)
		{
			var total = 0f;
			if (_anyBlocked)
				total += ParallelSectionHeight(width) + RowGap;

			for (var i = 0; i < _rows.Count; i++)
			{
				var row = _rows[i];
				var y = 0f;
				y += Text.CalcHeight(row.Title, width) + 2f;
				y += Text.CalcHeight(SelfLine(row), width) + Text.CalcHeight(row.Cap.SelfParameters, width) + 2f;
				y += Text.CalcHeight(ForeignLine(row), width) + Text.CalcHeight(ForeignParameters(row), width) + 2f;
				y += Text.CalcHeight(DefaultLine(row), width) + 2f;
				y += Text.CalcHeight(EffectLine(row), width) + 4f;
				if (row.Blocked)
					y += Text.CalcHeight(BlockedLine(), width) + 2f;
				y += RadioLine;
				row.Height = y;
				total += row.Height + RowGap;
			}

			_contentHeight = total + 8f;
		}

		private string SelfLine(Row row)
		{
			return row.Cap.RetireForeign
				? "YaOpt.Duplicate.RetireSelf".Translate().ToString()
				: "YaOpt.Duplicate.Self".Translate(row.SelfName, row.Cap.SelfPatch).ToString();
		}

		private string ForeignLine(Row row)
		{
			return "YaOpt.Duplicate.Foreign".Translate(GppToggle.GppModName, row.Cap.ForeignFeature).ToString();
		}

		private string ForeignParameters(Row row)
		{
			var field = string.IsNullOrEmpty(row.Cap.ForeignField) ? null : row.Cap.ForeignField;
			return field == null
				? row.Cap.ForeignParameters
				: field + " - " + row.Cap.ForeignParameters;
		}

		private string DefaultLine(Row row)
		{
			// A retirement row has no side of ours to recommend, so it names the action instead of an owner.
			if (row.Cap.RetireForeign)
				return "YaOpt.Duplicate.RetireDefault".Translate(row.Cap.Rationale).ToString();

			var recommended = row.Cap.DefaultOwner == DuplicateOwner.Foreign ? GppToggle.GppModName : row.SelfName;
			return "YaOpt.Duplicate.Default".Translate(recommended, row.Cap.Rationale).ToString();
		}

		private string EffectLine(Row row)
		{
			return (row.Cap.Surgical || row.Cap.RetireForeign) && !string.IsNullOrEmpty(row.Cap.ForeignField)
				? "YaOpt.Duplicate.Effect".Translate(GppToggle.GppModName, row.Cap.ForeignField).ToString()
				: "YaOpt.Duplicate.NoWrite".Translate(GppToggle.GppModName).ToString();
		}

		private static string BlockedLine()
		{
			return "YaOpt.Duplicate.ParallelBlocked".Translate().ToString();
		}

		private float ParallelSectionHeight(float width)
		{
			return Text.CalcHeight(ParallelRuleText(), width) + 6f
				+ Text.CalcHeight(ParallelHoldText(), width) + 8f
				+ 30f;
		}

		private static string ParallelRuleText()
		{
			return "YaOpt.Duplicate.ParallelRule".Translate().ToString();
		}

		private static string ParallelHoldText()
		{
			return "YaOpt.Duplicate.Parallel".Translate(GppToggle.GppModName, GppParallel.Describe()).ToString();
		}

		private float DrawParallelSection(float width, float y)
		{
			var rule = ParallelRuleText();
			var height = Text.CalcHeight(rule, width);
			Widgets.Label(new Rect(0f, y, width, height), rule);
			y += height + 4f;

			var hold = ParallelHoldText();
			height = Text.CalcHeight(hold, width);
			Widgets.Label(new Rect(0f, y, width, height), hold);
			y += height + 6f;

			if (Widgets.ButtonText(new Rect(0f, y, Mathf.Min(360f, width), 30f),
				"YaOpt.Duplicate.ParallelDisable".Translate(GppToggle.GppModName).ToString()))
			{
				// Turning their parallel off re-queues every held capability; closing here lets the resolver
				// reopen the window with those rows live instead of showing a stale "blocked" state.
				if (DuplicateResolver.DisableForeignParallel())
					Close();
				else
					Messages.Message("YaOpt.Message.ParallelOffFailed".Translate(GppToggle.GppModName),
						MessageTypeDefOf.NegativeEvent, false);
			}
			y += 34f;

			Widgets.DrawLineHorizontal(0f, y, width);
			return y + 6f;
		}

		private void DrawRow(Row row, Rect rect, float width)
		{
			var y = rect.y;

			Text.Font = GameFont.Small;
			GUI.color = Color.white;
			var height = Text.CalcHeight(row.Title, width);
			Widgets.Label(new Rect(0f, y, width, height), row.Title);
			y += height + 2f;

			height = Text.CalcHeight(SelfLine(row), width);
			Widgets.Label(new Rect(0f, y, width, height), SelfLine(row));
			y += height;
			height = Text.CalcHeight(row.Cap.SelfParameters, width);
			Widgets.Label(new Rect(8f, y, width - 8f, height), row.Cap.SelfParameters);
			y += height + 2f;

			height = Text.CalcHeight(ForeignLine(row), width);
			Widgets.Label(new Rect(0f, y, width, height), ForeignLine(row));
			y += height;
			height = Text.CalcHeight(ForeignParameters(row), width);
			Widgets.Label(new Rect(8f, y, width - 8f, height), ForeignParameters(row));
			y += height + 2f;

			height = Text.CalcHeight(DefaultLine(row), width);
			Text.Font = GameFont.Tiny;
			Widgets.Label(new Rect(0f, y, width, height), DefaultLine(row));
			Text.Font = GameFont.Small;
			y += height + 2f;

			height = Text.CalcHeight(EffectLine(row), width);
			Widgets.Label(new Rect(0f, y, width, height), EffectLine(row));
			y += height + 4f;

			if (row.Blocked)
			{
				var blocked = BlockedLine();
				height = Text.CalcHeight(blocked, width);
				var prev = GUI.color;
				GUI.color = new Color(1f, 0.85f, 0.6f);
				Widgets.Label(new Rect(0f, y, width, height), blocked);
				GUI.color = prev;
				y += height + 2f;
			}

			DrawRadios(row, new Rect(0f, y, width, RadioLine));

			var lineY = rect.y + rect.height;
			Widgets.DrawLineHorizontal(0f, lineY, width);
		}

		private void DrawRadios(Row row, Rect rect)
		{
			var cell = (rect.width - 16f) / 3f;
			DrawRadio(row, new Rect(0f, rect.y, cell, rect.height), DuplicateOwner.Self,
				row.Cap.RetireForeign
					? "YaOpt.Duplicate.ChooseRetire".Translate().ToString()
					: "YaOpt.Duplicate.ChooseSelf".Translate().ToString());
			DrawRadio(row, new Rect(cell + 8f, rect.y, cell, rect.height), DuplicateOwner.Foreign,
				"YaOpt.Duplicate.ChooseForeign".Translate().ToString());
			DrawRadio(row, new Rect((cell + 8f) * 2f, rect.y, cell, rect.height), DuplicateOwner.Contested,
				"YaOpt.Duplicate.ChooseUndecided".Translate().ToString());
		}

		private void DrawRadio(Row row, Rect rect, DuplicateOwner owner, string label)
		{
			var disabled = owner == DuplicateOwner.Self && row.Blocked;
			var prev = GUI.color;
			if (disabled)
				GUI.color = new Color(1f, 1f, 1f, 0.4f);

			if (Widgets.RadioButton(rect.x, rect.y + 3f, row.Selection == owner) && !disabled)
				row.Selection = owner;

			Widgets.Label(new Rect(rect.x + 26f, rect.y + 4f, rect.width - 26f, rect.height), label);
			GUI.color = prev;
		}

		private void DrawFooter(Rect inRect)
		{
			var y = inRect.height - 38f;

			Text.Font = GameFont.Tiny;
			Widgets.Label(new Rect(0f, y + 4f, inRect.width - 200f, 30f),
				"YaOpt.Duplicate.ApplyHint".Translate().ToString());
			Text.Font = GameFont.Small;

			if (Widgets.ButtonText(new Rect(inRect.width - 190f, y, 190f, 34f),
				"YaOpt.Duplicate.Apply".Translate(_rows.Count).ToString()))
			{
				Apply();
			}
		}

		private void Apply()
		{
			var choices = new List<DuplicateChoice>(_rows.Count);
			for (var i = 0; i < _rows.Count; i++)
			{
				choices.Add(new DuplicateChoice
				{
					Capability = _rows[i].Cap,
					Owner = _rows[i].Selection
				});
			}

			DuplicateResolver.ApplyChoices(choices);
			Close();
		}
	}
}
