using RimWorld;
using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using Verse;
using YaOpt.Defines;
using YaOpt.Helpers;
using YaOpt.Patches;
using YaOpt.Prepatch;

namespace YaOpt.Settings
{
	public class SettingsPanel
	{
		internal readonly YaOptSettings _settings;

		private enum SettingsTab
		{
			Main,
			Fps,
			Tps,
			Misc
		}

		private SettingsTab _selectedTab = SettingsTab.Main;
		private Vector2 _optionScrollPos = Vector2.zero;
		private Vector2 _descTextScrollPos = Vector2.zero;
		private float _optionViewHeight;
		private OptimizationCategory _categoryFilter = OptimizationCategory.Any;
		private OptimizationOption _lastMouseOverOption = null;
		private Window _lastWindow = null;
		private string _showingDesc = string.Empty;

		/// <summary>Resolved once, because the row that owns it is hovered every frame while the pointer sits on it.</summary>
		private string _dialogSwitchDesc = null;

		private bool _checkOptionChanged = false;

		/// <summary>
		/// Handed to <see cref="Listing_Standard"/> so it can cull rows outside the scroll viewport.
		/// Built once because the listing is rebuilt on every redraw.
		/// </summary>
		private readonly Func<Vector2> _optionScrollPosGetter;

		/// <summary>
		/// Vanilla search box above the list. The page has well over a hundred rows, so finding one by
		/// name beats any grouping once the player knows what they are looking for.
		/// </summary>
		private readonly QuickSearchWidget _search = new QuickSearchWidget();

		/// <summary>
		/// Rows of the current page after the tab filter, the show test and the search box. Rebuilt
		/// every frame because <see cref="OptimizationOption.ShouldShow"/> follows live option state,
		/// and shared by the draw loop, the group header counts and the search box's red state so the
		/// three cannot disagree within a frame.
		/// </summary>
		private readonly List<OptimizationOption> _visibleOptions = new List<OptimizationOption>(256);

		/// <summary>
		/// Handed to the search box so a filter change can rewind the list. Cached because
		/// <see cref="QuickSearchWidget.OnGUI"/> takes a delegate and the box is drawn every frame.
		/// </summary>
		private readonly Action _onSearchChanged;

		/// <summary>
		/// Translated group headers, indexed by subcategory. Rebuilt only when markers are invalidated,
		/// which is where a language change lands.
		/// </summary>
		private readonly Dictionary<OptimizationSubCategory, string> _subCategoryTexts =
			new Dictionary<OptimizationSubCategory, string>(32);

		private int _subCategoryTextRevision = -1;

		public SettingsPanel(YaOptSettings settings)
		{
			_settings = settings;
			_optionScrollPosGetter = () => _optionScrollPos;
			_onSearchChanged = OnSearchChanged;
		}

		/// <summary>
		/// A new filter can only shorten the list, so the old offset would show a blank band.
		/// </summary>
		private void OnSearchChanged()
		{
			_optionScrollPos = Vector2.zero;
			_descTextScrollPos = Vector2.zero;
		}

		public void Draw(Rect inRect)
		{
			var currentWindow = Find.WindowStack.currentlyDrawnWindow;
			if (_lastWindow != currentWindow)
			{
				_lastWindow = currentWindow;
				_optionScrollPos = Vector2.zero;
				_descTextScrollPos = Vector2.zero;
				_lastMouseOverOption = null;
				_showingDesc = string.Empty;
				_search.Reset();
				// A different window, so the language may have changed and every cached label is stale.
				YaOptGlobal.InvalidateMarkers();
				// Foreign-patch state is read once as the window opens rather than every frame: the pass
				// walks dozens of Harmony patch tables and probes types that are absent on most installs,
				// and GPP or Overclock only change a feature from their own window, which closes this one.
				Patcher.RefreshSettingsCompatibility();
			}

			var tabHeader = inRect;
			tabHeader.y += 35f;

			var tabBody = tabHeader;
			tabBody.height -= 40f;
			Widgets.DrawMenuSection(tabBody);

			var list = new List<TabRecord>
			{
				new TabRecord("YaOpt.Setting.Tab.Main".Translate(), delegate
				{
					_optionScrollPos = Vector2.zero;
					_descTextScrollPos = Vector2.zero;
					_lastMouseOverOption = null;
					_showingDesc = string.Empty;
					_categoryFilter = OptimizationCategory.Any;
					_selectedTab = SettingsTab.Main;
				}, _selectedTab == SettingsTab.Main),
				new TabRecord("YaOpt.Setting.Tab.Fps".Translate(), delegate
				{
					_optionScrollPos = Vector2.zero;
					_descTextScrollPos = Vector2.zero;
					_lastMouseOverOption = null;
					_showingDesc = string.Empty;
					_categoryFilter = OptimizationCategory.Fps;
					_selectedTab = SettingsTab.Fps;
				}, _selectedTab == SettingsTab.Fps),
				new TabRecord("YaOpt.Setting.Tab.Tps".Translate(), delegate
				{
					_optionScrollPos = Vector2.zero;
					_descTextScrollPos = Vector2.zero;
					_lastMouseOverOption = null;
					_showingDesc = string.Empty;
					_categoryFilter = OptimizationCategory.Tps;
					_selectedTab = SettingsTab.Tps;
				}, _selectedTab == SettingsTab.Tps),
				new TabRecord("YaOpt.Setting.Tab.Misc".Translate(), delegate
				{
					_optionScrollPos = Vector2.zero;
					_descTextScrollPos = Vector2.zero;
					_lastMouseOverOption = null;
					_showingDesc = string.Empty;
					_categoryFilter = OptimizationCategory.Misc;
					_selectedTab = SettingsTab.Misc;
				}, _selectedTab == SettingsTab.Misc),
			};
			TabDrawer.DrawTabs(tabHeader, list);
			DrawPage(tabBody.ContractedBy(10));

			if (_checkOptionChanged)
			{
				if (!YaOptGlobal.AnyOptionChanged())
				{
					_checkOptionChanged = false;
				}
				else
				{
					var messageRect = new Rect(inRect.x + 5, inRect.yMax + 5, inRect.width * 0.4f, 50);
					Text.Font = GameFont.Tiny;
					Widgets.Label(messageRect, "YaOpt.Setting.Message.RequireReload".Translate());
					Text.Font = GameFont.Small;
				}
			}
		}

