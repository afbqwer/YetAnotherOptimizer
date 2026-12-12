using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Clears the stale tale index after a save load.
	/// </summary>
	/// <remarks>
	/// Only <see cref="LoadSaveMode.PostLoadInit"/> acts here: <c>DominantPawn</c> references are
	/// re-resolved during loading, so references held from before the load are stale. The next query
	/// rebuilds from the list.
	/// </remarks>
	[HarmonyPatch(typeof(TaleManager), nameof(TaleManager.ExposeData))]
	internal static class RimWorld_TaleManager_ExposeData
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptTaleIndex.Enabled;
		}

		static void Postfix(TaleManager __instance)
		{
			if (!YaOptGlobal.Settings.OptTaleIndex.Applied)
				return;

			if (Scribe.mode == LoadSaveMode.PostLoadInit)
				TaleLatestIndex.OnPostLoadInit(__instance);
		}
	}
}
