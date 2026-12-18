using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Supplies the temporary-stat-cache interval for the one
	/// <see cref="StatDefOf.PainShockThreshold"/> read in <see cref="Pawn_HealthTracker.InPainShock"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is the stat's only reader in vanilla, and the getter is the only place that needs the
	/// window, so the interval is baked into this call site rather than handed to every caller through
	/// <see cref="Helpers.StatIntervalTable"/>. A mod that reads the stat elsewhere keeps the exact
	/// value, and the table pays one array element less.
	/// </para>
	/// <para>
	/// The XML patch still marks the stat cacheable, and
	/// <see cref="Verse_HediffSet_DirtyCache"/> still drops the pawn's entry: a hediff stage is what
	/// moves pain offsets behind the caller's back, and nothing in vanilla invalidates the temporary
	/// cache by itself.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptStatCache"/>
	/// <seealso cref="MultiTargets_ComfortableTemperature"/>
	/// <seealso cref="RimWorld_FoodUtility_NutritionForEater"/>
	[HarmonyPatch]
	internal static class Verse_Pawn_HealthTracker_InPainShock
	{
		private const int CacheInterval = 120;

		static MethodBase TargetMethod()
		{
			return AccessTools.PropertyGetter(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.InPainShock));
		}

		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptStatCache.Enabled;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase method)
		{
			var list = new List<CodeInstruction>(instructions);
			var thresholdField = AccessTools.Field(typeof(StatDefOf), nameof(StatDefOf.PainShockThreshold));
			var getStatValue = AccessTools.Method(typeof(StatExtension), nameof(StatExtension.GetStatValue),
				new[] { typeof(Thing), typeof(StatDef), typeof(bool), typeof(int) });
			if (thresholdField == null || getStatValue == null)
				return list;

			var targetIndex = -1;
			for (var i = 3; i < list.Count; i++)
			{
				if (list[i].opcode != OpCodes.Call || !Equals(list[i].operand, getStatValue))
					continue;

				// Anchor on the stat and on applyPostProcess so no other stat read can be rewritten if
				// this getter grows a second lookup.
				if (!IsMinusOne(list[i - 1]))
					continue;
				if (list[i - 2].opcode != OpCodes.Ldc_I4_1)
					continue;
				if (list[i - 3].opcode != OpCodes.Ldsfld || !Equals(list[i - 3].operand, thresholdField))
					continue;

				// Exactly one lookup must match the vanilla shape. More than one means a foreign IL
				// change, so the method is left untouched instead of partially patched.
				if (targetIndex != -1)
					return list;

				targetIndex = i - 1;
			}

			if (targetIndex < 0)
			{
				YaOptMod.Warning($"Could not find the pain-shock stat lookup in {method}; leaving it unchanged.");
				return list;
			}

			var cached = new CodeInstruction(OpCodes.Ldc_I4, CacheInterval);
			cached.labels.AddRange(list[targetIndex].labels);
			cached.blocks.AddRange(list[targetIndex].blocks);
			list[targetIndex] = cached;
			return list;
		}

		private static bool IsMinusOne(CodeInstruction instruction)
		{
			if (instruction.opcode == OpCodes.Ldc_I4_M1)
				return true;
			if (instruction.opcode == OpCodes.Ldc_I4_S)
				return instruction.operand is sbyte shortValue && shortValue == -1;
			return instruction.opcode == OpCodes.Ldc_I4 && instruction.operand is int intValue && intValue == -1;
		}
	}
}
