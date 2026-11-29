using HarmonyLib;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Replaces <see cref="PawnRenderTree.ComputeMatrix"/> with the fused SIMD implementation.
	/// </summary>
	/// <remarks>
	/// The replacement is a static method with the receiver as its first parameter, so only the call
	/// operand changes and the argument stack stays valid. The target call is the only one in
	/// <see cref="PawnRenderTree.TryGetMatrix"/>; if that shape is missing the instructions are left
	/// untouched.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptComputeMatrixBurst"/>
	[HarmonyPatch(typeof(PawnRenderTree))]
	[HarmonyPatch(nameof(PawnRenderTree.TryGetMatrix))]
	internal static class Verse_PawnRenderTree_TryGetMatrix
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptComputeMatrixBurst.Enabled;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var codes = new List<CodeInstruction>(instructions);
			var replacement = AccessTools.Method(typeof(PawnMatrixHelper), nameof(PawnMatrixHelper.ComputeMatrix));
			var target = AccessTools.Method(typeof(PawnRenderTree), "ComputeMatrix");
			if (replacement == null || target == null)
			{
				YaOptMod.Warning("Could not resolve the ComputeMatrix replacement; leaving PawnRenderTree.TryGetMatrix unchanged.");
				return codes;
			}

			var matches = 0;
			foreach (var instruction in codes)
			{
				if (instruction.opcode == OpCodes.Call && Equals(instruction.operand, target))
					matches++;
			}
			if (matches != 1)
			{
				YaOptMod.Warning($"Expected one ComputeMatrix call in PawnRenderTree.TryGetMatrix but found {matches}; leaving it unchanged.");
				return codes;
			}

			foreach (var instruction in codes)
			{
				if (instruction.opcode == OpCodes.Call && Equals(instruction.operand, target))
					instruction.operand = replacement;
			}
			return codes;
		}
	}
}