		private void DrawPage(Rect inRect)
		{
			// Collect the page's rows first: the search box, the group header counts and the draw loop
			// all have to agree on what is visible, and the search box paints itself red only after it
			// knows nothing matched.
			CollectVisibleOptions();

			inRect.SplitVertically(inRect.width * 0.6f, out var leftRect, out var rightRect);

			Widgets.DrawLineVertical(leftRect.xMax - 5f, leftRect.yMin, leftRect.height);
			leftRect = leftRect.ContractedBy(0, 5);
			leftRect.width -= 25;
			// The compatibility question window opens by itself on the main menu, so its "do not ask again"
			// switch has to live somewhere the player can reach later. It is drawn inside the listing, right
			// under the diagnostic output row, so it reads as part of the page rather than as a control
			// floating above the search box.
			leftRect.SplitHorizontally(24f, out var searchRect, out leftRect);
			leftRect.yMin += 6f;
			_search.OnGUI(searchRect, _onSearchChanged);
			var viewRect = new Rect(0, 0, leftRect.width - 25, _optionViewHeight);
			Widgets.BeginScrollView(leftRect, ref _optionScrollPos, viewRect, true);
			// The bounding rect and scroll position getter are what makes Listing_Standard.BoundingRectCached
			// resolve, which every row cull in this listing and in the post-draw widgets depends on. The
			// rect is view-relative, not screen-relative: rows lay out from y 0 and the visible band starts
			// at the scroll offset.
			var listing = new Listing_Standard(new Rect(0f, 0f, leftRect.width, leftRect.height),
				_optionScrollPosGetter)
			{
				verticalSpacing = 4f,
				maxOneColumn = true,
				ColumnWidth = viewRect.width * 0.93f
			};
			listing.Begin(viewRect);
			// The page's first group never prints a header, because the tab already names it.
			var lastCategory = _selectedTab == SettingsTab.Main
				? OptimizationCategory.Main
				: _categoryFilter;
			OptimizationSubCategory lastSubCategory = OptimizationSubCategory.None;
			if (CompatibilityChecker.HasProblem)
			{
				leftRect.SplitHorizontally(35f, out var btnRect, out leftRect);
				if (listing.ButtonText("YaOpt.Setting.Button.AutoFixCompatibility".Translate()))
				{
					// Change the options
					CompatibilityChecker.Check(true, true, true, true);
					// Check again
					CompatibilityChecker.Check(false, false, false, true);
					if (CompatibilityChecker.HasProblem)
					{
						Messages.Message("YaOpt.Message.CompatibilityFixFailed".Translate(),
							null, MessageTypeDefOf.CautionInput, false);
					}
					else
					{
						Messages.Message("YaOpt.Message.CompatibilityFixSucceed".Translate(),
							null, MessageTypeDefOf.SilentInput, false);
					}
				}
			}
			var options = _visibleOptions;
			var drewDialogSwitch = false;
			for (var i = 0; i < options.Count; i++)
			{
				var option = options[i];

				// Compare the category and the subcategory value, not their translated text: the page has
				// more than a hundred rows and every one of them used to resolve three translations per redraw.
				if (lastCategory != option.Category)
				{
					lastCategory = option.Category;
					lastSubCategory = OptimizationSubCategory.None;
					var cateText = GetCategoryText(option.Category);
					if (!string.IsNullOrWhiteSpace(cateText))
					{
						Text.Font = GameFont.Medium;
						DrawLabel(listing, $"<b>{cateText}</b>");
						Text.Font = GameFont.Small;
					}
				}

				if (lastSubCategory != option.SubCategory)
				{
					lastSubCategory = option.SubCategory;
					var subText = GetSubCategoryText(option.SubCategory);
					if (!string.IsNullOrWhiteSpace(subText))
					{
						listing.Gap(listing.verticalSpacing);
						// The count is what tells the player how much a group is worth looking at, and
						// the scan stops at the group's end, so one pass over the page covers every header.
						DrawLabel(listing, $"<b>{subText}</b>  <color=#7F7F7F>{GroupCount(i)}</color>");
					}
				}
				DrawOption(listing, option);

				// Directly under the diagnostic output switch, which closes the Main page's last group.
				if (ReferenceEquals(option, _settings.DebugOutput))
				{
					DrawDialogSwitchRow(listing);
					drewDialogSwitch = true;
				}
			}
			// The search box can filter that row out; on the Main tab the switch still has to be there,
			// because it is the only way back from "do not ask again".
			if (!drewDialogSwitch && _selectedTab == SettingsTab.Main)
				DrawDialogSwitchRow(listing);
			if (_search.filter.Active && options.Count == 0)
			{
				listing.Gap(listing.verticalSpacing);
				DrawLabel(listing, "YaOpt.Setting.Search.NoMatch".Translate());
			}
			listing.End();
			Widgets.EndScrollView();
			if (Event.current.type == EventType.Layout)
			{
				_optionViewHeight = listing.CurHeight;
			}

			Rect drawRect;
			string btnKeyEnable;
			string btnKeyDisable;
			string btnKeyReset;
			OptimizationCategory category;
			switch (_selectedTab)
			{
				case SettingsTab.Main:
					btnKeyEnable = "YaOpt.Setting.Button.EnableAll";
					btnKeyDisable = "YaOpt.Setting.Button.DisableAll";
					btnKeyReset = "YaOpt.Setting.Button.ResetDefaults";
					category = OptimizationCategory.Any;
					break;
				case SettingsTab.Fps:
					btnKeyEnable = "YaOpt.Setting.Button.EnableAllFps";
					btnKeyDisable = "YaOpt.Setting.Button.DisableAllFps";
					btnKeyReset = "YaOpt.Setting.Button.ResetDefaultsFps";
					category = OptimizationCategory.Fps;
					break;
				case SettingsTab.Tps:
					btnKeyEnable = "YaOpt.Setting.Button.EnableAllTps";
					btnKeyDisable = "YaOpt.Setting.Button.DisableAllTps";
					btnKeyReset = "YaOpt.Setting.Button.ResetDefaultsTps";
					category = OptimizationCategory.Tps;
					break;
				case SettingsTab.Misc:
					btnKeyEnable = "YaOpt.Setting.Button.EnableAllMisc";
					btnKeyDisable = "YaOpt.Setting.Button.DisableAllMisc";
					btnKeyReset = "YaOpt.Setting.Button.ResetDefaultsMisc";
					category = OptimizationCategory.Misc;
					break;
				default:
					throw new ArgumentOutOfRangeException();
			}
			// The label has to name the action the click will take, so the direction is decided
			// before the button is drawn and reused by the handler. Recomputing it inside the
			// handler could disagree with the text if the frame in between changed an option.
			var enableAll = ShouldBulkEnable(category);
			var btnTextToggle = (enableAll ? btnKeyEnable : btnKeyDisable).Translate();
			var btnTextReset = btnKeyReset.Translate();
			rightRect.SplitHorizontally(rightRect.height - 35f, out rightRect, out drawRect);
			if (Widgets.ButtonText(drawRect.ContractedBy(30, 2.5f), btnTextToggle))
			{
				SetAllOption(enableAll, category);
			}
			rightRect.SplitHorizontally(rightRect.height - 35f, out rightRect, out drawRect);
			if (Widgets.ButtonText(drawRect.ContractedBy(30, 2.5f), btnTextReset))
			{
				ResetAllOption(category);
			}

			rightRect = rightRect.ContractedBy(10);
			Widgets.LabelScrollable(rightRect, _showingDesc, ref _descTextScrollPos, true, false, true);
		}

