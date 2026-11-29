using HarmonyLib;
using System.Collections.Generic;
using System.Reflection.Emit;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	[HarmonyPatch(typeof(ConnectivitySource))]
	[HarmonyPatch(nameof(ConnectivitySource.UpdateIncrementally))]
	internal static class Verse_ConnectivitySource_UpdateIncrementally
	{
		private static readonly HashSet<IntVec3> _checkedCellsSmall = new HashSet<IntVec3>(256);
		private static readonly HashSet<IntVec3> _checkedCellsBig = new HashSet<IntVec3>(640);

		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptConnectivityUpdate.Enabled;
		}

		private static HashSet<IntVec3> GetCheckedCells(List<IntVec3> cellDeltas)
		{
			var list = cellDeltas.Count > 16 ? _checkedCellsBig : _checkedCellsSmall;
			list.Clear();
			return list;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
		{
			var codes = new List<CodeInstruction>(instructions);
			var checkedCells = AccessTools.Field(typeof(ConnectivitySource), "checkedCells");
			var clear = AccessTools.Method(typeof(HashSet<IntVec3>), nameof(HashSet<IntVec3>.Clear));
			if (codes.Count == 0 || checkedCells == null || clear == null)
				return codes;

			var fieldLoads = 0;
			var clears = 0;
			foreach (var instruction in codes)
			{
				if (instruction.opcode == OpCodes.Ldsfld && Equals(instruction.operand, checkedCells))
					fieldLoads++;
				else if (instruction.opcode == OpCodes.Callvirt && Equals(instruction.operand, clear))
					clears++;
			}
			if (fieldLoads != 2 || clears != 1)
			{
				YaOptMod.Warning($"ConnectivitySource.UpdateIncrementally has an unexpected checkedCells shape ({fieldLoads} loads, {clears} clears); leaving it unchanged.");
				return codes;
			}

			var local = generator.DeclareLocal(typeof(HashSet<IntVec3>));
			var initialization = CodeInstruction.LoadArgument(2);
			initialization.labels.AddRange(codes[0].labels);
			initialization.blocks.AddRange(codes[0].blocks);
			codes[0].labels.Clear();
			codes[0].blocks.Clear();

			var result = new List<CodeInstruction>(codes.Count + 3)
			{
				initialization,
				CodeInstruction.Call(typeof(Verse_ConnectivitySource_UpdateIncrementally), nameof(GetCheckedCells)),
				new CodeInstruction(OpCodes.Stloc, local)
			};
			foreach (var instruction in codes)
			{
				if (instruction.opcode == OpCodes.Ldsfld && Equals(instruction.operand, checkedCells))
				{
					result.Add(CodeInstruction.LoadLocal(local.LocalIndex));
					continue;
				}
				if (instruction.opcode == OpCodes.Callvirt && Equals(instruction.operand, clear))
				{
					result.Add(new CodeInstruction(OpCodes.Pop));
					continue;
				}
				result.Add(instruction);
			}
			return result;
		}
	}
}
