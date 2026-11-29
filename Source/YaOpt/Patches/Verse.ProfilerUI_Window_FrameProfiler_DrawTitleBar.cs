using HarmonyLib;
using UnityEngine;
using Verse;
using Verse.ProfilerUI;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Adds a flamegraph export button to the vanilla frame profiler title bar.
	/// </summary>
	/// <remarks>
	/// The window has no export path of its own. The button sits left of the vanilla "Settings"
	/// toggle and writes the displayed frame range as a speedscope evented profile, so the result
	/// can be opened in speedscope.app next to external sampling captures.
	/// </remarks>
	/// <seealso cref="ProfilerFlameExporter"/>
	[HarmonyPatch(typeof(Window_FrameProfiler))]
	[HarmonyPatch("DrawTitleBar")]
	internal static class Verse_ProfilerUI_Window_FrameProfiler_DrawTitleBar
	{
		private const string ExportLabelKey = "YaOpt.Profiler.ExportButton";

		private const string ExportDescKey = "YaOpt.Profiler.ExportButton.Desc";

		private static void Postfix(Rect rect, Window_FrameProfiler __instance)
		{
			string label = ExportLabelKey.Translate();
			float settingsWidth = ProfilerGui.Width("Settings") + 18f;
			float right = rect.xMax - 8f - 22f - 8f - settingsWidth - 4f;
			float width = ProfilerGui.Width(label) + 18f;
			var chip = new Rect(right - width, rect.y + 5f, width, 20f);
			if (ProfilerGui.Hovered(chip))
				ProfilerGui.SetTooltip(ExportDescKey.Translate());
			if (ProfilerGui.Chip(chip, label))
			{
				ProfilerFlameExporter.ExportDisplayed(__instance.session);
			}
		}
	}
}