		/// <summary>
		/// The page's one row that is not an optimization option: whether the shared-capability window may
		/// open on its own, plus a way to ask for it once more. Both live here as well as inside that window,
		/// because the window is exactly what a suppressed player never sees again. Drawn through the listing
		/// like any other row, directly under the diagnostic output switch, and carrying a small button
		/// underneath: a stored answer keeps the window from coming back on its own, so re-asking has to be
		/// possible without first changing a setting.
		/// </summary>
		private void DrawDialogSwitchRow(Listing_Standard listing)
		{
			var suppress = _settings.SuppressDuplicateDialog;
			var label = "YaOpt.Setting.General.SuppressDuplicateDialog".Translate().ToString();
			DrawCheckboxLabeled(listing, label, suppress, false, out var mouseOver, out var result);
			if (mouseOver)
			{
				_lastMouseOverOption = null;
				if (_dialogSwitchDesc == null)
					_dialogSwitchDesc = "YaOpt.Setting.General.SuppressDuplicateDialog.Desc".Translate().ToString();
				_showingDesc = _dialogSwitchDesc;
			}
			if (result != suppress)
			{
				_settings.SuppressDuplicateDialog = result;
				// Turning the question back on has to drop both the stored signature and the "scan already
				// ran this session" marker; either one alone leaves the window closed until something else
				// changes.
				if (!result)
				{
					_settings.ClearDuplicatePromptSignature();
					DuplicateResolver.ResetMenuScan();
				}
			}
			listing.Gap(listing.verticalSpacing);

			var rect = listing.GetRect(24f);
			rect.width = Mathf.Min(rect.width, 190f);
			if (Widgets.ButtonText(rect, "YaOpt.Setting.Button.RecheckDuplicates".Translate()))
			{
				// Also clears the "do not ask again" switch: a forced open that the suppression filter
				// would drop on the next frame is a button that does nothing.
				_settings.ClearDuplicatePromptSignature();
				_settings.SuppressDuplicateDialog = false;
				DuplicateResolver.RequestPrompt();
				Messages.Message("YaOpt.Message.RecheckQueued".Translate(),
					MessageTypeDefOf.NeutralEvent, false);
			}
			listing.Gap(listing.verticalSpacing);
		}

		/// <summary>
		/// Draws a label through the listing while keeping the row spacing unconditional. <see
		/// cref="Listing_Standard.Label(string, float, TipSignal?)"/> returns before its own <c>Gap</c> when
		/// the row is culled, which would shrink the page height every time a header scrolls out of view.
		/// </summary>
		private static void DrawLabel(Listing_Standard listing, TaggedString text)
		{
			var label = text.Resolve();
			Rect rect = listing.GetRect(Text.CalcHeight(label, listing.ColumnWidth));
			var viewport = listing.BoundingRectCached;
			if (!viewport.HasValue || rect.Overlaps(viewport.Value))
				Widgets.Label(rect, label);
			listing.Gap(listing.verticalSpacing);
		}

		private void DrawOption(Listing_Standard listing, OptimizationOption option)
		{
			var label = RowLabel(listing, option, out var height);
			var hasConflict = CompatibilityDefines.TryGetConflict(option.SettingId, out var conflictKind);
			var enabled = option.Enabled;
			// Only a hard ban locks the checkbox; a detected patch only lowers the default.
			var disabledByDef = option.IsLockedOff ||
								(hasConflict && conflictKind == ConflictKind.Ban);
			DrawCheckboxLabeled(listing, label, enabled, disabledByDef, out var mouseOver, out var result,
				0f, height);
			if (mouseOver && _lastMouseOverOption != option)
			{
				MouseOverOption(option);
			}
			if (result != enabled && !disabledByDef)
			{
				option.SetByPlayer(result);
				CheckIfOptionChanged();
			}
			// The sub panels take layout space whether they are visible or not, so they always run. Their
			// own widgets cull the drawing through the same listing bounding rect.
			if (option.FuncPostDraw != null)
				option.FuncPostDraw(this, listing, option);
			listing.Gap(listing.verticalSpacing);
		}

		/// <summary>
		/// Returns the row label and the height the listing has to reserve for it, both cached on the
		/// option. The text only changes when a marker changes and the height only changes with it or with
		/// the column width, so a scrolled frame rebuilds and measures nothing.
		/// </summary>
		private string RowLabel(Listing_Standard listing, OptimizationOption option, out float height)
		{
			var revision = YaOptGlobal.MarkerRevision;
			if (option._labelRevision == revision && option._labelWidth == listing.ColumnWidth)
			{
				height = option._labelHeight;
				return option._label;
			}

			var label = BuildLabel(option);
			// Measured while the row font is Small, which is what the checkbox draws with. CalcHeight runs
			// the color tags through a regex, so it is the part worth caching.
			var measured = Text.CalcHeight(label, listing.ColumnWidth);
			option._label = label;
			option._labelHeight = measured;
			option._labelWidth = listing.ColumnWidth;
			option._labelRevision = revision;
			height = measured;
			return label;
		}

		private string BuildLabel(OptimizationOption option)
		{
			var label = option.Name.Translate().ToString();
			var hasNoteS = !string.IsNullOrWhiteSpace(option.NoteStability);
			var hasNoteC = !string.IsNullOrWhiteSpace(option.NoteCompatibility);
			var hasNoteMT = !string.IsNullOrWhiteSpace(option.NoteMultithread);
			// Free patches and injected fields are installed at load time, so their options only
			// change after a restart.
			var requiresRestart = option.RequiresRestart;
			// A ban (specific mod) and a patch conflict (default off) share one marker and tooltip.
			var hasConflict = CompatibilityDefines.TryGetConflict(option.SettingId, out var conflictKind);
			// Mark the options that are enabled but could not be installed this session, so the
			// player sees it without having to hover.
			var isSkipped = option == _settings.OptFastListerRemove &&
							ListerThingsHelper.FastRemoveConflict != null;
			// An inert beauty or deterioration rewrite counts as skipped too: the checkbox is on, the
			// patch is not. The same goes for a load-time body replacement that failed its shape check.
			var isBlocked = (option == _settings.OptBeautyFastPath &&
							!string.IsNullOrEmpty(BeautyFastPath.FailReason)) ||
							(option == _settings.OptDeteriorationFastPath &&
							!string.IsNullOrEmpty(DeteriorationFastPath.FailReason)) ||
							(option == _settings.OptFastCurToil && option.Enabled &&
							!PrepatcherState.JobDriverCurToilPatched);
			// A sub-path can be closed by a foreign patch while the option itself stays usable.
			var hasRuntimeSkip = !string.IsNullOrEmpty(option.RuntimeSkipReason);
			// The compatibility check speaks here too: the row may run while the other mod does as well.
			var hasArbitration = !string.IsNullOrEmpty(option.ArbitrationNote);
			if (hasNoteS || hasNoteC || hasNoteMT || hasConflict || isSkipped || isBlocked ||
				hasRuntimeSkip || hasArbitration || requiresRestart)
			{
				var sb = new StringBuilder(label);
				if (hasNoteS)
					sb.Append(" <color=#FF4040>[S]</color>");
				if (hasNoteC)
					sb.Append(" <color=#DEB0D0>[C]</color>");
				if (hasNoteMT)
					sb.Append(" <color=#0044FF>[MT]</color>");
				if (requiresRestart)
					sb.Append(" <color=#00AAFF>[R]</color>");
				if (hasConflict || isSkipped || isBlocked || hasRuntimeSkip || hasArbitration)
					sb.Append(" <color=#FF9020>[!]</color>");
				label = sb.ToString();
			}
			return label;
		}

