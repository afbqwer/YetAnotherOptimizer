using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Marks the expiry gate stale when a tale leaves the list via <see cref="TaleManager.RemoveTale"/>.
	/// </summary>
	/// <remarks>
	/// This class installs on its own <see cref="YaOptGlobal.Settings.OptTaleExpiryGate"/> gate only; it
	/// does not depend on the P1 index patch class being installed, so the two options can be enabled or
	/// disabled independently. The dirty flag is consumed by the next <c>TaleManagerTick</c> prefix.
	/// </remarks>
	[HarmonyPatch(typeof(TaleManager), nameof(TaleManager.RemoveTale))]
	internal static class RimWorld_TaleManager_RemoveTale_ExpiryGate
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptTaleExpiryGate.Enabled;
		}

		static void Postfix(TaleManager __instance, Tale tale)
		{
			if (!YaOptGlobal.Settings.OptTaleExpiryGate.Applied)
				return;

			TaleExpiryGate.MarkDirty(__instance);
		}
	}
}
