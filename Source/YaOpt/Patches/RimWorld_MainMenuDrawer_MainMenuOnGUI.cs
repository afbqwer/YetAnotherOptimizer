using HarmonyLib;
using RimWorld;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Reports the total startup time once, when the main menu first becomes visible.
	/// </summary>
	/// <remarks>
	/// This is the point where every long event has finished and the player can act, so it is the
	/// natural end of the measured startup.
	/// </remarks>
	[HarmonyPatch(typeof(MainMenuDrawer), nameof(MainMenuDrawer.MainMenuOnGUI))]
	internal static class RimWorld_MainMenuDrawer_MainMenuOnGUI
	{
		private static void Postfix()
		{
			StartupTiming.ReportMainMenu();
		}
	}
}
