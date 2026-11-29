using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <seealso cref="YaOptSettings.OptGetMapPawns"/>
	[HarmonyPatch(typeof(ThingOwnerUtility))]
	[HarmonyPatch(nameof(ThingOwnerUtility.GetAllThingsRecursively))]
	[HarmonyPatch(new[] { typeof(IThingHolder), typeof(List<Thing>), typeof(bool), typeof(Predicate<IThingHolder>) })]
	internal static class Verse_ThingOwnerUtility_GetAllThingsRecursively
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptGetMapPawns.Enabled;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static void TryAddRange(List<Thing> list, ThingOwner thingOwner)
		{
			if (thingOwner.Any)
				list.AddRange(thingOwner);
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
		{
			var codes = new List<CodeInstruction>(instructions);
			var addRange = AccessTools.Method(typeof(List<Thing>), nameof(List<Thing>.AddRange),
				new[] { typeof(IEnumerable<Thing>) });
			if (addRange == null)
			{
				foreach (var instruction in codes)
					yield return instruction;
				yield break;
			}

			var matches = 0;
			foreach (var instruction in codes)
			{
				if (instruction.opcode == OpCodes.Callvirt && Equals(instruction.operand, addRange))
					matches++;
			}
			if (matches != 1)
			{
				YaOptMod.Warning($"Expected one List<Thing>.AddRange call in ThingOwnerUtility.GetAllThingsRecursively but found {matches}; leaving it unchanged.");
				foreach (var instruction in codes)
					yield return instruction;
				yield break;
			}

			foreach (var instruction in codes)
			{
				if (instruction.opcode == OpCodes.Callvirt && Equals(instruction.operand, addRange))
				{
					yield return CodeInstruction.Call(
						typeof(Verse_ThingOwnerUtility_GetAllThingsRecursively),
						nameof(TryAddRange));
					continue;
				}
				yield return instruction;
			}
		}
	}
}