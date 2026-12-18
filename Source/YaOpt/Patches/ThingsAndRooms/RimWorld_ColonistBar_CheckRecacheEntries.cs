using HarmonyLib;
using RimWorld;
using System.Collections.Generic;
using Verse;

namespace YaOpt.Patches
{
	/// <seealso cref="YaOptSettings.OptGetMapPawns"/>
	[HarmonyPatch(typeof(ColonistBar))]
	[HarmonyPatch("CheckRecacheEntries")]
	internal static class RimWorld_ColonistBar_CheckRecacheEntries
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptGetMapPawns.Enabled;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			foreach (var instruction in instructions)
			{
				if (instruction.Calls("get_FreeColonists"))
				{
					yield return CodeInstruction.Call(
						typeof(MapPawnsHelper),
						nameof(MapPawnsHelper.FreeColonistsAndSubhumansControllable));
					continue;
				}
				else if (instruction.Calls("get_ColonySubhumansControllable"))
				{
					yield return CodeInstruction.Call(
						typeof(MapPawnsHelper),
						nameof(MapPawnsHelper.Nothing),
						new[] { typeof(MapPawns) });
					continue;
				}
				yield return instruction;
			}
		}
	}
}