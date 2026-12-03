using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Replaces the wait toil of the one-tick <c>Wait_MaintainPosture</c> job with a minimal one.
	/// </summary>
	/// <remarks>
	/// Only the exact vanilla driver type, the exact def, <c>expiryInterval == 1</c> and a job that
	/// is not forced to sleep are affected. A modded driver on the same def keeps its own toil,
	/// because it may rely on <c>DecorateWaitToil</c>.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMaintainPostureToil"/>
	/// <seealso cref="MaintainPostureToil"/>
	[HarmonyPatch(typeof(JobDriver_Wait), "MakeNewToils")]
	internal static class Verse_AI_JobDriver_Wait_MakeNewToils
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptMaintainPostureToil.Enabled == true;
		}

		static bool Prefix(JobDriver_Wait __instance, ref IEnumerable<Toil> __result)
		{
			var job = __instance.job;
			if (job == null || job.def != JobDefOf.Wait_MaintainPosture || job.expiryInterval != 1 || job.forceSleep)
				return true;
			if (__instance.GetType() != typeof(JobDriver_WaitMaintainPosture))
				return true;

			__result = MaintainPostureToil.Build(__instance);
			return false;
		}
	}
}
