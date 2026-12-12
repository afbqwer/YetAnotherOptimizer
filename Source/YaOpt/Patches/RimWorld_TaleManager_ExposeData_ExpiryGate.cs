using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Reopens the expiry gate after a save load.
	/// </summary>
	/// <remarks>
	/// Only <see cref="LoadSaveMode.PostLoadInit"/> acts here: tale references and <c>uses</c> are
	/// re-resolved during loading, so a due tick computed before the load cannot be trusted. This class
	/// installs on its own <see cref="YaOptGlobal.Settings.OptTaleExpiryGate"/> gate only and does not
	/// depend on the P1 index patch class being installed.
	/// </remarks>
	[HarmonyPatch(typeof(TaleManager), nameof(TaleManager.ExposeData))]
	internal static class RimWorld_TaleManager_ExposeData_ExpiryGate
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptTaleExpiryGate.Enabled;
		}

		static void Postfix(TaleManager __instance)
		{
			if (!YaOptGlobal.Settings.OptTaleExpiryGate.Applied)
				return;

			if (Scribe.mode == LoadSaveMode.PostLoadInit)
				TaleExpiryGate.OnPostLoadInit(__instance);
		}
	}
}
