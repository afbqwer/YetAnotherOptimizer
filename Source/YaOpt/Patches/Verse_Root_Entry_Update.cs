using HarmonyLib;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Asks the shared-capability questions on the main menu: the one moment after mods installed and
	/// before a save loads.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The foreign switches this arbitration writes are read once, when their own patches install. Writing
	/// one while a colony is running therefore only dismantles a station that is already attached, and the
	/// half-fix has to race the foreign mod's own recheck. Writing it here means the next launch's install
	/// gate reads false and the station is not attached at all, which is the only clean outcome - and the
	/// dialog says so.
	/// </para>
	/// <para>
	/// <see cref="Root_Entry.Update"/> also covers the frames the loading screen is up, which is why the
	/// resolver's own guard re-tests the long-event and program-state conditions instead of trusting the
	/// hook. The call is a few boolean reads; the scan behind it runs once per launch.
	/// </para>
	/// </remarks>
	[HarmonyPatch(typeof(Root_Entry), "Update")]
	internal static class Verse_Root_Entry_Update
	{
		private static bool Prepare()
		{
			return AccessTools.Method(typeof(Root_Entry), "Update") != null;
		}

		private static void Prefix()
		{
			DuplicateResolver.TickMenu();
		}
	}
}