		private static void DrawCheckboxLabeled(Listing_Standard listing, string label,
			bool isChecked, bool isDisabled, out bool mouseOver, out bool result, float widthOffset = 0,
			float height = 0)
		{
			// A culled row reports its value back unchanged, so the caller cannot mistake "not drawn" for
			// "the player unticked it".
			mouseOver = false;
			result = isChecked;
			// The option rows pass their cached height; the few labels built inline here are plain
			// translated text, so measuring them costs nothing extra.
			if (height <= 0f)
				height = Text.CalcHeight(label, listing.ColumnWidth);
			Rect rect = listing.GetRect(height);
			rect.width += widthOffset;
			// The caller adds the row spacing either way, so a culled row must not add a second one or the
			// list height would change as the row scrolls in.
			var viewport = listing.BoundingRectCached;
			if (viewport.HasValue && !rect.Overlaps(viewport.Value))
				return;
			if (Mouse.IsOver(rect))
			{
				Widgets.DrawHighlight(rect);
				mouseOver = true;
			}
			var enabled = isChecked;
			Widgets.CheckboxLabeled(rect, label, ref enabled, isDisabled);
			result = enabled;
		}

		private void MouseOverOption(OptimizationOption option)
		{
			_lastMouseOverOption = option;
			var sb = new StringBuilder();

			if (CompatibilityDefines.TryGetConflict(option.SettingId, out var kind, out var reasons))
			{
				if (kind == ConflictKind.Ban)
				{
					sb.Append("<color=#FF2020>")
						.Append("YaOpt.Setting.Note.Banned".Translate(reasons[0]))
						.AppendLine("</color>");
				}
				else
				{
					sb.Append("<color=#FF9020>")
						.Append("YaOpt.Setting.Note.DefaultOff".Translate())
						.AppendLine("</color>");
					for (var i = 0; i < reasons.Count; i++)
					{
						sb.Append("<color=#FF9020>")
							.Append("YaOpt.Setting.Note.ConflictItem".Translate(reasons[i]))
							.AppendLine("</color>");
					}
				}
			}

			if (!string.IsNullOrEmpty(option.RuntimeSkipReason))
			{
				sb.Append("<color=#FF9020>")
					.Append("YaOpt.Setting.Note.RuntimeSkip".Translate(option.RuntimeSkipReason))
					.AppendLine("</color>");
			}

			if (!string.IsNullOrEmpty(option.ArbitrationNote))
			{
				sb.Append("<color=#FF9020>")
					.Append("YaOpt.Setting.Note.Arbitration".Translate(option.ArbitrationNote))
					.AppendLine("</color>");
			}

			// Turns the option off in the player's eyes only when it really was skipped, not when
			// it is simply unchecked or not evaluated yet (FastRemoveConflict stays null then).
			if (option == _settings.OptFastListerRemove && ListerThingsHelper.FastRemoveConflict != null)
			{
				sb.Append("<color=#FF9020>");
				if (ListerThingsHelper.FastRemoveConflict.Length > 0)
					sb.Append("YaOpt.Setting.Note.FastListerRemove.Skipped"
						.Translate(ListerThingsHelper.FastRemoveConflict));
				else
					sb.Append("YaOpt.Setting.Note.FastListerRemove.SkippedUnknown".Translate());
				sb.AppendLine("</color>");
			}

			// The beauty rewrite decided once, at load, whether it can reproduce the stat's part list.
			// A refusal leaves the option usable but inert, so say so instead of going quiet.
			if (option == _settings.OptBeautyFastPath && !string.IsNullOrEmpty(BeautyFastPath.FailReason))
			{
				sb.Append("<color=#FF4040>")
					.Append("YaOpt.Setting.BeautyFastPath.Blocked".Translate())
					.AppendLine("</color>");
				sb.Append("<color=#FF4040>").Append(BeautyFastPath.FailReason).AppendLine("</color>");
			}

			// Same for the deterioration rewrite: a refused stat layout leaves the option enabled
			// while the patch stays inert.
			if (option == _settings.OptDeteriorationFastPath &&
				!string.IsNullOrEmpty(DeteriorationFastPath.FailReason))
			{
				sb.Append("<color=#FF4040>")
					.Append("YaOpt.Setting.DeteriorationFastPath.Blocked".Translate())
					.AppendLine("</color>");
				sb.Append("<color=#FF4040>").Append(DeteriorationFastPath.FailReason).AppendLine("</color>");
			}

			// A refused vanilla body shape leaves the CurToil replacement uninstalled while the
			// option stays enabled, so the row has to say it is running the vanilla fallback.
			if (option == _settings.OptFastCurToil && option.Enabled &&
				!PrepatcherState.JobDriverCurToilPatched)
			{
				sb.Append("<color=#FF4040>")
					.Append("YaOpt.Setting.Option.FastCurToil.Inactive".Translate())
					.AppendLine("</color>");
			}

			if (option.RequiresRestart)
			{
				sb.Append("<color=#00AAFF>")
					.Append("YaOpt.Setting.Note.RestartRequired".Translate())
					.AppendLine("</color>");
			}

			sb.AppendLine(option.Desc.Translate());

			if (!string.IsNullOrWhiteSpace(option.NoteStability))
			{
				sb.Append("\n\n").Append("<color=#FF4040>").Append("YaOpt.Setting.Note.Stability".Translate()).Append("\n")
					.Append(option.NoteStability.Translate()).Append("</color>");
			}

			if (!string.IsNullOrWhiteSpace(option.NoteCompatibility))
			{
				// Formatted with the foreign mod's runtime name: some compatibility notes name it through
				// {0} so a rename on their side cannot leave us quoting a title that no longer exists. The
				// rest of the corpus carries no placeholder, and string.Format leaves them untouched.
				sb.Append("\n\n").Append("<color=#DEB0D0>").Append("YaOpt.Setting.Note.Compatibility".Translate()).Append("\n")
					.Append(option.NoteCompatibility.Translate(GppToggle.GppModName)).Append("</color>");
			}

			if (!string.IsNullOrWhiteSpace(option.NoteSuggestion))
			{
				sb.Append("\n\n").Append("<color=#40C080>").Append("YaOpt.Setting.Note.Suggestion".Translate()).Append("\n")
					.Append(option.NoteSuggestion.Translate()).Append("</color>");
			}

			if (!string.IsNullOrWhiteSpace(option.NoteMultithread))
			{
				sb.Append("\n\n").Append("<color=#0044FF>").Append("YaOpt.Setting.Note.Multithread".Translate()).Append("\n")
					.Append(option.NoteMultithread.Translate()).Append("</color>");
			}
			_showingDesc = sb.ToString();
		}

