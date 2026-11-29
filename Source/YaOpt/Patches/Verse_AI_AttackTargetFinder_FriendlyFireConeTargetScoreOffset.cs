using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Verse;
using Verse.AI;
using YaOpt.Helpers;
using YaOpt.Helpers.ThreadLocal;

namespace YaOpt.Patches
{
	/// <seealso cref="YaOptSettings.OptAttackTargetFinder"/>
	[HarmonyPatch(typeof(AttackTargetFinder))]
	[HarmonyPatch("FriendlyFireConeTargetScoreOffset")]
	internal static class Verse_AI_AttackTargetFinder_FriendlyFireConeTargetScoreOffset
	{
		private static readonly ThreadLocal<HashSet<IntVec3>> _threadLocalCellSet =
			new ThreadLocal<HashSet<IntVec3>>(ThreadLocalHelper.NewSet<IntVec3>);

		private static readonly ThreadLocal<HashSet<IntVec3>> _threadLocalCellList =
			new ThreadLocal<HashSet<IntVec3>>(ThreadLocalHelper.NewSet<IntVec3>);

		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptAttackTargetFinder.Enabled;
		}

		static IEnumerable<IntVec3> GetCellsWhereBulletFlyThrough(
			Pawn shooter, in ShotReport report, float radius)
		{
			var cellSet = _threadLocalCellSet.Value;
			var cellList = _threadLocalCellList.Value;
			cellSet.Clear();
			cellList.Clear();
			var map = shooter.Map;
			foreach (var dest in GenRadial.RadialCellsAround(report.ShootLine.Dest, radius, true))
			{
				if (!dest.InBounds(map))
					continue;
				var shouldBreak = false;
				var shootLine = new ShootLine(report.ShootLine.Source, dest);
				foreach (var pos in shootLine.Points())
				{
					if (!pos.CanBeSeenOverFast(map))
					{
						shouldBreak = true;
						break;
					}
					if (pos.GetThingList(map).Count > 0 &&
						cellSet.Add(pos))
					{
						cellList.Add(pos);
					}
				}
				if (!shouldBreak && shootLine.Dest.CanBeSeenOverFast(map)
								 && shootLine.Dest.GetThingList(map).Count > 0
								 && cellSet.Add(shootLine.Dest))
				{
					cellList.Add(shootLine.Dest);
				}
			}
			return cellList;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			const int LOCAL_CLOSURE = 0;
			const int LOCAL_PAWN = 1;
			const int LOCAL_RADIUS = 4;
			var codes = new System.Collections.Generic.List<CodeInstruction>(instructions);
			var start = -1;
			var end = -1;
			FieldInfo fieldHitReport = null;
			for (var i = 0; i < codes.Count; i++)
			{
				var instruction = codes[i];
				if (start < 0 && instruction.Calls("Max"))
				{
					start = i;
					continue;
				}
				if (start < 0)
					continue;
				if (instruction.opcode == OpCodes.Ldloc_0)
					end = -2;
				if (end == -2 && instruction.opcode == OpCodes.Ldflda)
					fieldHitReport = instruction.operand as FieldInfo;
				if (end == -2 && instruction.Calls("Distinct"))
				{
					end = i;
					break;
				}
			}

			if (start >= 0 && end < 0)
			{
				YaOptMod.Warning("FriendlyFireConeTargetScoreOffset could not find the end of the vanilla cell scan; leaving the method unchanged.");
				return codes;
			}
			if (end < 0)
				return codes;
			if (fieldHitReport == null)
				throw new MissingFieldException("Cannot find HitReport field for FriendlyFireConeTargetScoreOffset");
			for (var i = start; i <= end; i++)
			{
				if (codes[i].labels.Count != 0 || codes[i].blocks.Count != 0)
				{
					YaOptMod.Warning("FriendlyFireConeTargetScoreOffset found branch or exception metadata inside the vanilla cell scan; leaving the method unchanged.");
					return codes;
				}
			}

			var result = new System.Collections.Generic.List<CodeInstruction>(codes.Count);
			for (var i = 0; i < start; i++)
				result.Add(codes[i]);
			result.Add(CodeInstruction.LoadLocal(LOCAL_PAWN));
			result.Add(CodeInstruction.LoadLocal(LOCAL_CLOSURE));
			result.Add(new CodeInstruction(OpCodes.Ldflda, fieldHitReport));
			result.Add(CodeInstruction.LoadLocal(LOCAL_RADIUS));
			result.Add(CodeInstruction.Call(
				typeof(Verse_AI_AttackTargetFinder_FriendlyFireConeTargetScoreOffset),
				nameof(GetCellsWhereBulletFlyThrough)));
			for (var i = end + 1; i < codes.Count; i++)
				result.Add(codes[i]);
			return result;
		}
	}
}