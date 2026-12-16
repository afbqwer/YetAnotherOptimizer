using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;
using Verse.AI;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Reuses one local <see cref="Verse.AI.Toil"/> across the repeated <c>CurToil</c> getter calls
	/// inside <see cref="Verse.AI.JobDriver.DriverTick"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla calls <c>get_CurToil()</c> eleven times per tick: the initial null check, once after
	/// <see cref="JobDriver.CheckCurrentToilEndOrFail"/> returns false, three times for the
	/// <c>defaultCompleteMode</c> branches, twice around the <c>preTickActions</c> null check and loop
	/// capture, once in the loop body, once in the loop condition, and twice for <c>tickAction</c>.
	/// The getter reads <c>curToilIndex</c>, <c>toils</c>, <c>job</c> and <c>pawn.CurJob</c>, so each
	/// call repeats those field reads.
	/// </para>
	/// <para>
	/// The rewrite keeps the existing local slot <c>[1]</c> (the vanilla <c>curToil</c> local). The
	/// initial read is stored there; after <c>CheckCurrentToilEndOrFail</c> returns false the getter is
	/// called once more and the local refreshed, because a condition callback may have switched the
	/// toil or job even when the check reports Ongoing. The three complete-mode branches, the
	/// <c>preTickActions</c> null branch, the loop capture, loop body and loop condition then read the
	/// local. The per-callback check still calls the real getter and compares it against the local: a
	/// pre-tick action that switches toil or job must still abort the tick. Only when that real
	/// comparison passed (or there were no pre-tick actions) may the <c>tickAction</c> null check and
	/// invoke reuse the local.
	/// </para>
	/// <para>
	/// The transpiler matches the complete vanilla shape before changing anything. A missing, doubled
	/// or unexpected anchor leaves the saved original instruction list untouched; no branch target,
	/// label or exception block is moved, and the evaluation stack stays balanced.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptDriverTickToilReuse"/>
	[HarmonyPatch(typeof(JobDriver))]
	[HarmonyPatch(nameof(JobDriver.DriverTick))]
	internal static class Verse_AI_JobDriver_DriverTick_ReuseCurToil
	{
		private const string SkippedKey = "YaOpt.Setting.Option.DriverTickToilReuse.Skipped";

		private static readonly MethodInfo DriverTickTarget =
			AccessTools.Method(typeof(JobDriver), nameof(JobDriver.DriverTick));

		private static readonly MethodInfo GetCurToil =
			AccessTools.Method(typeof(JobDriver), "get_CurToil", Type.EmptyTypes);

		private static readonly MethodInfo CheckEndOrFail =
			AccessTools.Method(typeof(JobDriver), nameof(JobDriver.CheckCurrentToilEndOrFail));

		private static readonly FieldInfo PreTickActions =
			AccessTools.Field(typeof(Toil), nameof(Toil.preTickActions));

		private static readonly FieldInfo TickAction =
			AccessTools.Field(typeof(Toil), nameof(Toil.tickAction));

		private static readonly FieldInfo DefaultCompleteMode =
			AccessTools.Field(typeof(Toil), nameof(Toil.defaultCompleteMode));

		/// <summary>
		/// Mirrors an install refusal into the settings row, which shows a marker and this reason
		/// instead of looking active while the vanilla body stays in place.
		/// </summary>
		private static void ReportSkip(string reason)
		{
			var option = YaOptGlobal.Settings?.OptDriverTickToilReuse;
			if (option == null)
				return;

			var text = reason ?? string.Empty;
			if (option.RuntimeSkipReason == text)
				return;

			option.RuntimeSkipReason = text;
			YaOptGlobal.InvalidateMarkers();
		}

		private static void ReportSkipped()
		{
			ReportSkip(SkippedKey.Translate().ToString());
		}

		static bool Prepare()
		{
			if (YaOptGlobal.Settings.OptDriverTickToilReuse.Enabled != true)
			{
				ReportSkip(string.Empty);
				return false;
			}

			if (DriverTickTarget == null || GetCurToil == null || CheckEndOrFail == null ||
				PreTickActions == null || TickAction == null || DefaultCompleteMode == null)
			{
				YaOptMod.Warning("Driver tick toil reuse: JobDriver.DriverTick or one of its members " +
					"could not be resolved; the option is inactive.");
				ReportSkipped();
				return false;
			}

			var locals = DriverTickTarget.GetMethodBody()?.LocalVariables;
			if (locals == null || locals.Count <= 1 || locals[1].LocalType != typeof(Toil))
			{
				YaOptMod.Warning("Driver tick toil reuse: JobDriver.DriverTick local slot [1] is not a " +
					"Toil; the option is inactive.");
				ReportSkipped();
				return false;
			}

			ReportSkip(string.Empty);
			return true;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
			MethodBase __originalMethod)
		{
			var list = new List<CodeInstruction>(instructions);

			// Collect every CurToil getter call first. The vanilla shape has exactly eleven; a
			// different count means either a game update reshaped the method or a foreign transpiler
			// already rewrote it, so the whole body is left untouched.
			var getterCalls = new List<int>();
			var checkCalls = new List<int>();
			for (var i = 0; i < list.Count; i++)
			{
				if (list[i].opcode == OpCodes.Call && Equals(list[i].operand, GetCurToil))
					getterCalls.Add(i);
				else if (list[i].opcode == OpCodes.Call && Equals(list[i].operand, CheckEndOrFail))
					checkCalls.Add(i);
			}

			if (getterCalls.Count != 11)
			{
				Fail("expected eleven get_CurToil calls, found " + getterCalls.Count);
				return list;
			}
			if (checkCalls.Count != 1)
			{
				Fail("expected one CheckCurrentToilEndOrFail call, found " + checkCalls.Count);
				return list;
			}

			var g = getterCalls.ToArray();
			var check = checkCalls[0];
			var bodyCount = list.Count;

			bool At(int index) => index >= 0 && index < bodyCount;

			// Strict source order: g[0] < check < g[1] < ... < g[10]. A foreign transpiler that
			// reordered or duplicated calls does not match this layout.
			for (var i = 1; i < g.Length; i++)
			{
				if (g[i] <= g[i - 1])
				{
					Fail("get_CurToil calls are not in strict source order");
					return list;
				}
			}
			if (!(g[0] < check && check < g[1]))
			{
				Fail("getter/check/getter ordering did not match");
				return list;
			}

			// Every getter call is preceded by ldarg.0 in the vanilla body.
			for (var i = 0; i < g.Length; i++)
			{
				if (!At(g[i] - 1) || list[g[i] - 1].opcode != OpCodes.Ldarg_0)
				{
					Fail("get_CurToil call at offset " + g[i] + " is not preceded by ldarg.0");
					return list;
				}
			}

			// G[0]: initial null check. The next instruction branches on the loaded Toil.
			if (!At(g[0] + 1) || !IsBrtrue(list[g[0] + 1].opcode))
			{
				Fail("initial CurToil null-check anchor did not match");
				return list;
			}

			// CheckCurrentToilEndOrFail call: preceded by ldarg.0, followed by brfalse to the
			// after-check branch. G[1] is the first getter after it.
			if (!At(check - 1) || !At(check + 1) ||
				list[check - 1].opcode != OpCodes.Ldarg_0 ||
				!IsBrfalse(list[check + 1].opcode))
			{
				Fail("CheckCurrentToilEndOrFail anchor did not match");
				return list;
			}

			// G[1..3]: the three defaultCompleteMode branches. G[1] is Instant (1), G[2] Delay (3),
			// G[3] FinishedBusy (4).
			if (!MatchesCompleteModeBranch(g[1], OpCodes.Ldc_I4_1) ||
				!MatchesCompleteModeBranch(g[2], OpCodes.Ldc_I4_3) ||
				!MatchesCompleteModeBranch(g[3], OpCodes.Ldc_I4_4))
			{
				Fail("defaultCompleteMode branch anchors did not match");
				return list;
			}

			// G[4]: preTickActions null check, followed by brfalse to the tickAction section.
			if (!At(g[4] + 1) || !At(g[4] + 2) ||
				list[g[4] + 1].opcode != OpCodes.Ldfld ||
				!Equals(list[g[4] + 1].operand, PreTickActions) ||
				!IsBrfalse(list[g[4] + 2].opcode))
			{
				Fail("preTickActions null-check anchor did not match");
				return list;
			}

			// G[5]: the vanilla curToil local capture, stored into local slot 1.
			if (!At(g[5] + 1) || list[g[5] + 1].opcode != OpCodes.Stloc_1)
			{
				Fail("curToil local capture (stloc.1) anchor did not match");
				return list;
			}

			// G[6]: loop body callback access: CurToil.preTickActions[i]() on a parameterless Action.
			if (!At(g[6] + 1) || !At(g[6] + 2) || !At(g[6] + 3) || !At(g[6] + 4) ||
				list[g[6] + 1].opcode != OpCodes.Ldfld ||
				!Equals(list[g[6] + 1].operand, PreTickActions) ||
				list[g[6] + 2].opcode != OpCodes.Ldloc_2 ||
				!IsListActionGetItem(g[6] + 3) ||
				!IsActionInvoke(g[6] + 4))
			{
				Fail("preTickActions loop-body anchor did not match");
				return list;
			}

			// G[7]: the per-callback real comparison CurToil != curToil. This getter call stays real:
			// it must read the live toil after every callback, not the local against itself.
			if (!At(g[7] + 1) || !At(g[7] + 2) ||
				list[g[7] + 1].opcode != OpCodes.Ldloc_1 ||
				list[g[7] + 2].opcode != OpCodes.Bne_Un_S)
			{
				Fail("post-callback CurToil comparison anchor did not match");
				return list;
			}

			// G[8]: loop condition: i < CurToil.preTickActions.Count. The previous instruction loads
			// the loop index local.
			if (!At(g[8] - 2) || !At(g[8] - 1) || !At(g[8] + 1) || !At(g[8] + 2) || !At(g[8] + 3) ||
				list[g[8] - 2].opcode != OpCodes.Ldloc_2 ||
				list[g[8] + 1].opcode != OpCodes.Ldfld ||
				!Equals(list[g[8] + 1].operand, PreTickActions) ||
				!IsListActionGetCount(g[8] + 2) ||
				list[g[8] + 3].opcode != OpCodes.Blt_S)
			{
				Fail("preTickActions loop-condition anchor did not match");
				return list;
			}

			// G[9], G[10]: tickAction null check and invoke, both on the parameterless Action.
			if (!At(g[9] + 1) || !At(g[9] + 2) ||
				list[g[9] + 1].opcode != OpCodes.Ldfld ||
				!Equals(list[g[9] + 1].operand, TickAction) ||
				list[g[9] + 2].opcode != OpCodes.Brfalse_S)
			{
				Fail("tickAction null-check anchor did not match");
				return list;
			}
			if (!At(g[10] + 1) || !At(g[10] + 2) ||
				list[g[10] + 1].opcode != OpCodes.Ldfld ||
				!Equals(list[g[10] + 1].operand, TickAction) ||
				!IsActionInvoke(g[10] + 2))
			{
				Fail("tickAction invoke anchor did not match");
				return list;
			}

			// The two kept real getters insert stloc.1; ldloc.1 directly in front of their consumers.
			// A branch or exception handler targeting the consumer would otherwise jump over the
			// reload, so refuse when either consumer carries a label or block.
			if (list[g[0] + 1].labels.Count != 0 || list[g[0] + 1].blocks.Count != 0 ||
				list[g[1] + 1].labels.Count != 0 || list[g[1] + 1].blocks.Count != 0)
			{
				Fail("insertion-point consumers carry branch labels or exception blocks");
				return list;
			}

			// Shape validated. Apply the changes atomically.
			//
			// First the in-place pair replacements: G[2], G[3], G[4], G[5], G[6], G[8], G[9], G[10]
			// turn their (ldarg.0; call get_CurToil) pair into (ldloc.1; nop). These mutate existing
			// instruction objects, so no indices shift.
			ReplacePairWithLocal(g[2], list);
			ReplacePairWithLocal(g[3], list);
			ReplacePairWithLocal(g[4], list);
			ReplacePairWithLocal(g[5], list);
			ReplacePairWithLocal(g[6], list);
			ReplacePairWithLocal(g[8], list);
			ReplacePairWithLocal(g[9], list);
			ReplacePairWithLocal(g[10], list);

			// Then the two kept real getter calls. G[1] is inserted first (higher index), so the
			// G[0] insertion does not shift it. Each keeps its ldarg.0 and call; the result is stored
			// into local slot 1 and reloaded, so the consumer instruction sees the same value on the
			// evaluation stack as the original call left there.
			InsertLocalStoreReload(list, g[1]);
			InsertLocalStoreReload(list, g[0]);

			YaOptMod.Debug("Driver tick toil reuse: CurToil reads are reused through local slot 1 in " +
				__originalMethod.Name + ".");
			ReportSkip(string.Empty);
			return list;

			void Fail(string stage)
			{
				YaOptMod.Warning("Driver tick toil reuse: " + stage + " in " + __originalMethod +
					"; leaving the method unchanged.");
				ReportSkipped();
			}

			bool MatchesCompleteModeBranch(int getterIndex, OpCode modeConstant)
			{
				return At(getterIndex + 1) && At(getterIndex + 2) && At(getterIndex + 3) &&
					list[getterIndex + 1].opcode == OpCodes.Ldfld &&
					Equals(list[getterIndex + 1].operand, DefaultCompleteMode) &&
					list[getterIndex + 2].opcode == modeConstant &&
					list[getterIndex + 3].opcode == OpCodes.Bne_Un_S;
			}

			bool IsListActionGetItem(int index)
			{
				if (!At(index) || list[index].opcode != OpCodes.Callvirt ||
					!(list[index].operand is MethodInfo method))
					return false;
				return method.DeclaringType == typeof(List<Action>) && method.Name == "get_Item";
			}

			bool IsListActionGetCount(int index)
			{
				if (!At(index) || list[index].opcode != OpCodes.Callvirt ||
					!(list[index].operand is MethodInfo method))
					return false;
				return method.DeclaringType == typeof(List<Action>) && method.Name == "get_Count";
			}

			bool IsActionInvoke(int index)
			{
				if (!At(index) || list[index].opcode != OpCodes.Callvirt ||
					!(list[index].operand is MethodInfo method))
					return false;
				return method.DeclaringType == typeof(Action) && method.Name == "Invoke";
			}
		}

		private static bool IsBrtrue(OpCode opcode)
		{
			return opcode == OpCodes.Brtrue_S || opcode == OpCodes.Brtrue;
		}

		private static bool IsBrfalse(OpCode opcode)
		{
			return opcode == OpCodes.Brfalse_S || opcode == OpCodes.Brfalse;
		}

		/// <summary>
		/// Stores the getter result into local slot 1 and reloads it, so the following consumer sees
		/// the same value on the evaluation stack as the original call left there.
		/// </summary>
		private static void InsertLocalStoreReload(List<CodeInstruction> list, int getterIndex)
		{
			list.Insert(getterIndex + 1, new CodeInstruction(OpCodes.Stloc_1));
			list.Insert(getterIndex + 2, new CodeInstruction(OpCodes.Ldloc_1));
		}

		/// <summary>
		/// Replaces the <c>ldarg.0; call get_CurToil</c> pair with <c>ldloc.1; nop</c>. The call
		/// instruction keeps its own labels and blocks; the nop carries them, and the local load
		/// leaves one Toil on the stack exactly like the call did.
		/// </summary>
		private static void ReplacePairWithLocal(int getterIndex, List<CodeInstruction> list)
		{
			list[getterIndex - 1].opcode = OpCodes.Ldloc_1;
			list[getterIndex - 1].operand = null;
			list[getterIndex].opcode = OpCodes.Nop;
			list[getterIndex].operand = null;
		}
	}
}
