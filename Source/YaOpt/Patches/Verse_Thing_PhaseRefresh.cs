using HarmonyLib;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Refreshes the cached tick phase from <c>ThingIDMaker.GiveIDTo</c>, the creation-time write.
	/// </summary>
	/// <remarks>
	/// The hook runs for every thing, including the motes that keep the <c>-1</c> sentinel because
	/// <c>ThingDef.HasThingIDNumber</c> is false, so the cached hash always describes the ID that is actually
	/// stored. It is deliberately not gated on the option: skipping it while the gate is still unlatched would
	/// leave a thing created early in a load with a zero hash for the rest of the session.
	/// </remarks>
	[HarmonyPatch(typeof(ThingIDMaker), nameof(ThingIDMaker.GiveIDTo))]
	internal static class Verse_ThingIDMaker_GiveIDTo_PhaseRefresh
	{
		static void Postfix(Thing t)
		{
			ThingPhaseCache.Refresh(t);
		}
	}

	/// <summary>
	/// Refreshes the cached tick phase from <c>Thing.set_ThingID</c>, the load-time write.
	/// </summary>
	/// <remarks>
	/// This is the only caller of the setter in vanilla, and it runs from <c>Thing.ExposeData</c> whenever the
	/// saved ID differs from the one the fresh instance was created with.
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
