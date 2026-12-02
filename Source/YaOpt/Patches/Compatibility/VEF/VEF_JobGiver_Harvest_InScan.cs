using System;
using System.Reflection;
using HarmonyLib;
using YaOpt.Helpers;

namespace YaOpt.Patches.Compatibility.VEF
{
	/// <summary>
	/// Marks Vanilla Expanded Framework's animal harvest scans so the grower throttle applies there too.
	/// </summary>
	/// <remarks>
	/// That think node drives the vanilla <c>GrowerHarvest</c> work giver directly instead of going
	/// through <c>JobGiver_Work</c>, so the vanilla scan marker is not set on its path. It only scans
	/// grow zones and plant-grower buildings, exactly like the colonist harvest giver.
	/// </remarks>
	/// <seealso cref="GrowerScanThrottle.InScan"/>
	[HarmonyPatch]
	internal static class VEF_JobGiver_Harvest_InScan
	{
		private const string TypeName = "VEF.AnimalBehaviours.JobGiver_Harvest";

		static MethodBase TargetMethod()
		{
			var type = TypeLookup.Get(TypeName);
			return type == null ? null : AccessTools.DeclaredMethod(type, "TryIssueJobPackage");
		}

		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptGrowerScanThrottle.Enabled == true && TargetMethod() != null;
		}

		static void Prefix()
		{
			GrowerScanThrottle.EnterScan();
		}

		static Exception Finalizer(Exception __exception)
		{
			GrowerScanThrottle.ExitScan();
			return __exception;
		}
	}
}
