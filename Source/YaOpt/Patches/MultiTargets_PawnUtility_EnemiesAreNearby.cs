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
	/// Replaces every vanilla <see cref="PawnUtility.EnemiesAreNearby"/> call site with the radius
	/// check in <see cref="HostileTargetPresence.EnemiesAreNearby"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The vanilla method walks up to <c>regionsToScan</c> regions breadth-first and tests every
	/// attack target it meets. The four vanilla callers ask the same question often enough for that
	/// walk to matter: <see cref="Pawn_MindState"/> every 100 ticks per spawned pawn,
	/// <see cref="Pawn_JobTracker"/> on every expiry of a job that requires nearby enemies,
	/// <see cref="ThinkNode_ConditionalUnderCombatPressure"/> inside the think tree and
	/// <see cref="CompHunterDrone"/> every 30 ticks per drone.
	/// </para>
	/// <para>
	/// Only the call operands are swapped; the argument pushes are untouched, so every other caller
	/// of <see cref="PawnUtility.EnemiesAreNearby"/>, including mods that call it directly, keeps the
	/// vanilla region scan. The replacement has the same six-parameter signature.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptEnemyPresenceShortCircuit"/>
	/// <seealso cref="HostileTargetPresence"/>
	[HarmonyPatch]
	internal static class MultiTargets_PawnUtility_EnemiesAreNearby
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptEnemyPresenceShortCircuit.Enabled == true;
		}

		static IEnumerable<MethodBase> TargetMethods()
		{
			var target = AccessTools.Method(typeof(Pawn_MindState),
				nameof(Pawn_MindState.MindStateTickInterval), new[] { typeof(int) });
			if (target != null)
				yield return target;
			else
				YaOptMod.Warning("Could not resolve Pawn_MindState.MindStateTickInterval; the enemy-presence shortcut skips it.");

			target = AccessTools.Method(typeof(Pawn_JobTracker),
				nameof(Pawn_JobTracker.JobTrackerTickInterval), new[] { typeof(int) });
			if (target != null)
				yield return target;
			else
				YaOptMod.Warning("Could not resolve Pawn_JobTracker.JobTrackerTickInterval; the enemy-presence shortcut skips it.");

			// Satisfied is a protected virtual override, which the publicizer leaves protected.
			target = AccessTools.Method(typeof(ThinkNode_ConditionalUnderCombatPressure), "Satisfied");
			if (target != null)
				yield return target;
			else
				YaOptMod.Warning("Could not resolve ThinkNode_ConditionalUnderCombatPressure.Satisfied; the enemy-presence shortcut skips it.");

			target = AccessTools.Method(typeof(CompHunterDrone),
				nameof(CompHunterDrone.CompTickInterval), new[] { typeof(int) });
			if (target != null)
				yield return target;
			else
				YaOptMod.Warning("Could not resolve CompHunterDrone.CompTickInterval; the enemy-presence shortcut skips it.");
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

			var replaced = 0;
			for (var i = 0; i < list.Count; i++)
			{
				if (list[i].opcode != OpCodes.Call || !Equals(list[i].operand, target))
					continue;
				// Mutate the operand in place so labels and exception blocks stay attached.
				list[i].operand = replacement;
				replaced++;
			}
			if (replaced == 0)
			{
				YaOptMod.Warning($"Could not find the EnemiesAreNearby call in {method}; leaving it unchanged.");
				return list;
			}
			return list;
		}
	}
}