		/// <summary>
		/// Fills <see cref="_visibleOptions"/> with the rows this page draws: the tab filter, the
		/// option's own show test, then the search box.
		/// </summary>
		private void CollectVisibleOptions()
		{
			_visibleOptions.Clear();
			var options = _settings.AllOptimizations;
			var searching = _search.filter.Active;
			for (var i = 0; i < options.Count; i++)
			{
				var option = options[i];
				if ((_categoryFilter & option.Category) <= 0 || !option.ShouldShow(_settings))
					continue;
				if (searching && !MatchesSearch(option))
					continue;
				_visibleOptions.Add(option);
			}
			// The red text in the box is the only signal that the filter, and not an empty page, hid
			// everything.
			_search.noResultsMatched = searching && _visibleOptions.Count == 0;
		}

		/// <summary>
		/// Whether a row matches the search box, building its searchable text once per language.
		/// </summary>
		/// <remarks>
		/// The row label is deliberately not searched: it carries the marker tags and only the name,
		/// which would miss the words a player actually remembers from the description. The group
		/// header is included, so typing a group name lists that whole group.
		/// </remarks>
		private bool MatchesSearch(OptimizationOption option)
		{
			var revision = YaOptGlobal.MarkerRevision;
			if (option._searchRevision != revision)
			{
				var sb = new StringBuilder();
				sb.Append(option.Name.Translate().ToString()).Append('\n')
					.Append(option.Desc.Translate().ToString()).Append('\n')
					.Append(GetSubCategoryText(option.SubCategory));
				option._searchText = sb.ToString();
				option._searchRevision = revision;
			}
			return _search.filter.Matches(option._searchText);
		}

		/// <summary>
		/// How many visible rows share the group that starts at <paramref name="index"/>. The page is
		/// sorted by category and then by group, so a group is one contiguous run: the scan stops at
		/// its end, and every header on a page costs one pass in total.
		/// </summary>
		private int GroupCount(int index)
		{
			var option = _visibleOptions[index];
			var count = 1;
			for (var i = index + 1; i < _visibleOptions.Count; i++)
			{
				var next = _visibleOptions[i];
				if (next.Category != option.Category || next.SubCategory != option.SubCategory)
					break;
				count++;
			}
			return count;
		}

		/// <summary>
		/// The translated group header. The key carries the prefix a bare enum name does not, which is
		/// what left the old headers printing their own identifiers. Resolved once per language into
		/// the dictionary, so a redraw does no translation work at all.
		/// </summary>
		private string GetSubCategoryText(OptimizationSubCategory subCategory)
		{
			if (subCategory == OptimizationSubCategory.None)
				return string.Empty;

			var revision = YaOptGlobal.MarkerRevision;
			if (_subCategoryTextRevision != revision)
			{
				_subCategoryTextRevision = revision;
				_subCategoryTexts.Clear();
				var values = (OptimizationSubCategory[])Enum.GetValues(typeof(OptimizationSubCategory));
				for (var i = 0; i < values.Length; i++)
				{
					var value = values[i];
					if (value == OptimizationSubCategory.None)
						continue;
					_subCategoryTexts[value] =
						$"YaOpt.Setting.SubCategory.{value}".Translate().ToString();
				}
			}
			return _subCategoryTexts.TryGetValue(subCategory, out var text) ? text : string.Empty;
		}

		public static string GetCategoryText(OptimizationCategory category)
		{
			switch (category)
			{
				case OptimizationCategory.Hidden:
				case OptimizationCategory.Main:
					return string.Empty;
				case OptimizationCategory.Fps: return "YaOpt.Setting.Category.Fps".Translate();
				case OptimizationCategory.Tps: return "YaOpt.Setting.Category.Tps".Translate();
				case OptimizationCategory.Misc: return "YaOpt.Setting.Category.Misc".Translate();
				case OptimizationCategory.Any: return string.Empty;
				default:
					throw new ArgumentOutOfRangeException(nameof(category), category, null);
			}
		}

		/// <summary>
		/// Decides which way the single bulk button goes for a tab: a page where most options are
		/// already on turns them all off, otherwise it turns them all on.
		/// </summary>
		/// <remarks>
		/// Only the options a bulk action may touch are counted, so a diagnostics switch that both
		/// actions skip cannot skew the ratio. A tie enables, which leaves the page fully on and
		/// makes the next click flip it; an empty page therefore does nothing rather than disabling
		/// something the player cannot see.
		/// </remarks>
		private bool ShouldBulkEnable(OptimizationCategory category)
		{
			const OptimizationFlags ignoredByBulk =
				OptimizationFlags.IgnoreEnableAll | OptimizationFlags.IgnoreDisableAll;
			var total = 0;
			var enabled = 0;
			var options = _settings.AllOptimizations;
			for (var i = 0; i < options.Count; i++)
			{
				var option = options[i];
				if ((option.Category & category) <= 0 || option.IsLockedOff)
					continue;
				if ((option.Flags & ignoredByBulk) == ignoredByBulk)
					continue;
				total++;
				if (option.Enabled)
					enabled++;
			}
			return enabled * 2 <= total;
		}

		/// <summary>
		/// Puts every option of a tab back to its shipped default, including the numeric and boolean
		/// sub-settings drawn under the option's checkbox. The reset also forgets a conflict override, so
		/// a reset cannot re-enable something the compatibility check holds off.
		/// </summary>
		/// <remarks>
		/// Unlike the bulk buttons this ignores <see cref="OptimizationFlags.IgnoreEnableAll"/> and
		/// <see cref="OptimizationFlags.IgnoreDisableAll"/>: those keep a diagnostics switch out of
		/// "all on/all off", but a reset is expected to restore it too.
		/// </remarks>
		private void ResetAllOption(OptimizationCategory category)
		{
			var options = _settings.AllOptimizations;
			for (var i = 0; i < options.Count; i++)
			{
				var option = options[i];
				if ((option.Category & category) <= 0 || option.IsLockedOff)
					continue;
				option.ResetToDefault();
				// Runs even when the option is off: its sub-settings are hidden then, but the values
				// they hold are still the player's and still get persisted.
				option.FuncReset?.Invoke(_settings);
			}

			// Resetting the page also forgets who owns the capabilities on it, otherwise a choice nobody
			// remembers making would keep overriding the shipped default.
			DuplicateResolver.ForgetChoicesFor(category);
			CheckIfOptionChanged();
		}

