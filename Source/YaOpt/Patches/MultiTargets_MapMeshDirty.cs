using HarmonyLib;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Throttles map mesh updates to reduce rendering overhead during snow/dust changes.
	/// </summary>
	/// <seealso cref="Helpers.MapMeshUpdateThrottle"/>
	/// <seealso cref="YaOptSettings.OptMapMeshUpdateThrottle"/>
	[HarmonyPatch]
	internal static class MultiTargets_MapMeshDirty
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			yield return AccessTools.Method(typeof(SandGrid), nameof(SandGrid.CheckVisualOrPathCostChange));
			yield return AccessTools.Method(typeof(SandGrid), nameof(SandGrid.MakeMeshDirty));
			yield return AccessTools.Method(typeof(SnowGrid), nameof(SnowGrid.CheckVisualOrPathCostChange));
			yield return AccessTools.Method(typeof(SnowGrid), nameof(SnowGrid.MakeMeshDirty));
			//yield return AccessTools.Method(typeof(PollutionGrid), nameof(PollutionGrid.SetPolluted));
		}

		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptMapMeshUpdateThrottle.Enabled;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase method)
		{
			var list = instructions.ToList();
			var mapMeshDirty = AccessTools.Method(typeof(MapDrawer), nameof(MapDrawer.MapMeshDirty),
				new[] { typeof(IntVec3), typeof(ulong), typeof(bool), typeof(bool) });
			var mapDrawerField = AccessTools.Field(typeof(Map), "mapDrawer");
			var replacement = AccessTools.Method(typeof(MapMeshUpdateThrottle),
				nameof(MapMeshUpdateThrottle.MarkMapDirty));
			if (mapMeshDirty == null || mapDrawerField == null || replacement == null)
				return list;

			var replacements = new System.Collections.Generic.List<int>();
			for (var i = 0; i < list.Count; i++)
			{
				var instruction = list[i];
				if (instruction.opcode != OpCodes.Callvirt || !Equals(instruction.operand, mapMeshDirty))
					continue;
				if (i < 6)
				{
					YaOptMod.Error($"Mismatched IL for method {method.FullName()}: MapMeshDirty call has no receiver shape. Skipped.");
					return list;
				}

				var ldf = list[i - 6];
				if (ldf.opcode != OpCodes.Ldfld || !Equals(ldf.operand, mapDrawerField))
				{
					YaOptMod.Error($"Mismatched IL for method {method.FullName()}: MapMeshDirty receiver is not Map.mapDrawer. Skipped.");
					return list;
				}
				replacements.Add(i);
			}

			if (replacements.Count == 0)
				YaOptMod.Warning($"Could not find a MapMeshDirty call in {method.FullName()}; leaving it unchanged.");
			foreach (var i in replacements)
			{
				var nop = new CodeInstruction(OpCodes.Nop);
				nop.labels.AddRange(list[i - 6].labels);
				nop.blocks.AddRange(list[i - 6].blocks);
				list[i - 6] = nop;

				var call = new CodeInstruction(OpCodes.Call, replacement);
				call.labels.AddRange(list[i].labels);
				call.blocks.AddRange(list[i].blocks);
				list[i] = call;
			}
			return list;
		}
	}
}