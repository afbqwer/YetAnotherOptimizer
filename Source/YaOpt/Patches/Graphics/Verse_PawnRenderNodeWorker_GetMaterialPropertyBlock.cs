using HarmonyLib;
using System.Collections.Generic;
using System.Reflection.Emit;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Returns the node's pre-filled material property block for vanilla material paths.
	/// </summary>
	/// <seealso cref="YaOptSettings.OptParallelMaterialUpdate"/>
	[HarmonyPatch(typeof(PawnRenderNodeWorker))]
	[HarmonyPatch(nameof(PawnRenderNodeWorker.GetMaterialPropertyBlock))]
	internal static class Verse_PawnRenderNodeWorker_GetMaterialPropertyBlock
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptParallelMaterialUpdate.Enabled &&
				PrepatcherState.PreparedMaterialActive &&
				!ParallelPreDrawHelper.BlockedByForeignPatches;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
		{
			var codes = new List<CodeInstruction>(instructions);
			ParallelPreDrawHelper.SetGetMaterialPropertyBlockSkipped(false);
			if (!MatchesTargetSignature())
			{
				ParallelPreDrawHelper.SetGetMaterialPropertyBlockSkipped(true);
				YaOptMod.Warning("PawnRenderNodeWorker.GetMaterialPropertyBlock does not match the expected signature; leaving it unchanged.");
				return codes;
			}
			var matPropBlock = AccessTools.PropertyGetter(typeof(PawnRenderNode), nameof(PawnRenderNode.MatPropBlock));
			if (codes.Count == 0 || matPropBlock == null)
			{
				ParallelPreDrawHelper.SetGetMaterialPropertyBlockSkipped(true);
				YaOptMod.Warning("PawnRenderNodeWorker.GetMaterialPropertyBlock has no instructions or MatPropBlock getter; leaving it unchanged.");
				return codes;
			}

			var label = generator.DefineLabel();
			var first = CodeInstruction.LoadArgument(1);
			first.labels.AddRange(codes[0].labels);
			first.blocks.AddRange(codes[0].blocks);
			codes[0].labels.Clear();
			codes[0].blocks.Clear();

			var result = new List<CodeInstruction>(codes.Count + 9)
			{
				first,
				CodeInstruction.LoadArgument(2),
				CodeInstruction.LoadArgument(3),
				CodeInstruction.Call(typeof(ParallelPreDrawHelper),
					nameof(ParallelPreDrawHelper.TryUsePreparedBlock)),
				new CodeInstruction(OpCodes.Brfalse_S, label),
				CodeInstruction.LoadArgument(1),
				new CodeInstruction(OpCodes.Callvirt, matPropBlock),
				new CodeInstruction(OpCodes.Ret),
				new CodeInstruction(OpCodes.Nop).WithLabels(label)
			};
			result.AddRange(codes);
			return result;
		}

		private static bool MatchesTargetSignature()
		{
			var target = AccessTools.Method(typeof(PawnRenderNodeWorker),
				nameof(PawnRenderNodeWorker.GetMaterialPropertyBlock));
			if (target == null || target.ReturnType != typeof(UnityEngine.MaterialPropertyBlock))
				return false;
			var parameters = target.GetParameters();
			return parameters.Length == 3 &&
				parameters[0].ParameterType == typeof(PawnRenderNode) &&
				parameters[1].ParameterType == typeof(UnityEngine.Material) &&
				parameters[2].ParameterType == typeof(PawnDrawParms);
		}
	}
}