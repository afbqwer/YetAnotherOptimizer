using HarmonyLib;
using RimWorld;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	[HarmonyPatch(typeof(JobGiver_BoardOrLeaveGravship), "TryGiveJob")]
	internal static class RimWorld_JobGiver_BoardOrLeaveGravship_TryGiveJob
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptGravshipJobFastExit.Enabled == true;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static Thing FirstOrNull(List<Thing> things)
		{
			return things.Count == 0 ? null : things[0];
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase method)
		{
			var codes = new List<CodeInstruction>(instructions);
			var replacement = AccessTools.Method(
				typeof(RimWorld_JobGiver_BoardOrLeaveGravship_TryGiveJob), nameof(FirstOrNull));
			if (replacement == null)
				return codes;

			var matches = 0;
			for (var i = 1; i < codes.Count; i++)
			{
				if (CanReplace(codes[i], codes[i - 1]))
					matches++;
			}
			if (matches == 0)
			{
				YaOptMod.Warning($"Could not find a gravship FirstOrDefault call in {method}; leaving it unchanged.");
				return codes;
			}

			for (var i = 1; i < codes.Count; i++)
			{
				if (CanReplace(codes[i], codes[i - 1]))
				{
					var call = new CodeInstruction(OpCodes.Call, replacement);
					call.labels.AddRange(codes[i].labels);
					call.blocks.AddRange(codes[i].blocks);
					codes[i] = call;
				}
			}
			return codes;
		}

		private static bool CanReplace(CodeInstruction instruction, CodeInstruction previous)
		{
			if (!instruction.Calls(nameof(Enumerable.FirstOrDefault)) ||
				!(instruction.operand is MethodInfo method) ||
				method.DeclaringType != typeof(Enumerable) ||
				!method.IsGenericMethod || method.GetGenericArguments()[0] != typeof(Thing))
			{
				return false;
			}

			return previous?.operand is MethodInfo provider &&
				provider.ReturnType == typeof(List<Thing>);
		}
	}
}
