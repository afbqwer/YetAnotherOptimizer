using HarmonyLib;
using Verse;
using Verse.AI;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Demotes the job def that caused an error recovery to <c>K = 1</c>.
	/// </summary>
	/// <remarks>
	/// The cadence cannot detect a modded condition that silently relies on being called every tick,
	/// but it can react when one throws. Vanilla routes those exceptions here, so a single error
	/// makes that def conservative for the rest of the session instead of repeating the error.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptDriverConditionCadence"/>
	/// <seealso cref="DriverConditionCadence.Demote"/>
	[HarmonyPatch(typeof(JobUtility))]
	[HarmonyPatch(nameof(JobUtility.TryStartErrorRecoverJob))]
	internal static class Verse_AI_JobUtility_TryStartErrorRecoverJob
	{
		private static bool Prepare()
		{
			return PrepatcherState.DriverConditionCadenceActive;
		}

		private static void Prefix(Pawn pawn, JobDriver concreteDriver)
		{
			DriverConditionCadence.Demote(concreteDriver, pawn);
		}
	}
}
