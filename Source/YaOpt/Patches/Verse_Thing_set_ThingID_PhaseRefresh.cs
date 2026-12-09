using HarmonyLib;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Refreshes the cached tick phase from <c>Thing.set_ThingID</c>, the load-time write.
	/// </summary>
	/// <remarks>
	/// This is the only caller of the setter in vanilla, and it runs from <c>Thing.ExposeData</c> whenever the
	/// saved ID differs from the one the fresh instance was created with. It runs before the first tick, so the
	/// countdown seeded from the restored <c>tickDelta</c> sees the loaded ID's phase.
	/// </remarks>
	[HarmonyPatch(typeof(Thing), "set_ThingID")]
	internal static class Verse_Thing_set_ThingID_PhaseRefresh
	{
		static void Postfix(Thing __instance)
		{
			ThingPhaseCache.Refresh(__instance);
		}
	}
}