		private void SetAllOption(bool enable, OptimizationCategory category)
		{
			var filter = enable ? OptimizationFlags.IgnoreEnableAll : OptimizationFlags.IgnoreDisableAll;
			foreach (var optimization in _settings.AllOptimizations)
			{
				if ((optimization.Category & category) > 0 && (optimization.Flags & filter) == 0 &&
					!optimization.IsLockedOff)
				{
					optimization.Enabled = enable;
				}
			}
			CheckIfOptionChanged();
		}

		private void CheckIfOptionChanged()
		{
			if (YaOptGlobal.AnyOptionChanged())
			{
				_checkOptionChanged = true;
			}
		}

		/// <summary>
		/// Prints the reason the beauty rewrite is inert directly under its checkbox, so it is visible
		/// without hovering. The layout check already ran once at load, so this only reads the verdict.
		/// </summary>
		public static void BeautyFastPathPostDraw(SettingsPanel panel, Listing_Standard listing,
			OptimizationOption option)
		{
			var reason = BeautyFastPath.FailReason;
			if (string.IsNullOrEmpty(reason))
				return;

			listing.Indent();
			listing.Gap(1);
			var oldColor = GUI.color;
			GUI.color = new Color(1f, 0.42f, 0.42f);
			DrawLabel(listing, "YaOpt.Setting.BeautyFastPath.Blocked".Translate());
			DrawLabel(listing, reason);
			GUI.color = oldColor;
			listing.Outdent();
		}

		/// <summary>
		/// Shows why <see cref="DeteriorationFastPath"/> refused the loaded stat layout. The layout check
		/// already ran once at load, so this only reads the verdict.
		/// </summary>
		public static void DeteriorationFastPathPostDraw(SettingsPanel panel, Listing_Standard listing,
			OptimizationOption option)
		{
			var reason = DeteriorationFastPath.FailReason;
			if (string.IsNullOrEmpty(reason))
				return;

			listing.Indent();
			listing.Gap(1);
			var oldColor = GUI.color;
			GUI.color = new Color(1f, 0.42f, 0.42f);
			DrawLabel(listing, "YaOpt.Setting.DeteriorationFastPath.Blocked".Translate());
			DrawLabel(listing, reason);
			GUI.color = oldColor;
			listing.Outdent();
		}

		public static void MapMeshUpdateThrottlePostDraw(SettingsPanel panel,
			Listing_Standard listing, OptimizationOption option)
		{
			if (option.Enabled)
			{
				listing.Indent();
				var rect = listing.GetRect(30);
				listing.Gap(-30);
				var result = (int)listing.SliderLabeled(
					"YaOpt.Setting.Option.MapMeshUpdateThrottle.UpdateInterval".Translate(panel._settings.MapMeshUpdateInterval),
					panel._settings.MapMeshUpdateInterval, 100, 1000);
				panel._settings.MapMeshUpdateInterval = result / 100 * 100;
				listing.Outdent();
				if (Mouse.IsOver(rect))
				{
					Widgets.DrawHighlight(rect);
					if (panel._lastMouseOverOption != null)
					{
						panel._lastMouseOverOption = null;
						panel._showingDesc = "YaOpt.Setting.Option.MapMeshUpdateThrottle.UpdateInterval.Desc".Translate();
					}
				}
			}
		}

		public static void OverlayCullPostDraw(SettingsPanel panel, Listing_Standard listing,
			OptimizationOption option)
		{
			if (!option.Enabled)
				return;

			listing.Indent();
			listing.Gap(1);
			// The fifth parameter of SliderLabeled is labelPct, not a rounding step: passing 1f gave the
			// whole row to the label and left Widgets.HorizontalSlider a zero-width rect, so the value
			// went in the label (as the other integer sliders on this page do) and the track keeps the
			// default split. The slider returns fractional values, hence the round.
			var limit = Mathf.RoundToInt(listing.SliderLabeled(
				"YaOpt.Setting.Option.OverlayCull.PixelLimit".Translate(panel._settings.OverlayPixelLimit),
				panel._settings.OverlayPixelLimit,
				SettingDefaults.OverlayCull.MinPixelLimit, SettingDefaults.OverlayCull.MaxPixelLimit));
			panel._settings.OverlayPixelLimit = limit;
			listing.Outdent();
		}


		public static void PortraitPauseGuardPostDraw(SettingsPanel panel, Listing_Standard listing,
			OptimizationOption option)
		{
			if (!option.Enabled)
				return;

			listing.Indent();
			listing.Gap(1);
			var result = (int)listing.SliderLabeled(
				"YaOpt.Setting.Option.PortraitPauseGuard.RefreshMs".Translate(
					panel._settings.PortraitPauseRefreshMs),
				panel._settings.PortraitPauseRefreshMs, 0, 250);
			panel._settings.PortraitPauseRefreshMs = result / 50 * 50;
			listing.Outdent();
		}

		public static void TaleCullWatermarkPostDraw(SettingsPanel panel, Listing_Standard listing,
			OptimizationOption option)
		{
			if (!option.Enabled)
				return;

			listing.Indent();
			listing.Gap(1);
			var result = Mathf.RoundToInt(listing.SliderLabeled(
				"YaOpt.Setting.Option.TaleCullWatermark.Batch".Translate(
					panel._settings.OptTaleCullWatermarkBatch),
				panel._settings.OptTaleCullWatermarkBatch, SettingDefaults.TaleCullWatermark.MinBatch,
				SettingDefaults.TaleCullWatermark.MaxBatch));
			panel._settings.OptTaleCullWatermarkBatch = result;
			listing.Outdent();
		}

		public static void PortraitRebuildThrottlePostDraw(SettingsPanel panel, Listing_Standard listing,
			OptimizationOption option)
		{
			if (!option.Enabled)
				return;

			listing.Indent();
			listing.Gap(1);
			// Zero reads as off in the row itself: the window is the throttle, so a player who sees "0 ms"
			// has no way to tell a disabled throttle from an aggressive one.
			var window = panel._settings.PortraitRebuildWindowMs;
			var label = window <= SettingDefaults.PortraitRebuildThrottle.MinWindowMs
				? "YaOpt.Setting.Option.PortraitRebuildThrottle.WindowMs.Off".Translate()
				: "YaOpt.Setting.Option.PortraitRebuildThrottle.WindowMs".Translate(window);
			var result = (int)listing.SliderLabeled(label, window,
				SettingDefaults.PortraitRebuildThrottle.MinWindowMs,
				SettingDefaults.PortraitRebuildThrottle.MaxWindowMs);
			// Nearest step, not a truncation: truncating would swallow the first drag of the handle into
			// zero and read as "off" while the player is trying to set a small window.
			panel._settings.PortraitRebuildWindowMs = (result + 25) / 50 * 50;
			listing.Outdent();
		}

