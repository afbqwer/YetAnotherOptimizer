using System;
using HarmonyLib;
using RimWorld;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Marks the AI work-giver scan so the growing throttle is only applied there and never to the
	/// float-menu probe that also calls <c>PotentialWorkCellsGlobal</c>.
	/// </summary>
	/// <seealso cref="GrowerScanThrottle.InScan"/>
	[HarmonyPatch(typeof(JobGiver_Work), nameof(JobGiver_Work.TryIssueJobPackage))]
	internal static class RimWorld_JobGiver_Work_TryIssueJobPackage
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptGrowerScanThrottle.Enabled == true;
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
