using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Replaces the region breadth-first <see cref="PawnUtility.EnemiesAreNearby"/> call inside
	/// <see cref="Pawn_MindState.MindStateTickInterval"/> with the radius check in
	/// <see cref="HostileTargetPresence.EnemiesAreNearby"/>.
	/// </summary>
	/// <remarks>
	/// Only the call site in this method is rewritten; the global helper keeps vanilla behaviour for
	/// every other caller. The replacement has the same six-parameter signature, so the existing
	/// argument pushes and the <c>call</c> instruction keep the evaluation stack balanced.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptEnemyPresenceShortCircuit"/>
	/// <seealso cref="HostileTargetPresence"/>
	[HarmonyPatch(typeof(Pawn_MindState), nameof(Pawn_MindState.MindStateTickInterval))]
	internal static class Verse_AI_Pawn_MindState_MindStateTickInterval
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptEnemyPresenceShortCircuit.Enabled == true;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase method)
		{
			var list = instructions.ToList();
			var target = AccessTools.Method(typeof(PawnUtility), nameof(PawnUtility.EnemiesAreNearby),
				new[] { typeof(Pawn), typeof(int), typeof(bool), typeof(float), typeof(int), typeof(bool) });
			var replacement = AccessTools.Method(typeof(HostileTargetPresence), nameof(HostileTargetPresence.EnemiesAreNearby),
				new[] { typeof(Pawn), typeof(int), typeof(bool), typeof(float), typeof(int), typeof(bool) });
			if (target == null || replacement == null)
			{
				YaOptMod.Warning($"Could not resolve the enemy-presence anchors in {method}; leaving it unchanged.");
				return list;
			}

			var index = -1;
			for (var i = 0; i < list.Count; i++)
			{
				if (list[i].opcode == OpCodes.Call && Equals(list[i].operand, target))
				{
					if (index >= 0)
					{
						YaOptMod.Warning($"Found more than one EnemiesAreNearby call in {method}; leaving it unchanged.");
						return list;
					}
					index = i;
				}
			}
			if (index < 0)
			{
				YaOptMod.Warning($"Could not find the EnemiesAreNearby call in {method}; leaving it unchanged.");
				return list;
			}

			// Mutate in place so labels and exception blocks stay attached to the instruction.
			list[index].operand = replacement;
			return list;
		}
	}
}
