using HarmonyLib;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Per-frame safe point for the duplicate-compatibility pass: opening a dialog and flushing a foreign
	/// settings file are both impossible during loading, so they wait for the first running frame.
	/// </summary>
	/// <remarks>
	/// <see cref="Root_Play.Update"/> is the cheapest available tick: unlike a <see cref="GameComponent"/>
	/// it adds nothing to save files, and unlike a long event it is guaranteed to run once the game is
	/// playable. The call itself is a few flag reads; every branch inside <see cref="DuplicateResolver.Tick"/>
	/// is false for the rest of the session once the work is done.
	/// </remarks>
	[HarmonyPatch(typeof(Root_Play), "Update")]
	internal static class Verse_Root_Play_Update
	{
		private static bool Prepare()
		{
			return AccessTools.Method(typeof(Root_Play), "Update") != null;
		}

		private static void Prefix()
		{
			DuplicateResolver.Tick();
		}
	}
}
