using HarmonyLib;
using RimWorld;
using System.Collections.Generic;
using System.Reflection.Emit;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Optimizes IdeoTick by iterating only precepts with overridden tick methods.
	/// </summary>
	/// <seealso cref="YaOptSettings.OptIdeoCheck"/>
	[HarmonyPatch(typeof(Ideo))]
	[HarmonyPatch(nameof(Ideo.IdeoTick))]
	internal static class RimWorld_Ideo_IdeoTick
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptIdeoCheck.Enabled;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
		{
			var codes = new List<CodeInstruction>(instructions);
			var precepts = AccessTools.Field(typeof(Ideo), "precepts");
			if (codes.Count == 0 || precepts == null)
				return codes;

			var fieldLoads = 0;
			foreach (var instruction in codes)
			{
				if (instruction.opcode == OpCodes.Ldfld && Equals(instruction.operand, precepts))
					fieldLoads++;
			}
			if (fieldLoads == 0)
			{
				YaOptMod.Warning("Could not find the precepts field in Ideo.IdeoTick; leaving it unchanged.");
				return codes;
			}

			var local = generator.DeclareLocal(typeof(List<Precept>));
			var initialization = CodeInstruction.LoadArgument(0);
			initialization.labels.AddRange(codes[0].labels);
			initialization.blocks.AddRange(codes[0].blocks);
			codes[0].labels.Clear();
			codes[0].blocks.Clear();

			var result = new List<CodeInstruction>(codes.Count + 3)
			{
				initialization,
				CodeInstruction.Call(typeof(IdeoHelper), nameof(IdeoHelper.GetPreceptsWithOverridenTick)),
				new CodeInstruction(OpCodes.Stloc, local)
			};
			foreach (var instruction in codes)
			{
				if (instruction.opcode == OpCodes.Ldfld && Equals(instruction.operand, precepts))
				{
					result.Add(new CodeInstruction(OpCodes.Pop));
					result.Add(CodeInstruction.LoadLocal(local.LocalIndex));
					continue;
				}
				result.Add(instruction);
			}
			return result;
		}
	}
}