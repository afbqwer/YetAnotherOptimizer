using HarmonyLib;
using RimWorld;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Clears temperature stat caches and the move-speed accumulator when pawn apparel changes.
	/// </summary>
	/// <seealso cref="YaOptSettings.OptStatCache"/>
	/// <seealso cref="YaOptSettings.OptMoveSpeedStatCache"/>
	[HarmonyPatch(typeof(Pawn_ApparelTracker))]
	[HarmonyPatch(nameof(Pawn_ApparelTracker.Notify_ApparelChanged))]
	internal static class RimWorld_Pawn_ApparelTracker_Notify_ApparelChanged
	{

		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			return settings != null &&
				(settings.OptStatCache.Enabled || settings.OptMoveSpeedStatCache.Enabled);
		}

		static void Postfix(Pawn_ApparelTracker __instance)
		{
			var pawn = __instance.pawn;
			var settings = YaOptGlobal.Settings;

			if (settings?.OptStatCache._applied == true)
			{
				StatDefOf.ComfyTemperatureMin.Worker.ClearCacheForThing(pawn);
				StatDefOf.ComfyTemperatureMax.Worker.ClearCacheForThing(pawn);
			}

			// Worn apparel contributes MoveSpeed offsets through StatOffsetFromGear, so a jacket swap
			// has to land on the next tick rather than on the next refill.
			if (settings?.OptMoveSpeedStatCache._applied == true)
				MoveSpeedFastPath.Invalidate(pawn);
		}
	}
}
