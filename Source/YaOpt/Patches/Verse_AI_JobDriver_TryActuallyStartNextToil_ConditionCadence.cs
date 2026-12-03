using HarmonyLib;
using Verse.AI;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Forces the first condition check of a new toil and reclassifies its sampling interval.
	/// </summary>
	/// <remarks>
	/// <c>TryActuallyStartNextToil</c> runs <c>CheckCurrentToilEndOrFail</c> once before the new
	/// toil's initAction. <see cref="DriverConditionCadence.ForceDue"/> makes that check run on the
	/// same tick as vanilla; the postfix recomputes K after initAction, when a mod may have added a
	/// tick action or an end condition. <see cref="ToilRecursionGuard"/> is the other prefix on this
	/// method: a deferred advance leaves <c>wantBeginNextToil</c> set and the postfix then ignores it.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptDriverConditionCadence"/>
	/// <seealso cref="DriverConditionCadence"/>
	[HarmonyPatch(typeof(JobDriver))]
	[HarmonyPatch(nameof(JobDriver.TryActuallyStartNextToil))]
	internal static class Verse_AI_JobDriver_TryActuallyStartNextToil_ConditionCadence
	{
		private static bool Prepare()
		{
			return PrepatcherState.DriverConditionCadenceActive;
		}

		[HarmonyPriority(Priority.First)]
		private static void Prefix(JobDriver __instance)
		{
			DriverConditionCadence.ForceDue(__instance);
		}

		private static void Postfix(JobDriver __instance)
		{
			DriverConditionCadence.Classify(__instance);
		}
	}
}
