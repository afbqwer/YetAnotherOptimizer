using HarmonyLib;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Replaces recursive render-node recache checks with the compatibility-aware fast path and
	/// fills material property blocks after the draw-request list is rebuilt.
	/// </summary>
	/// <seealso cref="YaOptSettings.OptFastRecacheRequested"/>
	/// <seealso cref="YaOptSettings.OptParallelMaterialUpdate"/>
	[HarmonyPatch(typeof(PawnRenderTree))]
	[HarmonyPatch(nameof(PawnRenderTree.ParallelPreDraw))]
	internal static class Verse_PawnRenderTree_ParallelPreDraw
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptFastRecacheRequested.Enabled ||
					(YaOptGlobal.Settings.OptParallelMaterialUpdate.Enabled &&
					 PrepatcherState.PreparedMaterialActive);
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var codes = new List<CodeInstruction>(instructions);
			var fastRecache = YaOptGlobal.Settings.OptFastRecacheRequested.Enabled;
			var getRecacheRequested = AccessTools.PropertyGetter(typeof(PawnRenderNode), "RecacheRequested");
			if (!fastRecache)
				return codes;
			if (getRecacheRequested == null)
			{
				YaOptMod.Warning("Could not resolve PawnRenderNode.RecacheRequested; leaving ParallelPreDraw unchanged.");
				return codes;
			}

			var matches = 0;
			foreach (var instruction in codes)
			{
				if (instruction.opcode == OpCodes.Callvirt && Equals(instruction.operand, getRecacheRequested))
					matches++;
			}
			if (matches == 0)
				YaOptMod.Warning("Could not find a RecacheRequested call in PawnRenderTree.ParallelPreDraw; leaving it unchanged.");

			foreach (var instruction in codes)
			{
				if (instruction.opcode == OpCodes.Callvirt && Equals(instruction.operand, getRecacheRequested))
					instruction.opcode = OpCodes.Call;
					instruction.operand = AccessTools.Method(typeof(ParallelPreDrawHelper), nameof(ParallelPreDrawHelper.FastRecacheRequested));
			}
			return codes;
		}

		static void Postfix(PawnDrawParms parms, List<PawnGraphicDrawRequest> ___drawRequests)
		{
			if (!YaOptGlobal.Settings.OptParallelMaterialUpdate.Enabled ||
				!PrepatcherState.PreparedMaterialActive)
				return;

			ParallelPreDrawHelper.PrepareMaterialPropertyBlocks(___drawRequests, parms);
		}
	}
}
