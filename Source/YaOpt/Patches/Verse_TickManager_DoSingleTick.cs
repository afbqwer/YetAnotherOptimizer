using HarmonyLib;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Publishes pre-tick and post-tick lifecycle callbacks.
	/// </summary>
	[HarmonyPatch(typeof(TickManager))]
	[HarmonyPatch(nameof(TickManager.DoSingleTick))]
	internal static class Verse_TickManager_DoSingleTick
	{
		/// <summary>
		/// Re-points the tick cache at the manager being ticked, then publishes the pre-tick callbacks.
		/// </summary>
		/// <remarks>
		/// The cache publishes from <c>Current.set_Game</c> and <c>TickManager.ExposeData</c>, which cover the
		/// two writers of <c>Game.tickManager</c> today. This is the backstop for the day one of them is missed,
		/// refused by the body stage or bypassed: the manager advanced here is the one the game is on, so a
		/// stale publication costs one tick of a wrong phase instead of the rest of the session.
		/// </remarks>
		static void Prefix(TickManager __instance)
		{
			TickCache.Revalidate(__instance);
			UpdateCallbackHelper.PreTick();
		}

		static void Postfix()
		{
			UpdateCallbackHelper.PostTick();
		}
	}
}
