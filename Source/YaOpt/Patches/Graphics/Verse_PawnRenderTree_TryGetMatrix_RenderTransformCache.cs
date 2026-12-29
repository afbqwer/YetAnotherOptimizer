using HarmonyLib;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Replaces the per-request <see cref="PawnRenderNode.GetTransform"/> call in
	/// <see cref="PawnRenderTree.TryGetMatrix"/> with the pass-scoped cache lookup.
	/// </summary>
	/// <remarks>
	/// The replacement is a static method whose first parameter is the receiver, so only the call
	/// operand and opcode change and the argument stack stays valid. The match is exact and must hit
	/// once; any other shape leaves the instructions untouched.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptRenderNodeTransformCache"/>
	/// <seealso cref="Verse_PawnRenderTree_ParallelPreDraw_RenderTransformCache"/>
	[HarmonyPatch(typeof(PawnRenderTree))]
	[HarmonyPatch(nameof(PawnRenderTree.TryGetMatrix))]
	internal static class Verse_PawnRenderTree_TryGetMatrix_RenderTransformCache
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptRenderNodeTransformCache.Enabled &&
				!PawnTransformCache.BlockedByForeignPatches;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var codes = new List<CodeInstruction>(instructions);
			var target = AccessTools.Method(typeof(PawnRenderNode), nameof(PawnRenderNode.GetTransform));
			var replacement = AccessTools.Method(typeof(PawnTransformCache),
				nameof(PawnTransformCache.GetTransform));
			if (target == null || replacement == null)
			{
				PawnTransformCache.ReportSkipped();
				YaOptMod.Warning("Could not resolve the GetTransform replacement; leaving PawnRenderTree.TryGetMatrix unchanged.");
				return codes;
			}
			if (!HasMatchingSignature(target, replacement))
			{
				PawnTransformCache.ReportSkipped();
				YaOptMod.Warning("PawnTransformCache.GetTransform does not match PawnRenderNode.GetTransform; leaving PawnRenderTree.TryGetMatrix unchanged.");
				return codes;
			}

			var matches = 0;
			foreach (var instruction in codes)
			{
				if (IsGetTransformCall(instruction, target))
					matches++;
			}
			if (matches != 1)
			{
				PawnTransformCache.ReportSkipped();
				YaOptMod.Warning($"Expected one GetTransform call in PawnRenderTree.TryGetMatrix but found {matches}; leaving it unchanged.");
				return codes;
			}

			for (var i = 0; i < codes.Count; i++)
			{
				if (!IsGetTransformCall(codes[i], target))
					continue;
				var call = new CodeInstruction(OpCodes.Call, replacement);
				call.labels.AddRange(codes[i].labels);
				call.blocks.AddRange(codes[i].blocks);
				codes[i] = call;
			}
			PawnTransformCache.ClearSkipped();
			return codes;
		}

		private static bool IsGetTransformCall(CodeInstruction instruction, MethodInfo target)
		{
			return instruction.opcode == OpCodes.Callvirt && Equals(instruction.operand, target);
		}

		private static bool HasMatchingSignature(MethodInfo target, MethodInfo replacement)
		{
			if (target.ReturnType != replacement.ReturnType)
				return false;
			var targetParameters = target.GetParameters();
			var replacementParameters = replacement.GetParameters();
			if (replacementParameters.Length != targetParameters.Length + 1 ||
				replacementParameters[0].ParameterType != typeof(PawnRenderNode))
				return false;

			for (var i = 0; i < targetParameters.Length; i++)
			{
				if (targetParameters[i].ParameterType != replacementParameters[i + 1].ParameterType)
					return false;
			}
			return true;
		}
	}
}