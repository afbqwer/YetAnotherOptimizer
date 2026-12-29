using HarmonyLib;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Verse;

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
					 PrepatcherState.PreparedMaterialActive &&
					 !ParallelPreDrawHelper.BlockedByForeignPatches);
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

			var replacement = AccessTools.Method(typeof(ParallelPreDrawHelper), nameof(ParallelPreDrawHelper.FastRecacheRequested));
			if (replacement == null)
				return codes;

			var result = new List<CodeInstruction>(codes.Count);
			foreach (var instruction in codes)
			{
				if (instruction.opcode == OpCodes.Callvirt && Equals(instruction.operand, getRecacheRequested))
				{
					var call = new CodeInstruction(OpCodes.Call, replacement);
					call.labels.AddRange(instruction.labels);
					call.blocks.AddRange(instruction.blocks);
					result.Add(call);
					continue;
				}
				result.Add(instruction);
			}
			return result;
		}

		static void Postfix(PawnDrawParms parms, List<PawnGraphicDrawRequest> ___drawRequests)
		{
			// No option read here: the option is RequiresRestart, and PrepareMaterialPropertyBlocks
			// already returns on the same PreparedMaterialActive flag, which is refreshed at every patch
			// pass. This runs once per visible pawn per frame, so a second full Enabled evaluation is the
			// most expensive thing in the postfix.
			ParallelPreDrawHelper.PrepareMaterialPropertyBlocks(___drawRequests, parms);
		}
	}
}