		public static void HediffPortraitSkipPostDraw(SettingsPanel panel, Listing_Standard listing,
			OptimizationOption option)
		{
			if (!option.Enabled)
				return;

			listing.Indent();
			listing.Gap(1);
			var oldValue = panel._settings.HediffPortraitSkipAggressive;
			DrawCheckboxLabeled(listing,
				"YaOpt.Setting.Option.HediffPortraitSkip.Aggressive".Translate(),
				oldValue, false, out var mouseOver, out var result, -12);
			if (mouseOver)
			{
				panel._lastMouseOverOption = null;
				panel._showingDesc = "YaOpt.Setting.Option.HediffPortraitSkip.Aggressive.Desc".Translate();
			}
			if (oldValue != result)
				panel._settings.HediffPortraitSkipAggressive = result;
			listing.Outdent();
		}

		public static void FightTargetReusePostDraw(SettingsPanel panel,
			Listing_Standard listing, OptimizationOption option)
		{
			if (!option.Enabled)
				return;

			listing.Indent();
			listing.Gap(1);
			var result = (int)listing.SliderLabeled(
				"YaOpt.Setting.Option.FightTargetReuse.Ticks".Translate(panel._settings.FightTargetReuseTicks),
				panel._settings.FightTargetReuseTicks, 15, 120);
			panel._settings.FightTargetReuseTicks = result / 5 * 5;
			listing.Outdent();
		}

		public static void GrowerScanThrottlePostDraw(SettingsPanel panel,
			Listing_Standard listing, OptimizationOption option)
		{
			if (!option.Enabled)
				return;

			listing.Indent();
			listing.Gap(1);
			var result = (int)listing.SliderLabeled(
				"YaOpt.Setting.Option.GrowerScanThrottle.SowTicks".Translate(
					panel._settings.GrowerSowThrottleTicks),
				panel._settings.GrowerSowThrottleTicks, 0, 3600);
			panel._settings.GrowerSowThrottleTicks = result / 60 * 60;
			listing.Outdent();
		}

		public static void SlowWorldObjectTickPostDraw(SettingsPanel panel,
			Listing_Standard listing, OptimizationOption option)
		{
			if (!option.Enabled)
				return;

			listing.Indent();
			listing.Gap(1);
			var result = (int)listing.SliderLabeled(
				"YaOpt.Setting.Option.SlowWorldObjectTick.Ticks".Translate(
					panel._settings.WorldObjectTickPeriod),
				panel._settings.WorldObjectTickPeriod, SettingDefaults.SlowWorldObjectTick.MinTicks,
				SettingDefaults.SlowWorldObjectTick.MaxTicks);
			var period = result / 5 * 5;
			if (period != panel._settings.WorldObjectTickPeriod)
			{
				panel._settings.WorldObjectTickPeriod = period;
				// The replaced getter reads the scheduler's field, so a new number has to be pushed there;
				// waiting for the next rebuild would leave the slider dead whenever the ring is not running.
				YaOpt.Helpers.WorldObjectTickScheduler.RefreshInterval();
			}
			listing.Outdent();
		}

