using HarmonyLib;
using Verse.AI;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Samples the driver's fail and end conditions at a bounded interval instead of every tick.
	/// </summary>
	/// <remarks>
	/// Returning false is exactly "every condition still reports Ongoing", so the driver body and
	/// the toil state machine are not touched. The prefix runs at <see cref="Priority.Last"/> so
	/// every foreign prefix has already executed; only a foreign transpiler or a same-priority
	/// prefix can be skipped, which <see cref="PatchConflictGuard"/> reports.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptDriverConditionCadence"/>
	/// <seealso cref="DriverConditionCadence"/>
	[HarmonyPatch(typeof(JobDriver))]
	[HarmonyPatch(nameof(JobDriver.CheckCurrentToilEndOrFail))]
	internal static class Verse_AI_JobDriver_CheckCurrentToilEndOrFail
	{
		private static bool Prepare()
		{
			return PrepatcherState.DriverConditionCadenceActive;
		}

		[HarmonyPriority(Priority.Last)]
		private static bool Prefix(JobDriver __instance)
		{
			return DriverConditionCadence.ShouldEvaluate(__instance);
		}
	}
}
