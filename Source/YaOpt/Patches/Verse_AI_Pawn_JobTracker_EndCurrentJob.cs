using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse.AI;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Adds a peaceful-idle test to the <c>Wait_MaintainPosture</c> branch of
	/// <see cref="Pawn_JobTracker.EndCurrentJob"/>.
	/// </summary>
	/// <remarks>
	/// The branch is guarded by <c>pather != null &amp;&amp; !pather.Moving</c>. Replacing the
	/// <c>Moving</c> getter with <see cref="MaintainPostureSkip.SkipBranch"/> keeps the null check and
	/// the stack shape, while adding the "pawn is idle and peaceful" condition. When it returns true
	/// the branch is skipped and vanilla falls through to the normal job search, which is the same
	/// outcome as never building the job. Combat and fire keep the vanilla job.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptSkipMaintainPosture"/>
	/// <seealso cref="YaOptSettings.OptMaintainPostureAnyFaction"/>
	/// <seealso cref="MaintainPostureSkip"/>
	[HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob))]
	internal static class Verse_AI_Pawn_JobTracker_EndCurrentJob
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			if (settings?.OptSkipMaintainPosture.Enabled != true)
				return false;
			MaintainPostureSkip.Configure(settings.OptMaintainPostureAnyFaction.Enabled);
			return true;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase method)
		{
			var list = instructions.ToList();
			var movingGetter = AccessTools.PropertyGetter(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.Moving));
			var replacement = AccessTools.Method(typeof(MaintainPostureSkip), nameof(MaintainPostureSkip.SkipBranch));
			if (movingGetter == null || replacement == null)
			{
				YaOptMod.Warning($"Could not resolve the maintain-posture anchors in {method}; leaving it unchanged.");
				return list;
			}

			var index = -1;
			for (var i = 0; i < list.Count; i++)
			{
				var instruction = list[i];
				if ((instruction.opcode == OpCodes.Callvirt || instruction.opcode == OpCodes.Call) &&
					Equals(instruction.operand, movingGetter))
				{
					if (index >= 0)
					{
						YaOptMod.Warning($"Found more than one pather.Moving read in {method}; leaving it unchanged.");
						return list;
					}
					index = i;
				}
			}
			if (index < 0)
			{
				YaOptMod.Warning($"Could not find the pather.Moving read in {method}; leaving it unchanged.");
				return list;
			}

			// Mutate in place so labels and exception blocks stay attached to the instruction.
			list[index].opcode = OpCodes.Call;
			list[index].operand = replacement;
			return list;
		}
	}
}
