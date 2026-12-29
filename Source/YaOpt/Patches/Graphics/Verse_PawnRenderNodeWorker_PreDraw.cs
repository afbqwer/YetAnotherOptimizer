using HarmonyLib;
using System.Collections.Generic;
using System.Reflection.Emit;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Skips the base color write when parallel preparation already filled the node block.
	/// </summary>
	/// <seealso cref="YaOptSettings.OptParallelMaterialUpdate"/>
	[HarmonyPatch(typeof(PawnRenderNodeWorker))]
	[HarmonyPatch(nameof(PawnRenderNodeWorker.PreDraw))]
	internal static class Verse_PawnRenderNodeWorker_PreDraw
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
			ParallelPreDrawHelper.SetPreDrawSkipped(false);
			if (!MatchesTargetSignature())
			{
				ParallelPreDrawHelper.SetPreDrawSkipped(true);
				YaOptMod.Warning("PawnRenderNodeWorker.PreDraw does not match the expected signature; leaving it unchanged.");
				return codes;
			}
			if (codes.Count == 0)
			{
				ParallelPreDrawHelper.SetPreDrawSkipped(true);
				YaOptMod.Warning("PawnRenderNodeWorker.PreDraw has no instructions; leaving it unchanged.");
				return codes;
			}

			var label = generator.DefineLabel();
			var first = CodeInstruction.LoadArgument(1);
			first.labels.AddRange(codes[0].labels);
			first.blocks.AddRange(codes[0].blocks);
			codes[0].labels.Clear();
			codes[0].blocks.Clear();

			var result = new List<CodeInstruction>(codes.Count + 8)
			{
				first,
				CodeInstruction.LoadArgument(2),
				CodeInstruction.LoadArgument(3),
				CodeInstruction.Call(typeof(ParallelPreDrawHelper),
					nameof(ParallelPreDrawHelper.CanUsePreparedBlock)),
				new CodeInstruction(OpCodes.Brfalse_S, label),
				new CodeInstruction(OpCodes.Ret),
				new CodeInstruction(OpCodes.Nop).WithLabels(label)
			};
			result.AddRange(codes);
			return result;
		}

		private static bool MatchesTargetSignature()
		{
			var target = AccessTools.Method(typeof(PawnRenderNodeWorker), nameof(PawnRenderNodeWorker.PreDraw));
			if (target == null || target.ReturnType != typeof(void))
				return false;
			var parameters = target.GetParameters();
			return parameters.Length == 3 &&
				parameters[0].ParameterType == typeof(PawnRenderNode) &&
				parameters[1].ParameterType == typeof(UnityEngine.Material) &&
				parameters[2].ParameterType == typeof(PawnDrawParms);
		}
	}
}