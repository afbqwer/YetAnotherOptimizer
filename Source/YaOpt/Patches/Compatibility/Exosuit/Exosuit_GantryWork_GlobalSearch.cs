using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using YaOpt.Helpers;

namespace YaOpt.Patches.Compatibility.Exosuit
{
	/// <summary>
	/// Makes both maintenance-bay work givers use their own global bay list during the normal work
	/// scan instead of first running a region search over every artificial building.
	/// </summary>
	/// <remarks>
	/// Both types currently inherit <c>Prioritized</c> from <c>WorkGiver_Scanner</c>, so they resolve
	/// to the same MethodBase and Harmony must install only one patch. The postfix checks the exact
	/// runtime type because patching the inherited base getter otherwise affects every scanner.
	/// </remarks>
	[HarmonyPatch]
	internal static class Exosuit_GantryWork_GlobalSearch
	{
		private const string ModuleTypeName = "Exosuit.WorkGiver_ModuleAtGantry";
		private const string RepairTypeName = "Exosuit.WorkGiver_RepairAtGantry";

		private static Type _moduleType;
		private static Type _repairType;
		private static bool _resolved;

		private static List<MethodBase> _targets;

		private static List<MethodBase> ResolveTargets()
		{
			if (_resolved)
				return _targets;
			_resolved = true;
			_targets = new List<MethodBase>(2);

			_moduleType = TypeLookup.Get(ModuleTypeName);
			_repairType = TypeLookup.Get(RepairTypeName);
			AddTarget(_moduleType, "module");
			AddTarget(_repairType, "repair");
			return _targets;
		}

		private static void AddTarget(Type type, string label)
		{
			if (type == null)
				return;
			var method = AccessTools.Method(type, "get_Prioritized");
			if (method == null)
			{
				YaOptMod.Warning(
					$"Exosuit {label} gantry global search: could not find the Prioritized getter; " +
					"leaving that giver on the original search path.");
				return;
			}
			if (!_targets.Contains(method))
				_targets.Add(method);
		}

		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptExosuitGantryGlobalSearch.Enabled == true &&
				ResolveTargets().Count > 0;
		}

		static IEnumerable<MethodBase> TargetMethods()
		{
			return ResolveTargets();
		}

		static void Postfix(object __instance, ref bool __result)
		{
			var type = __instance?.GetType();
			if (type == _moduleType || type == _repairType)
				__result = true;
		}
	}
}
