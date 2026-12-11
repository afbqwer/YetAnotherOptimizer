using UnityEngine;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Settings
{
	/// <summary>
	/// Asks once, per capability, who should own a feature YaOpt and another mod both implement.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Shown from <see cref="DuplicateResolver.Tick"/> only after the game is running: a window cannot be
	/// opened from a static constructor (no UI loop, <see cref="Scribe.mode"/> still loading, localization
	/// table not ready). The window closes only through one of its buttons, so "undecided" is a recorded
	/// answer rather than a dismissed dialog.
	/// </para>
	/// <para>
	/// The dialog never decides anything itself; <see cref="DuplicateResolver.SetChoice"/> performs the
	/// write and queues the re-patch, which keeps every side effect on the main thread outside OnGUI.
	/// </para>
	/// <para>
	/// When the other mod's parallel ticks are running, choosing our side is not a silent yes: the body
	/// gains the parallel paragraph and the "let us run" button becomes a confirmation that offers to turn
	/// their parallel axes off first. Insisting anyway records the capability as contested.
	/// </para>
	/// </remarks>
	internal sealed class DuplicateChoiceDialog : Window
	{
		private readonly DuplicateCapability _capability;

		private readonly bool _parallelBlocked;

		private Vector2 _scroll;

		private bool _confirming;

		internal DuplicateChoiceDialog(DuplicateCapability capability)
			: this(capability, false)
		{
		}

		internal DuplicateChoiceDialog(DuplicateCapability capability, bool parallelBlocked)
		{
			_capability = capability;
			_parallelBlocked = parallelBlocked;
			forcePause = true;
			absorbInputAroundWindow = true;
			closeOnCancel = false;
			doCloseX = false;
			onlyOneOfTypeAllowed = true;
			layer = WindowLayer.Dialog;
		}

		public override Vector2 InitialSize =>
			new Vector2(820f, _parallelBlocked || _confirming ? 600f : 520f);

		public override void DoWindowContents(Rect inRect)
		{
			var cap = _capability;
			var settings = YaOptGlobal.Settings;
			var option = settings?.FindOption(cap.SelfSettingId);

			Text.Font = GameFont.Medium;
			Widgets.Label(new Rect(0f, 0f, inRect.width, 40f),
				"YaOpt.Duplicate.Title".Translate(GppToggle.GppModName).ToString());
			Text.Font = GameFont.Small;

			var bodyRect = new Rect(0f, 46f, inRect.width, inRect.height - 46f - 46f);
			// Tall enough for the longest rationale, so the scrollbar is always usable instead of
			// clipping the reason the player is being asked to weigh.
			var view = new Rect(0f, 0f, bodyRect.width - 20f, 1300f);
			Widgets.BeginScrollView(bodyRect, ref _scroll, view);

			var listing = new Listing_Standard();
			listing.Begin(view);

			var selfName = option?.Name?.Translate().ToString() ?? cap.SelfSettingId;
			listing.Label("YaOpt.Duplicate.Self".Translate(selfName).ToString());
			listing.Label(cap.SelfPatch);
			listing.Label(cap.SelfParameters);
			listing.GapLine();

			listing.Label("YaOpt.Duplicate.Foreign".Translate(GppToggle.GppModName, cap.ForeignFeature).ToString());
			if (!string.IsNullOrEmpty(cap.ForeignField))
				listing.Label(cap.ForeignField + " — " + cap.ForeignParameters);
			else
				listing.Label(cap.ForeignParameters);
			listing.Label("YaOpt.Duplicate.Target".Translate(cap.Target).ToString());
			listing.GapLine();

			var recommended = cap.DefaultOwner == DuplicateOwner.Foreign
				? GppToggle.GppModName
				: selfName;
			listing.Label("YaOpt.Duplicate.Default".Translate(recommended, cap.Rationale).ToString());
			listing.Gap();

			if (_parallelBlocked)
			{
				// E3, stated in the dialog itself so the rule is not buried in the design document.
				listing.Label("YaOpt.Duplicate.Parallel".Translate(
					GppToggle.GppModName, GppParallel.Describe()).ToString());
				listing.Label("YaOpt.Duplicate.ParallelWarning".Translate(selfName).ToString());
				listing.GapLine();
			}

			if (cap.Surgical && !string.IsNullOrEmpty(cap.ForeignField))
			{
				listing.Label("YaOpt.Duplicate.Effect".Translate(
					GppToggle.GppModName, cap.ForeignField).ToString());
			}
			else
			{
				listing.Label("YaOpt.Duplicate.NoWrite".Translate(GppToggle.GppModName).ToString());
			}

			listing.Gap();
			listing.Label("YaOpt.Duplicate.UndecidedHint".Translate().ToString());

			listing.End();
			Widgets.EndScrollView();

			var y = inRect.height - 38f;

			if (_confirming)
			{
				DrawContestButtons(cap, inRect.width, y);
				return;
			}

			var width = (inRect.width - 20f) / 3f;
			if (Widgets.ButtonText(new Rect(0f, y, width, 34f),
				"YaOpt.Duplicate.ChooseSelf".Translate().ToString()))
			{
				if (_parallelBlocked)
					_confirming = true;
				else
					Choose(cap, DuplicateOwner.Self);
			}
			if (Widgets.ButtonText(new Rect(width + 10f, y, width, 34f),
				"YaOpt.Duplicate.ChooseForeign".Translate().ToString()))
			{
				Choose(cap, DuplicateOwner.Foreign);
			}
			if (Widgets.ButtonText(new Rect((width + 10f) * 2f, y, width, 34f),
				"YaOpt.Duplicate.ChooseUndecided".Translate().ToString()))
			{
				Choose(cap, DuplicateOwner.Contested);
			}
		}

		/// <summary>
		/// The three outcomes of insisting on our side while their workers are running: turn their parallel
		/// off first (we then own it), keep theirs (recorded as contested), or step back.
		/// </summary>
		private void DrawContestButtons(DuplicateCapability cap, float width, float y)
		{
			var third = (width - 20f) / 3f;

			if (Widgets.ButtonText(new Rect(0f, y, third, 34f),
				"YaOpt.Duplicate.ParallelDisable".Translate(GppToggle.GppModName).ToString()))
			{
				if (DuplicateResolver.DisableForeignParallel())
					DuplicateResolver.SetChoice(cap, DuplicateOwner.Self);
				else
					DuplicateResolver.RecordParallelContest(cap);
				Close();
			}

			if (Widgets.ButtonText(new Rect(third + 10f, y, third, 34f),
				"YaOpt.Duplicate.ParallelKeep".Translate().ToString()))
			{
				DuplicateResolver.RecordParallelContest(cap);
				Close();
			}

			if (Widgets.ButtonText(new Rect((third + 10f) * 2f, y, third, 34f),
				"YaOpt.Duplicate.ParallelBack".Translate().ToString()))
			{
				_confirming = false;
			}
		}

		private void Choose(DuplicateCapability cap, DuplicateOwner choice)
		{
			DuplicateResolver.SetChoice(cap, choice);
			Close();
		}
	}
}
