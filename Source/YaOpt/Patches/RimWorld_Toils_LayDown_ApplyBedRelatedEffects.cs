using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Routes the per-tick bed rest effectiveness lookup in
	/// <c>Toils_LayDown.ApplyBedRelatedEffects</c> through <see cref="BedRestStatCache"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Only the operand changes: <c>StatExtension.GetStatValue</c> and the replacement take the
	/// same <c>(Thing, StatDef, bool, int)</c> arguments and return <c>float</c>, so the evaluation
	/// stack and every branch label stay exactly where vanilla put them. The caller keeps its
	/// <c>bed == null</c> and <c>StatListContains</c> guards, and only the value lookup itself is
	/// redirected.
	/// </para>
	/// <para>
	/// The method contains exactly one such call. A different count means the shape moved and the
	/// method is left untouched, so vanilla behaviour survives.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptBedRestStatCache"/>
	/// <seealso cref="BedRestStatCache"/>
	[HarmonyPatch(typeof(Toils_LayDown), "ApplyBedRelatedEffects")]
	internal static class RimWorld_Toils_LayDown_ApplyBedRelatedEffects
	{
		static bool Prepare()
		{
			return PrepatcherState.BedRestStatActive;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
			MethodBase method)
		{
			var list = new List<CodeInstruction>(instructions);
			var getStatValue = AccessTools.Method(typeof(StatExtension), nameof(StatExtension.GetStatValue),
				new[] { typeof(Thing), typeof(StatDef), typeof(bool), typeof(int) });
			var replacement = AccessTools.Method(typeof(BedRestStatCache),
				nameof(BedRestStatCache.GetStatValue),
				new[] { typeof(Thing), typeof(StatDef), typeof(bool), typeof(int) });
			var statField = AccessTools.Field(typeof(StatDefOf), nameof(StatDefOf.BedRestEffectiveness));
			if (getStatValue == null || replacement == null || statField == null)
			{
				YaOptMod.Warning(
					$"Could not resolve the bed rest effectiveness anchors in {method}; leaving it unchanged.");
				return list;
			}

			var index = -1;
			for (var i = 0; i < list.Count; i++)
			{
				var instruction = list[i];
				if (instruction.opcode != OpCodes.Call || !Equals(instruction.operand, getStatValue))
					continue;

				if (index >= 0)
				{
					YaOptMod.Warning(
						$"Found more than one GetStatValue call in {method}; leaving it unchanged.");
					return list;
				}

				// The stat must be pushed as a field read of BedRestEffectiveness. Matching the
				// operand alone would also accept any future call to the same helper for another
				// stat, which this cache does not answer.
				if (i < 3 || list[i - 3].opcode != OpCodes.Ldsfld ||
					!Equals(list[i - 3].operand, statField))
				{
					YaOptMod.Warning(
						$"The GetStatValue call in {method} does not read BedRestEffectiveness; leaving it unchanged.");
					return list;
				}

				index = i;
			}

			if (index < 0)
			{
				YaOptMod.Warning(
					$"Could not find the bed rest effectiveness GetStatValue call in {method}; leaving it unchanged.");
				return list;
			}

			// Only the operand changes, so the label and exception block lists on the instruction
			// stay where vanilla put them.
			list[index].operand = replacement;
			return list;
		}
	}
}
