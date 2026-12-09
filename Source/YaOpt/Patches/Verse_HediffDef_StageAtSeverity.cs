using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Replaces the reverse stage scan in <c>HediffDef.StageAtSeverity</c> with a binary search over the
	/// precomputed threshold table.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The null-list check stays in the method body untouched, so defs without stages (every injury def in
	/// Core) keep the original one-compare fast path. Only a def with an indexed table pays the helper call.
	/// </para>
	/// <para>
	/// The loop region is replaced, not the whole method: a foreign transpiler that changed the body
	/// outside the loops is preserved. If the expected shape is missing, the original instructions are
	/// returned unchanged and a warning names the method.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptStageAtSeverityBinary"/>
	/// <seealso cref="StageSeverity"/>
	[HarmonyPatch(typeof(HediffDef), nameof(HediffDef.StageAtSeverity))]
	internal static class Verse_HediffDef_StageAtSeverity
	{
		static bool Prepare()
		{
			return PrepatcherState.StageSeverityActive;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
			MethodBase method)
		{
			var list = new List<CodeInstruction>(instructions);
			var stagesField = AccessTools.Field(typeof(HediffDef), nameof(HediffDef.stages));
			var helper = AccessTools.Method(typeof(StageSeverity), nameof(StageSeverity.Resolve),
				new[] { typeof(HediffDef), typeof(float) });
			if (stagesField == null || helper == null)
				return Fallback(list, method);

			var labelIndex = new Dictionary<Label, int>(list.Count);
			for (var i = 0; i < list.Count; i++)
			{
				var labels = list[i].labels;
				for (var j = 0; j < labels.Count; j++)
					labelIndex[labels[j]] = i;
			}

			// if (stages == null) return 0;
			var branch = -1;
			for (var i = 1; i < list.Count; i++)
			{
				if (list[i - 1].opcode != OpCodes.Ldfld || !Equals(list[i - 1].operand, stagesField))
					continue;
				if (list[i].opcode != OpCodes.Brtrue && list[i].opcode != OpCodes.Brtrue_S)
					continue;
				branch = i;
				break;
			}

			if (branch < 0 || branch + 3 >= list.Count ||
				list[branch + 1].opcode != OpCodes.Ldc_I4_0 ||
				list[branch + 2].opcode != OpCodes.Ret)
				return Fallback(list, method);

			var regionStart = branch + 3;
			if (!(list[branch].operand is Label branchTarget) ||
				!labelIndex.TryGetValue(branchTarget, out var targetIndex) ||
				targetIndex != regionStart)
				return Fallback(list, method);

			var last = list.Count - 1;
			if (last <= regionStart + 1 ||
				list[last].opcode != OpCodes.Ret ||
				list[last - 1].opcode != OpCodes.Ldc_I4_0)
				return Fallback(list, method);

			var hasBackwardBranch = false;
			for (var i = regionStart; i <= last; i++)
			{
				if (list[i].blocks.Count != 0)
					return Fallback(list, method);
				if (list[i].operand is Label loopTarget &&
					labelIndex.TryGetValue(loopTarget, out var loopIndex) && loopIndex <= i)
					hasBackwardBranch = true;
			}

			if (!hasBackwardBranch)
				return Fallback(list, method);

			// Only the null check may enter the loop region from outside it.
			for (var i = 0; i < regionStart; i++)
			{
				if (i == branch)
					continue;
				if (list[i].operand is Label external &&
					labelIndex.TryGetValue(external, out var externalIndex) &&
					externalIndex >= regionStart)
					return Fallback(list, method);
			}

			var loadDef = new CodeInstruction(OpCodes.Ldarg_0);
			loadDef.labels.AddRange(list[regionStart].labels);
			var loadSeverity = new CodeInstruction(OpCodes.Ldarg_1);
			var call = new CodeInstruction(OpCodes.Call, helper);
			var ret = new CodeInstruction(OpCodes.Ret);

			list.RemoveRange(regionStart, list.Count - regionStart);
			list.Add(loadDef);
			list.Add(loadSeverity);
			list.Add(call);
			list.Add(ret);
			return list;
		}

		private static List<CodeInstruction> Fallback(List<CodeInstruction> list, MethodBase method)
		{
			YaOptMod.Warning($"Could not find the stage lookup loop in {method}; leaving it unchanged.");
			return list;
		}
	}
}
