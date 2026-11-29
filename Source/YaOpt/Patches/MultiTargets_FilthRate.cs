using HarmonyLib;
using RimWorld;
using Verse;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace YaOpt.Patches
{
	/// <summary>
	/// Caches filth rate stat lookups with 60-tick intervals.
	/// </summary>
	/// <remarks>
	/// FilthRate is not cacheable in vanilla, so <c>StatWorker</c> never creates its temporary cache
	/// dictionary and the interval is ignored. The matching XML patch turns cacheability on; without
	/// it this transpiler would be a no-op.
	/// </remarks>
	/// <seealso cref="Patches.Xml.PatchOperationSettingGate"/>
	/// <seealso cref="YaOptSettings.OptStatCache"/>
	[HarmonyPatch]
	internal static class MultiTargets_FilthRate
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			yield return AccessTools.Method(typeof(Pawn_FilthTracker),
				nameof(Pawn_FilthTracker.Notify_EnteredNewCell));
			yield return AccessTools.Method(typeof(Alert_AnimalFilth), nameof(Alert_AnimalFilth.CalculateTargets));
		}

		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptStatCache.Enabled;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase method)
		{
			var list = instructions.ToList();
			var replacements = 0;
			var getStatValue = AccessTools.Method(typeof(StatExtension), nameof(StatExtension.GetStatValue),
				new[] { typeof(Thing), typeof(StatDef), typeof(bool), typeof(int) });
			if (getStatValue == null)
				return list;

			for (var i = 1; i < list.Count; i++)
			{
				var instruction = list[i];
				if (instruction.opcode == OpCodes.Call && Equals(instruction.operand, getStatValue) &&
					IsMinusOne(list[i - 1]))
				{
					list[i - 1] = new CodeInstruction(OpCodes.Ldc_I4, 60);
					replacements++;
				}
			}
			if (replacements == 0)
				YaOptMod.Warning($"Could not find a filth-rate stat lookup in {method}; leaving it unchanged.");
			return list;
		}

		private static bool IsMinusOne(CodeInstruction instruction)
		{
			return instruction.opcode == OpCodes.Ldc_I4_M1
				|| (instruction.opcode == OpCodes.Ldc_I4_S && Equals(instruction.operand, (sbyte)-1))
				|| (instruction.opcode == OpCodes.Ldc_I4 && Equals(instruction.operand, -1));
		}
	}
}