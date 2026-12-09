using HarmonyLib;
using RimWorld;
using YaOpt.Helpers;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Drops a pawn's cached move-speed accumulator when its equipment changes.
	/// </summary>
	/// <remarks>
	/// <c>GetValueUnfinalized</c> folds <c>StatOffsetFromGear</c> for the primary weapon into the
	/// accumulator, so swapping a weapon has to be visible on the next tick rather than on the next
	/// refill.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMoveSpeedStatCache"/>
	/// <seealso cref="MoveSpeedFastPath"/>
	[HarmonyPatch(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.Notify_EquipmentAdded))]
	internal static class RimWorld_Pawn_EquipmentTracker_Notify_EquipmentAdded
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			return settings != null && settings.OptMoveSpeedStatCache.Enabled;
		}

		static void Postfix(Pawn_EquipmentTracker __instance)
		{
			if (YaOptGlobal.Settings?.OptMoveSpeedStatCache._applied == true)
				MoveSpeedFastPath.Invalidate(__instance.pawn);
		}
	}

	/// <summary>
	/// The removal half of <see cref="RimWorld_Pawn_EquipmentTracker_Notify_EquipmentAdded"/>.
	/// </summary>
	/// <seealso cref="YaOptSettings.OptMoveSpeedStatCache"/>
	[HarmonyPatch(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.Notify_EquipmentRemoved))]
	internal static class RimWorld_Pawn_EquipmentTracker_Notify_EquipmentRemoved
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			return settings != null && settings.OptMoveSpeedStatCache.Enabled;
		}

		static void Postfix(Pawn_EquipmentTracker __instance)
		{
			if (YaOptGlobal.Settings?.OptMoveSpeedStatCache._applied == true)
				MoveSpeedFastPath.Invalidate(__instance.pawn);
		}
	}
}
