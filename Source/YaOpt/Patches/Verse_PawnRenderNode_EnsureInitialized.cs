using HarmonyLib;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Replaces recursive RecacheRequested check with inlined fast path for shallow render trees.
	/// </summary>
	/// <seealso cref="YaOptSettings.OptFastRecacheRequested"/>
	[HarmonyPatch(typeof(PawnRenderNode))]
	[HarmonyPatch(nameof(PawnRenderNode.EnsureInitialized))]
	internal static class Verse_PawnRenderNode_EnsureInitialized
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptFastRecacheRequested.Enabled;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var codes = new List<CodeInstruction>(instructions);
			var getRecacheRequested = AccessTools.PropertyGetter(typeof(PawnRenderNode), "RecacheRequested");
			if (getRecacheRequested == null)
			{
				YaOptMod.Warning("Could not resolve PawnRenderNode.RecacheRequested; leaving EnsureInitialized unchanged.");
				return codes;
			}

			var matches = 0;
			foreach (var instruction in codes)
			{
				if (instruction.opcode == OpCodes.Callvirt && Equals(instruction.operand, getRecacheRequested))
					matches++;
			}
			if (matches == 0)
				YaOptMod.Warning("Could not find a RecacheRequested call in PawnRenderNode.EnsureInitialized; leaving it unchanged.");

			foreach (var instruction in codes)
			{
				if (instruction.opcode == OpCodes.Callvirt && Equals(instruction.operand, getRecacheRequested))
					instruction.opcode = OpCodes.Call;
					instruction.operand = AccessTools.Method(typeof(ParallelPreDrawHelper), nameof(ParallelPreDrawHelper.FastRecacheRequested));
			}
			return codes;
		}
	}
}