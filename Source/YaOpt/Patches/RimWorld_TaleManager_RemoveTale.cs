using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Releases the index slot for a tale that left the list via <see cref="TaleManager.RemoveTale"/>.
	/// </summary>
	/// <remarks>
	/// Vanilla <c>RemoveTale</c> only logs a warning when the tale is still used and leaves it in the
	/// list; the helper mirrors that distinction and drops the slot solely for an actually removed
	/// unused tale.
	/// </remarks>
	[HarmonyPatch(typeof(TaleManager), nameof(TaleManager.RemoveTale))]
	internal static class RimWorld_TaleManager_RemoveTale
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptTaleIndex.Enabled;
		}

		static void Postfix(TaleManager __instance, Tale tale)
		{
			if (!YaOptGlobal.Settings.OptTaleIndex.Applied)
				return;

			TaleLatestIndex.OnRemoved(__instance, tale);
		}
	}
}
