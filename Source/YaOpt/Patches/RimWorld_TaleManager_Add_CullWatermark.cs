using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Drives the watermark batch cull from <see cref="TaleManager.Add"/>.
	/// </summary>
	/// <remarks>
	/// This class installs on its own <see cref="YaOptGlobal.Settings.OptTaleCullWatermark"/> gate only
	/// and does not depend on the P1 index or P2 expiry gate patch classes being installed, so the three
	/// options can be enabled and disabled independently. The postfix runs after vanilla has appended
	/// the tale; the watermark comparison and any batch cull happen there.
	/// </remarks>
	[HarmonyPatch(typeof(TaleManager), nameof(TaleManager.Add))]
	internal static class RimWorld_TaleManager_Add_CullWatermark
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptTaleCullWatermark.Enabled && TaleCullWatermark.ValidateLow();
		}

		static void Postfix(TaleManager __instance, Tale tale)
		{
			if (!YaOptGlobal.Settings.OptTaleCullWatermark.Applied)
				return;

			TaleCullWatermark.OnAdd(__instance);
		}
	}
}
