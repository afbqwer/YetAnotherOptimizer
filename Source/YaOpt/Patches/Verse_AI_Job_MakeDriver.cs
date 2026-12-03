using HarmonyLib;
using Verse;
using Verse.AI;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Creates job drivers through a compiled constructor instead of
	/// <c>Activator.CreateInstance</c>.
	/// </summary>
	/// <remarks>
	/// The three assignments after construction are copied verbatim from <c>Job.MakeDriver</c>. When
	/// no public parameterless constructor exists the prefix returns true and vanilla runs, so the
	/// missing-constructor error stays identical to unpatched behaviour. A constructor that itself
	/// throws propagates its own exception because the compiled delegate calls it directly, rather
	/// than <c>Activator</c>'s <c>TargetInvocationException</c> wrapper. The probe patches the same
	/// method with the default priority, so this prefix runs last and its timing still records the
	/// shorter call.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMakeDriverFactory"/>
	/// <seealso cref="JobDriverFactory"/>
	[HarmonyPatch(typeof(Job), nameof(Job.MakeDriver))]
	internal static class Verse_AI_Job_MakeDriver
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptMakeDriverFactory.Enabled == true;
		}

		[HarmonyPriority(Priority.Low)]
		static bool Prefix(Job __instance, Pawn driverPawn, ref JobDriver __result)
		{
			var factory = JobDriverFactory.Get(__instance.def?.driverClass);
			if (factory == null)
				return true;

			var jobDriver = factory();
			jobDriver.pawn = driverPawn;
			jobDriver.job = __instance;
			__instance.lastJobDriverMade = jobDriver;
			__result = jobDriver;
			return false;
		}
	}
}
