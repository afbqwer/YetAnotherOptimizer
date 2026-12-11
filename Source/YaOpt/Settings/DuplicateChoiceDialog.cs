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
	/// table not ready). The window closes only through one of its three buttons, so "undecided" is a
	/// recorded answer rather than a dismissed dialog.
	/// </para>
	/// <para>
	/// The dialog never decides anything itself; <see cref="DuplicateResolver.SetChoice"/> performs the
	/// write and queues the re-patch, which keeps every side effect on the main thread outside OnGUI.
	/// </para>
	/// </remarks>
	internal sealed class DuplicateChoiceDialog : Window
	{
		private readonly DuplicateCapability _capability;

		private Vector2 _scroll;

		internal DuplicateChoiceDialog(DuplicateCapability capability)
		{
			_capability = capability;
			forcePause = true;
			absorbInputAroundWindow = true;
			closeOnCancel = false;
			doCloseX = false;
			onlyOneOfTypeAllowed = true;
			layer = WindowLayer.Dialog;
		}

		public override Vector2 InitialSize => new Vector2(780f, 520f);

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
			var view = new Rect(0f, 0f, bodyRect.width - 20f, 1200f);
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

			var width = (inRect.width - 20f) / 3f;
			var y = inRect.height - 38f;
			if (Widgets.ButtonText(new Rect(0f, y, width, 34f),
				"YaOpt.Duplicate.ChooseSelf".Translate().ToString()))
			{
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

		private void Choose(DuplicateCapability cap, DuplicateOwner choice)
		{
			DuplicateResolver.SetChoice(cap, choice);
			Close();
		}
	}
}
