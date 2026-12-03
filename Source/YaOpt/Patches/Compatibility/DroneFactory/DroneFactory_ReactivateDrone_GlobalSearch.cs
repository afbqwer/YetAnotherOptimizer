using System;
using System.Reflection;
using HarmonyLib;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches.Compatibility.DroneFactory
{
	/// <summary>
	/// Makes the drone-reactivation work giver use its own global standby-building list during the
	/// normal work scan instead of first running a region search over every artificial building.
	/// </summary>
	/// <remarks>
	/// <c>JobGiver_Work</c> only reads <c>Prioritized</c> on the automatic scan path. The targeted
	/// emergency/forced-work path does not, so player orders keep their original behaviour. All
	/// reachability, forbidden, reservation and designation checks still run in the mod giver.
	/// </remarks>
	[HarmonyPatch]
	internal static class DroneFactory_ReactivateDrone_GlobalSearch
	{
		private const string TypeName =
			"VanillaQuestsExpandedDroneFactory.WorkGiver_ReactivateDrone";

		private static Type _targetType;
		private static MethodBase _targetMethod;
		private static bool _resolved;

		private static MethodBase Resolve()
		{
			if (_resolved)
				return _targetMethod;
			_resolved = true;

			_targetType = TypeLookup.Get(TypeName);
			if (_targetType == null)
				return null;

			_targetMethod = AccessTools.Method(_targetType, "get_Prioritized");
			if (_targetMethod == null)
			{
				YaOptMod.Warning(
					"VQE reactivate global search: could not find the Prioritized getter; " +
					"leaving the original search path.");
			}
			return _targetMethod;
		}

		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptVqeReactivateDroneGlobalSearch.Enabled == true &&
				Resolve() != null;
		}

		static MethodBase TargetMethod()
		{
			return Resolve();
		}

		static void Postfix(object __instance, ref bool __result)
		{
			// The getter may be inherited from WorkGiver_Scanner and therefore patched on the base
			// type. The exact type check prevents every other scanner from becoming global/prioritized.
			if (__instance != null && __instance.GetType() == _targetType)
				__result = true;
		}
	}
}
