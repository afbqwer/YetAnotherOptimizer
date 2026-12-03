using HarmonyLib;
using Verse.AI;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Skips the auto-attack scan when the map has no hostile target and no fire.
	/// </summary>
	/// <remarks>
	/// The probe patches the same method with the default Harmony priority, so this prefix is
	/// registered last and the probe still measures the (now near-empty) call.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptWaitAutoAttackShortCircuit"/>
	/// <seealso cref="WaitAutoAttackShortCircuit"/>
	[HarmonyPatch(typeof(JobDriver_Wait), nameof(JobDriver_Wait.CheckForAutoAttack))]
	internal static class Verse_AI_JobDriver_Wait_CheckForAutoAttack
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptWaitAutoAttackShortCircuit.Enabled == true;
		}

		[HarmonyPriority(Priority.Low)]
		static bool Prefix(JobDriver_Wait __instance)
		{
			return !WaitAutoAttackShortCircuit.ShouldSkip(__instance);
		}
	}
}
