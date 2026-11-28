using HarmonyLib;
using System.Collections.Generic;
using System.Reflection.Emit;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches.Early
{
	/// <summary>
	/// Replaces O(N²) duplicate check with O(N) hash lookup for translation injection.
	/// </summary>
	/// <seealso cref="YaOptSettings.OptFastTranslationInjection"/>
	[HarmonyPatch(typeof(DefInjectionPackage))]
	[HarmonyPatch(nameof(DefInjectionPackage.SetDefFieldAtPath))]
	[EarlyPatch]
	internal static class Verse_DefInjectionPackage_SetDefFieldAtPath
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptFastTranslationInjection.Enabled;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
		{
			const int ARG_NORMALIZED_PATH = 8;
			const int ARG_SUGGESTED_PATH = 9;
			const int LOCAL_PATH = 0;
			const int LOCAL_PATH_2 = 1;
			const int LOCAL_HAS_ERROR = 12;
			const int LOCAL_RESULT = 13;

			var codes = new List<CodeInstruction>(instructions);
			var start = -1;
			for (var i = 0; i + 5 < codes.Count; i++)
			{
				if (codes[i].opcode == OpCodes.Ldc_I4_0 &&
					(codes[i + 1].opcode == OpCodes.Stloc_S || codes[i + 1].opcode == OpCodes.Stloc) &&
					codes[i + 1].LocalIndex() == LOCAL_HAS_ERROR &&
					codes[i + 2].opcode == OpCodes.Ldarg_0 &&
					codes[i + 3].LoadsField("injections") &&
					codes[i + 4].Calls("GetEnumerator") &&
					(codes[i + 5].opcode == OpCodes.Stloc_S || codes[i + 5].opcode == OpCodes.Stloc))
				{
					start = i;
					break;
				}
			}

			var end = -1;
			if (start >= 0)
			{
				for (var i = start + 6; i + 4 < codes.Count; i++)
				{
					if (codes[i].opcode == OpCodes.Endfinally &&
						codes[i - 1].Calls("Dispose") &&
						codes[i + 1].opcode == OpCodes.Ldc_I4_0 &&
						(codes[i + 2].opcode == OpCodes.Stloc_S || codes[i + 2].opcode == OpCodes.Stloc) &&
						codes[i + 2].LocalIndex() == LOCAL_RESULT &&
						(codes[i + 3].opcode == OpCodes.Ldloc_S || codes[i + 3].opcode == OpCodes.Ldloc) &&
						codes[i + 3].LocalIndex() == LOCAL_HAS_ERROR &&
						codes[i + 4].opcode == OpCodes.Brtrue)
					{
						end = i;
						break;
					}
				}
			}

			if (start < 0 || end < 0)
			{
				YaOptMod.Warning(
					"Fast translation injection was not applied: unexpected IL in " +
					$"{nameof(DefInjectionPackage)}.{nameof(DefInjectionPackage.SetDefFieldAtPath)}. " +
					"Leaving the original method unchanged.");
				foreach (var instruction in codes)
					yield return instruction;
				yield break;
			}

			var local = generator.DeclareLocal(typeof(DefInjectionPackage.DefInjection));
			Label label = generator.DefineLabel();
			for (var i = 0; i < codes.Count; i++)
			{
				if (i == start)
				{
					yield return new CodeInstruction(OpCodes.Ldc_I4_0);
					yield return new CodeInstruction(OpCodes.Stloc_S, LOCAL_HAS_ERROR);
					// var duplicate = DefInjectionHelper.CheckDuplicateInjection(normalizedPath, path);
					yield return CodeInstruction.LoadArgument(ARG_NORMALIZED_PATH);
					yield return new CodeInstruction(OpCodes.Ldind_Ref);
					yield return CodeInstruction.LoadLocal(LOCAL_PATH);
					yield return CodeInstruction.Call(
						typeof(DefInjectionHelper),
						nameof(DefInjectionHelper.CheckDuplicateInjection));
					yield return CodeInstruction.StoreLocal(local.LocalIndex);
					// if (duplicate != null) {
					yield return CodeInstruction.LoadLocal(local.LocalIndex);
					yield return new CodeInstruction(OpCodes.Brfalse, label);
					//     DefInjectionPackage.loadErrors(duplicate, path2, suggestedPath, this.loadErrors);
					yield return CodeInstruction.LoadLocal(local.LocalIndex);
					yield return CodeInstruction.LoadLocal(LOCAL_PATH_2);
					yield return CodeInstruction.LoadArgument(ARG_SUGGESTED_PATH);
					yield return new CodeInstruction(OpCodes.Ldind_Ref);
					yield return CodeInstruction.LoadArgument(0);
					yield return CodeInstruction.LoadField(
						typeof(DefInjectionPackage),
						nameof(DefInjectionPackage.loadErrors));
					yield return CodeInstruction.Call(
						typeof(DefInjectionHelper),
						nameof(DefInjectionHelper.PrintError));
					//      hasError = true; }
					yield return new CodeInstruction(OpCodes.Ldc_I4_1);
					yield return CodeInstruction.StoreLocal(LOCAL_HAS_ERROR);
					yield return new CodeInstruction(OpCodes.Nop).WithLabels(label);
					// Replace the whole try/finally, including leave/endfinally, to keep valid control flow.
					i = end;
					continue;
				}

				yield return codes[i];
			}
		}
	}
}