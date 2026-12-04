using HarmonyLib;
using Verse;
using Verse.AI;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Backs the job def that caused a condition throw off to <c>K = 1</c>.
	/// </summary>
	/// <remarks>
	/// The cadence cannot detect a modded condition that silently relies on being called every tick,
	/// but it can react when one throws. <c>message</c> is what tells the two cases apart: vanilla
	/// routes every driver exception through this method, and only the catch inside
	/// <c>CheckCurrentToilEndOrFail</c> passes <c>"Exception in CheckCurrentToilEndOrFail ..."</c>.
	/// Without that filter one mod throwing from a tick action would pin an unrelated def for the
	/// whole session; that happened once already (VQE Deadlife casting a Book to a Building inside
	/// <c>JobDriver_WatchTelevision.WatchTickAction</c>, which pinned <c>Reading</c>).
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

		private static void Prefix(Pawn pawn, string message, JobDriver concreteDriver)
		{
			DriverConditionCadence.Demote(concreteDriver, pawn, message);
		}
	}
}
