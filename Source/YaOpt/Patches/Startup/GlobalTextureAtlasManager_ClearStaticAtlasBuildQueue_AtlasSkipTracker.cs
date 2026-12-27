using HarmonyLib;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Drops the atlas-skip records when the static atlas build queue is reset.
	/// </summary>
	/// <remarks>
	/// <c>PlayDataLoader.DoPlayLoad</c> clears the build queue before mods are loaded, so records from
	/// an earlier play data load cannot leak into the next one. Marked <see cref="EarlyPatch"/>; on the
	/// very first load this call runs before YaOptMod's constructor installs the early patches, which is
	/// fine because the tracker is still empty then. Later loads (language change, hot reload, crash
	/// recovery) run with the prefix installed and drop the previous records.
	/// </remarks>
	/// <seealso cref="AtlasSkipTracker"/>
	[HarmonyPatch(typeof(GlobalTextureAtlasManager), nameof(GlobalTextureAtlasManager.ClearStaticAtlasBuildQueue))]
	[EarlyPatch]
	internal static class GlobalTextureAtlasManager_ClearStaticAtlasBuildQueue_AtlasSkipTracker
	{
		private static bool Prepare()
		{
			return true;
		}

		private static void Prefix()
		{
			AtlasSkipTracker.Clear();
		}
	}
}