		public static void IdleThrottlePostDraw(SettingsPanel panel,
			Listing_Standard listing, OptimizationOption option)
		{
			if (option.Enabled)
			{
				listing.Indent();

				#region GetUp

				{
					listing.Gap(listing.verticalSpacing);
					DrawLabel(listing, "YaOpt.Setting.Option.IdleThrottle.GetUp.Title".Translate());
				}

				{
					listing.Gap(1);
					var oldValue = panel._settings.IdleThrottleGetUpDynamic;
					DrawCheckboxLabeled(listing, "YaOpt.Setting.Option.IdleThrottle.GetUp.Dynamic".Translate(),
						oldValue, false, out var mouseOver, out var result, -12);
					if (mouseOver)
					{
						panel._lastMouseOverOption = null;
						panel._showingDesc = "YaOpt.Setting.Option.IdleThrottle.GetUp.Dynamic.Desc".Translate();
					}
					if (oldValue != result)
						panel._settings.IdleThrottleGetUpDynamic = result;
					listing.Gap(5);
				}

				{
					var strTitle = panel._settings.IdleThrottleGetUpDynamic
						? "YaOpt.Setting.Option.IdleThrottle.GetUp.Min"
						: "YaOpt.Setting.Option.IdleThrottle.GetUp";
					var descTitle = panel._settings.IdleThrottleGetUpDynamic
						? "YaOpt.Setting.Option.IdleThrottle.GetUp.Min.Desc"
						: "YaOpt.Setting.Option.IdleThrottle.GetUp.Desc";

					var rect = listing.GetRect(20);
					listing.Gap(-25);
					var result = (int)listing.SliderLabeled(
						strTitle.Translate(panel._settings.IdleThrottleGetUpIntervalMin),
						panel._settings.IdleThrottleGetUpIntervalMin, 211, 1000);
					if (result != 211)
						result = result / 10 * 10;
					panel._settings.IdleThrottleGetUpIntervalMin = result;
					panel._settings.IdleThrottleGetUpIntervalMax = Math.Max(panel._settings.IdleThrottleGetUpIntervalMax, result);
					if (Mouse.IsOver(rect))
					{
						Widgets.DrawHighlight(rect);
						panel._lastMouseOverOption = null;
						panel._showingDesc = descTitle.Translate();
					}
					listing.Gap(-2);
				}

				if (panel._settings.IdleThrottleGetUpDynamic)
				{
					{
						var rect = listing.GetRect(20);
						listing.Gap(-25);
						var result = (int)listing.SliderLabeled(
							"YaOpt.Setting.Option.IdleThrottle.GetUp.Max".Translate(panel._settings.IdleThrottleGetUpIntervalMax),
							panel._settings.IdleThrottleGetUpIntervalMax, 211, 1000);
						if (result != 211)
							result = result / 10 * 10;
						panel._settings.IdleThrottleGetUpIntervalMax = result;
						panel._settings.IdleThrottleGetUpIntervalMin = Math.Min(panel._settings.IdleThrottleGetUpIntervalMin, result);
						if (Mouse.IsOver(rect))
						{
							Widgets.DrawHighlight(rect);
							panel._lastMouseOverOption = null;
							panel._showingDesc = "YaOpt.Setting.Option.IdleThrottle.GetUp.Max.Desc".Translate();
						}
						listing.Gap(-2);
					}

					{
						var rect = listing.GetRect(20);
						listing.Gap(-25);
						var result = (int)listing.SliderLabeled(
							"YaOpt.Setting.Option.IdleThrottle.GetUp.PeopleMin".Translate(panel._settings.IdleThrottleGetUpPeopleMin),
							panel._settings.IdleThrottleGetUpPeopleMin, 1, 20);
						panel._settings.IdleThrottleGetUpPeopleMin = result;
						panel._settings.IdleThrottleGetUpPeopleMax = Math.Max(panel._settings.IdleThrottleGetUpPeopleMax, result);
						if (Mouse.IsOver(rect))
						{
							Widgets.DrawHighlight(rect);
							panel._lastMouseOverOption = null;
							panel._showingDesc = "YaOpt.Setting.Option.IdleThrottle.GetUp.PeopleMin.Desc".Translate();
						}
						listing.Gap(-2);
					}

					{
						var rect = listing.GetRect(20);
						listing.Gap(-25);
						var result = (int)listing.SliderLabeled(
							"YaOpt.Setting.Option.IdleThrottle.GetUp.PeopleMax".Translate(panel._settings.IdleThrottleGetUpPeopleMax),
							panel._settings.IdleThrottleGetUpPeopleMax, 1, 50);
						panel._settings.IdleThrottleGetUpPeopleMax = result;
						panel._settings.IdleThrottleGetUpPeopleMin = Math.Min(panel._settings.IdleThrottleGetUpPeopleMin, result);
						if (Mouse.IsOver(rect))
						{
							Widgets.DrawHighlight(rect);
							panel._lastMouseOverOption = null;
							panel._showingDesc = "YaOpt.Setting.Option.IdleThrottle.GetUp.PeopleMax.Desc".Translate();
						}
					}
				}
				#endregion

				#region StopWander

				{
					DrawLabel(listing, "YaOpt.Setting.Option.IdleThrottle.StopWander.Title".Translate());
				}

				{
					listing.Gap(1);
					var oldValue = panel._settings.IdleThrottleStopWanderDynamic;
					DrawCheckboxLabeled(listing, "YaOpt.Setting.Option.IdleThrottle.StopWander.Dynamic".Translate(),
						oldValue, false, out var mouseOver, out var result, -12);
					if (mouseOver)
					{
						panel._lastMouseOverOption = null;
						panel._showingDesc = "YaOpt.Setting.Option.IdleThrottle.StopWander.Dynamic.Desc".Translate();
					}
					if (oldValue != result)
						panel._settings.IdleThrottleStopWanderDynamic = result;
					listing.Gap(5);
				}

				{
					var strTitle = panel._settings.IdleThrottleStopWanderDynamic
						? "YaOpt.Setting.Option.IdleThrottle.StopWander.Min"
						: "YaOpt.Setting.Option.IdleThrottle.StopWander";
					var descTitle = panel._settings.IdleThrottleStopWanderDynamic
						? "YaOpt.Setting.Option.IdleThrottle.StopWander.Min.Desc"
						: "YaOpt.Setting.Option.IdleThrottle.StopWander.Desc";

					var rect = listing.GetRect(20);
					listing.Gap(-25);
					var result = (int)listing.SliderLabeled(
						strTitle.Translate(panel._settings.IdleThrottleStopWanderIntervalMin),
						panel._settings.IdleThrottleStopWanderIntervalMin, 125, 1000);
					if (result != 125)
						result = result / 10 * 10;
					panel._settings.IdleThrottleStopWanderIntervalMin = result;
					panel._settings.IdleThrottleStopWanderIntervalMax = Math.Max(panel._settings.IdleThrottleStopWanderIntervalMax, result);
					if (Mouse.IsOver(rect))
					{
						Widgets.DrawHighlight(rect);
						panel._lastMouseOverOption = null;
						panel._showingDesc = descTitle.Translate(result, result + 75);
					}
					listing.Gap(-2);
				}

				if (panel._settings.IdleThrottleStopWanderDynamic)
				{
					{
						var rect = listing.GetRect(20);
						listing.Gap(-25);
						var result = (int)listing.SliderLabeled(
							"YaOpt.Setting.Option.IdleThrottle.StopWander.Max".Translate(panel._settings.IdleThrottleStopWanderIntervalMax),
							panel._settings.IdleThrottleStopWanderIntervalMax, 125, 1000);
						if (result != 125)
							result = result / 10 * 10;
						panel._settings.IdleThrottleStopWanderIntervalMax = result;
						panel._settings.IdleThrottleStopWanderIntervalMin = Math.Min(panel._settings.IdleThrottleStopWanderIntervalMin, result);
						if (Mouse.IsOver(rect))
						{
							Widgets.DrawHighlight(rect);
							panel._lastMouseOverOption = null;
							panel._showingDesc = "YaOpt.Setting.Option.IdleThrottle.StopWander.Max.Desc"
								.Translate(result, result + 75);
						}
						listing.Gap(-2);
					}

					{
						var rect = listing.GetRect(20);
						listing.Gap(-25);
						var result = (int)listing.SliderLabeled(
							"YaOpt.Setting.Option.IdleThrottle.StopWander.PeopleMin".Translate(panel._settings.IdleThrottleStopWanderPeopleMin),
							panel._settings.IdleThrottleStopWanderPeopleMin, 1, 20);
						panel._settings.IdleThrottleStopWanderPeopleMin = result;
						panel._settings.IdleThrottleStopWanderPeopleMax = Math.Max(panel._settings.IdleThrottleStopWanderPeopleMax, result);
						if (Mouse.IsOver(rect))
						{
							Widgets.DrawHighlight(rect);
							panel._lastMouseOverOption = null;
							panel._showingDesc = "YaOpt.Setting.Option.IdleThrottle.StopWander.PeopleMin.Desc".Translate();
						}
						listing.Gap(-2);
					}

					{
						var rect = listing.GetRect(20);
						listing.Gap(-25);
						var result = (int)listing.SliderLabeled(
							"YaOpt.Setting.Option.IdleThrottle.StopWander.PeopleMax".Translate(panel._settings.IdleThrottleStopWanderPeopleMax),
							panel._settings.IdleThrottleStopWanderPeopleMax, 1, 50);
						panel._settings.IdleThrottleStopWanderPeopleMax = result;
						panel._settings.IdleThrottleStopWanderPeopleMin = Math.Min(panel._settings.IdleThrottleStopWanderPeopleMin, result);
						if (Mouse.IsOver(rect))
						{
							Widgets.DrawHighlight(rect);
							panel._lastMouseOverOption = null;
							panel._showingDesc = "YaOpt.Setting.Option.IdleThrottle.StopWander.PeopleMax.Desc".Translate();
						}
					}
				}
				#endregion

				listing.Outdent();
			}
		}
	}
}
