using HarmonyLib;
using RimWorld;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Takes over <see cref="TaleManager.CheckCullUnusedVolatileTales"/> and leaves the vanilla
	/// whole-list count and per-round minimum search out of the body.
	/// </summary>
	/// <remarks>
	/// The batch cull that replaces it is driven from the Add Postfix on the watermark; this Prefix only
	/// suppresses the original method. Pure prefix — no transpiler, and no <c>Rand</c> value is
	/// consumed on either side.
	/// </remarks>
	[HarmonyPatch(typeof(TaleManager), nameof(TaleManager.CheckCullUnusedVolatileTales))]
	internal static class RimWorld_TaleManager_CheckCullUnusedVolatileTales
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptTaleCullWatermark.Enabled && TaleCullWatermark.ValidateLow();
		}

		static bool Prefix(TaleManager __instance)
		{
			if (!YaOptGlobal.Settings.OptTaleCullWatermark.Applied)
				return true;

			// The vanilla body runs the full count plus one InterestLevel minimum search per tale over
			// the cap; the watermark batch cull on the Add Postfix replaces both, so suppress the body.
			return false;
		}
	}
}
