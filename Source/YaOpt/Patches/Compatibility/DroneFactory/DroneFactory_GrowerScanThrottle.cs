using System;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using YaOpt.Helpers;

namespace YaOpt.Patches.Compatibility.DroneFactory
{
	/// <summary>
	/// Marks farming-drone work scans so the grower throttle also applies to Drone Factory.
	/// </summary>
	/// <remarks>
	/// Farming drones use <c>JobGiver_DoWork</c>, which overrides <c>JobGiver_Work.TryIssueJobPackage</c>
	/// and never calls the base implementation, so the scan marker installed for vanilla pawns is not
	/// set on that path.
	/// </remarks>
	/// <seealso cref="GrowerScanThrottle.InScan"/>
	[HarmonyPatch]
	internal static class DroneFactory_JobGiver_DoWork_InScan
	{
		private const string TypeName = "VanillaQuestsExpandedDroneFactory.JobGiver_DoWork";

		static MethodBase TargetMethod()
		{
			var type = TypeLookup.Get(TypeName);
			return type == null ? null : AccessTools.DeclaredMethod(type, "TryIssueJobPackage");
		}

		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptGrowerScanThrottle.Enabled == true && TargetMethod() != null;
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

	/// <summary>
	/// Throttles the farming drone sower. Its <c>ExtraRequirements</c> override is not covered by the
	/// vanilla sow patch.
	/// </summary>
	/// <seealso cref="GrowerScanThrottle"/>
	[HarmonyPatch]
	internal static class DroneFactory_GrowerSowExtraRequirements
	{
		private const string TypeName = "VanillaQuestsExpandedDroneFactory.WorkGiver_DroneGrowerSow";

		static MethodBase TargetMethod()
		{
			var type = TypeLookup.Get(TypeName);
			return type == null ? null : AccessTools.DeclaredMethod(type, "ExtraRequirements");
		}

		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptGrowerScanThrottle.Enabled == true && TargetMethod() != null;
		}

		static bool Prefix(WorkGiver __instance, IPlantToGrowSettable settable, ref bool __result)
		{
			return GrowerScanThrottle.TrySkipScan(__instance, settable, ref __result);
		}

		static void Postfix(WorkGiver __instance, IPlantToGrowSettable settable, Pawn pawn, bool __result)
		{
			GrowerScanThrottle.NoteScanStarted(__instance, settable, pawn, __result);
		}
	}

	/// <summary>
	/// Marks a settable as still holding work when a farming drone has a harvest job on one of its cells.
	/// </summary>
	/// <seealso cref="GrowerScanThrottle.NoteFound"/>
	[HarmonyPatch]
	internal static class DroneFactory_GrowerHarvestNoteFound
	{
		private const string TypeName = "VanillaQuestsExpandedDroneFactory.WorkGiver_DroneGrowerHarvest";

		static MethodBase TargetMethod()
		{
			var type = TypeLookup.Get(TypeName);
			return type == null ? null : AccessTools.DeclaredMethod(type, "HasJobOnCell");
		}

		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptGrowerScanThrottle.Enabled == true && TargetMethod() != null;
		}

		static void Prefix(Pawn pawn, IntVec3 c)
		{
			GrowerScanThrottle.NoteCellAsked(pawn, c);
		}

		static void Postfix(WorkGiver __instance, Pawn pawn, IntVec3 c, bool __result)
		{
			if (__result)
				GrowerScanThrottle.NoteFound(__instance, pawn, c);
		}
	}

	/// <summary>
	/// Marks a settable as still holding work when a farming drone has a sow job on one of its cells.
	/// </summary>
	/// <seealso cref="GrowerScanThrottle.NoteFound"/>
	[HarmonyPatch]
	internal static class DroneFactory_GrowerSowNoteFound
	{
		private const string TypeName = "VanillaQuestsExpandedDroneFactory.WorkGiver_DroneGrowerSow";

		static MethodBase TargetMethod()
		{
			var type = TypeLookup.Get(TypeName);
			return type == null ? null : AccessTools.DeclaredMethod(type, "JobOnCell");
		}

		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptGrowerScanThrottle.Enabled == true && TargetMethod() != null;
		}

		static void Prefix(Pawn pawn, IntVec3 c)
		{
			GrowerScanThrottle.NoteCellAsked(pawn, c);
		}

		static void Postfix(WorkGiver __instance, Pawn pawn, IntVec3 c, Job __result)
		{
			if (__result != null)
				GrowerScanThrottle.NoteFound(__instance, pawn, c);
		}
	}
}
