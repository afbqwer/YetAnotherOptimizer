using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Forces <c>Pawn_MindState.anyCloseHostilesRecently</c> when a player pawn takes a hostile
	/// melee hit.
	/// </summary>
	/// <remarks>
	/// The 100-tick refresh can otherwise leave the flag false right after a new attacker arrives,
	/// which makes <see cref="Verse_AI_JobDriver_Wait_CheckForAutoAttack"/> skip the 9-cell scan and
	/// delays the counterattack. This hook only writes the flag; the normal wait tick still runs the
	/// vanilla scan. Ranged hits are ignored because the scan only melee-attacks.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptWaitAutoAttackShortCircuit"/>
	/// <seealso cref="WaitAutoAttackShortCircuit"/>
	[HarmonyPatch(typeof(Pawn_MindState), nameof(Pawn_MindState.Notify_DamageTaken))]
	internal static class Verse_AI_Pawn_MindState_Notify_DamageTaken
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptWaitAutoAttackShortCircuit.Enabled == true;
		}

		static void Postfix(Pawn_MindState __instance, DamageInfo dinfo)
		{
			WaitAutoAttackShortCircuit.NotifyDamaged(__instance, dinfo);
		}
	}
}
