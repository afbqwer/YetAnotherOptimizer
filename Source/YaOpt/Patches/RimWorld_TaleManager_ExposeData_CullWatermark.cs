using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Re-arms the watermark after a save load.
	/// </summary>
	/// <remarks>
	/// Only <see cref="LoadSaveMode.PostLoadInit"/> acts here: the tale list and <c>uses</c> are
	/// re-resolved during loading, so a threshold computed before the load cannot be trusted. This
	/// class installs on its own <see cref="YaOptGlobal.Settings.OptTaleCullWatermark"/> gate only and
	/// does not depend on the other Tale patch classes being installed.
	/// </remarks>
	[HarmonyPatch(typeof(TaleManager), nameof(TaleManager.ExposeData))]
	internal static class RimWorld_TaleManager_ExposeData_CullWatermark
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptTaleCullWatermark.Enabled && TaleCullWatermark.ValidateLow();
		}

		static void Postfix(TaleManager __instance)
		{
			if (!YaOptGlobal.Settings.OptTaleCullWatermark.Applied)
				return;

			if (Scribe.mode == LoadSaveMode.PostLoadInit)
				TaleCullWatermark.OnPostLoadInit(__instance);
		}
	}
}
