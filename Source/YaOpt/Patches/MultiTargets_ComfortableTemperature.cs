using HarmonyLib;
using RimWorld;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Caches comfortable temperature stat lookups with a 120-tick interval.
	/// </summary>
	/// <remarks>
	/// The window can be this long because both things that move the value behind the caller's back are
	/// invalidated by event: apparel by
	/// <see cref="RimWorld_Pawn_ApparelTracker_Notify_ApparelChanged"/> and hediffs by
	/// <see cref="Verse_HediffSet_DirtyCache"/>, each of which drops the entry on the spot. What is left
	/// is race and genes, which never change at runtime.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptStatCache"/>
	[HarmonyPatch]
	internal static class MultiTargets_ComfortableTemperature
	{
		/// <summary>Replaces the interval vanilla passes at these call sites.</summary>
		private const int ComfortTemperatureInterval = 120;

		static IEnumerable<MethodBase> TargetMethods()
		{
			yield return AccessTools.Method(typeof(GenTemperature),
				nameof(GenTemperature.ComfortableTemperatureRange),
				new[] { typeof(Pawn) });
			yield return AccessTools.Method(typeof(GenTemperature),
				nameof(GenTemperature.ComfortableTemperatureRange),
				new[] { typeof(Pawn), typeof(List<ThingStuffPair>) });
			yield return AccessTools.Method(typeof(Alert_NeedWarmClothes), nameof(Alert_NeedWarmClothes.AnyColonistsNeedWarmClothes));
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
					IsDefaultInterval(list[i - 1]))
				{
					list[i - 1] = new CodeInstruction(OpCodes.Ldc_I4, ComfortTemperatureInterval);
					replacements++;
				}
			}
			if (replacements == 0)
				YaOptMod.Warning($"Could not find a comfortable-temperature stat lookup in {method}; leaving it unchanged.");
			return list;
		}

		private static bool IsDefaultInterval(CodeInstruction instruction)
		{
			return instruction.opcode == OpCodes.Ldc_I4_M1
				|| instruction.opcode == OpCodes.Ldc_I4_1
				|| (instruction.opcode == OpCodes.Ldc_I4_S && (Equals(instruction.operand, (sbyte)-1) || Equals(instruction.operand, (sbyte)1)))
				|| (instruction.opcode == OpCodes.Ldc_I4 && (Equals(instruction.operand, -1) || Equals(instruction.operand, 1)));
		}
	}
}