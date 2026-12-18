using HarmonyLib;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Replaces the normal ticker's interval condition with a countdown.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla runs <c>tickDelta &gt;= num || (TicksGame + offset) % num == 0</c> on every call. The right
	/// half is the expensive one: it recomputes the ID hash, reads <c>TicksGame</c> through two null checks
	/// and divides by a runtime divisor, and it does that on <c>num - 1</c> of every <c>num</c> calls because
	/// <c>tickDelta</c> only reaches <c>num</c> once a cycle. See
	/// <see cref="YaOpt.Helpers.ThingPhaseCache"/> for why a countdown is the same cadence.
	/// </para>
	/// <para>
	/// Only the eight instructions that form the condition are replaced. The <c>tickDelta++</c> before them,
	/// the <c>TickInterval(tickDelta)</c> block after them and the <c>tickDelta = 0</c> store stay byte for
	/// byte, so a foreign prefix, postfix or transpiler on <c>Thing.DoTick</c> keeps working as long as it
	/// does not consume the exact instructions this rewrite anchors on. The anchor is validated end to end -
	/// argument order, field and method operands, the shared <c>num</c> local, and the branch target that must
	/// be the instruction after the condition - and any mismatch returns the original list.
	/// </para>
	/// <para>
	/// When a foreign patch sits on one of the tick-rate getters (<c>Pawn.UpdateRateTicks</c>,
	/// <c>Thing.UpdateRateTicks</c>, <c>Thing.MaxTickIntervalRate</c>), that mod can change a thing's rate
	/// between two fires. The plain countdown finishes its old cycle and would arrive up to <c>num - 1</c>
	/// ticks later than vanilla, which switches immediately once <c>tickDelta</c> reaches the new period.
	/// The rewrite then points at <see cref="PrepatcherMethods.ThingTickDueSafe"/> instead, which keeps the
	/// vanilla <c>tickDelta &gt;= num</c> half in front of the countdown, and warns once naming the patch so
	/// the log shows which install is on the safe path.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptFastThingPhase"/>
	[HarmonyPatch(typeof(Thing), nameof(Thing.DoTick))]
	internal static class Verse_Thing_DoTick_TickDue
	{
		/// <summary>Instructions in the replaced span, from the <c>ldarg.0</c> to the <c>IsTickInterval</c> call.</summary>
		private const int SpanLength = 8;

		static bool Prepare()
		{
			// Cleared for every pass: the flag has to describe this pass's rewrite, not an earlier one.
			PrepatcherState.ThingTickDueApplied = false;
			return YaOptGlobal.Settings.OptFastThingPhase.Enabled;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
			MethodBase method)
		{
			var list = instructions.ToList();
			var isTickInterval = AccessTools.Method(typeof(GenTicks), nameof(GenTicks.IsTickInterval),
				new[] { typeof(int), typeof(int) });
			var offsetGetter = AccessTools.PropertyGetter(typeof(Thing), "UpdateRateTickOffset");
			var tickDelta = AccessTools.Field(typeof(Thing), "tickDelta");
			var replacement = AccessTools.Method(typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.ThingTickDue));
			var safeReplacement = AccessTools.Method(typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.ThingTickDueSafe));

			if (isTickInterval == null || offsetGetter == null || tickDelta == null || replacement == null ||
				safeReplacement == null)
			{
				YaOptMod.Warning($"Could not resolve a member needed by the tick-due rewrite in {method}; " +
					"leaving it unchanged.");
				return list;
			}

			var call = -1;
			for (var i = 0; i < list.Count; i++)
			{
				if (!IsCall(list[i], isTickInterval))
					continue;
				if (call >= 0)
				{
					YaOptMod.Warning($"Found more than one IsTickInterval call in {method}; leaving it unchanged.");
					return list;
				}
				call = i;
			}
			if (call < 0)
			{
				YaOptMod.Warning($"Could not find the IsTickInterval call in {method}; leaving it unchanged.");
				return list;
			}

			var start = call - SpanLength + 1;
			if (start < 0 || call + 2 >= list.Count)
			{
				YaOptMod.Warning($"The interval condition in {method} is not where it was expected; " +
					"leaving it unchanged.");
				return list;
			}

			var arg = list[start];
			var field = list[start + 1];
			var numLoad = list[start + 2];
			var compare = list[start + 3];
			var secondArg = list[start + 4];
			var getter = list[start + 5];
			var numReload = list[start + 6];
			var body = call + 2;

			if (!IsThisLoad(arg) ||
				field.opcode != OpCodes.Ldfld || !Equals(field.operand, tickDelta) ||
				!IsLocalLoad(numLoad) ||
				!IsUnsignedOrSignedBranchGreaterOrEqual(compare.opcode) ||
				!IsThisLoad(secondArg) ||
				getter.opcode != OpCodes.Callvirt || !Equals(getter.operand, offsetGetter) ||
				numReload.opcode != numLoad.opcode || !Equals(numReload.operand, numLoad.operand) ||
				list[call + 1].opcode != OpCodes.Brfalse &&
				list[call + 1].opcode != OpCodes.Brfalse_S)
			{
				YaOptMod.Warning($"The interval condition in {method} did not match the expected shape; " +
					"leaving it unchanged.");
				return list;
			}

			// The short-circuit must jump to the interval block, which has to be the instruction right after
			// the condition. Anything else means the method was rewritten around this region.
			if (!(compare.operand is Label target) || !list[body].labels.Contains(target))
			{
				YaOptMod.Warning($"The interval condition in {method} branches somewhere unexpected; " +
					"leaving it unchanged.");
				return list;
			}

			// Only the first instruction may carry labels or handler boundaries; moving those anywhere else
			// would change what a jump into the middle of the span expects on the stack.
			for (var i = start + 1; i <= call; i++)
			{
				if (list[i].labels.Count > 0 || list[i].blocks.Count > 0)
				{
					YaOptMod.Warning($"The interval condition in {method} is a branch or handler target; " +
						"leaving it unchanged.");
					return list;
				}
			}

			// A foreign patch on a tick-rate getter means the rate can change between two fires; use the
			// variant that keeps vanilla's immediate switch for a shrinking rate and say so in the log.
			var conflict = ForeignRateConflict();
			if (conflict != null)
			{
				replacement = safeReplacement;
				YaOptMod.Warning("Fast thing phase: a foreign patch modifies a tick-rate getter (" + conflict +
					"), so the Thing.DoTick countdown runs in safe mode and keeps vanilla's tickDelta >= num " +
					"switch; a rate that shrinks still fires on the next call instead of finishing the old countdown.");
			}

			var head = new CodeInstruction(OpCodes.Ldarg_0);
			head.labels.AddRange(arg.labels);
			head.blocks.AddRange(arg.blocks);
			var due = new CodeInstruction(OpCodes.Call, replacement);

			list.RemoveRange(start, SpanLength);
			list.InsertRange(start, new[]
			{
				head,
				new CodeInstruction(numLoad.opcode, numLoad.operand),
				due
			});

			// The audit in PrepatcherState.Refresh warns when this is still false after a pass: the two Gen
			// bodies are installed at load time independently, so their success says nothing about this half.
			PrepatcherState.ThingTickDueApplied = true;
			return list;
		}

		/// <summary>
		/// Describes the first foreign patch found on a tick-rate getter, or null when all three are ours
		/// or untouched.
		/// </summary>
		/// <remarks>
		/// These are the getters whose answer becomes <c>num</c> in <c>Thing.DoTick</c>. A foreign patch on
		/// any of them can change a thing's period between two fires; including postfixes because the two
		/// GPP hooks are postfixes.
		/// </remarks>
		private static string ForeignRateConflict()
		{
			var conflict = PatchConflictGuard.FindForeignConflict(
				AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.UpdateRateTicks)), includeAll: true);
			if (conflict == null)
				conflict = PatchConflictGuard.FindForeignConflict(
					AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.UpdateRateTicks)), includeAll: true);
			if (conflict == null)
				conflict = PatchConflictGuard.FindForeignConflict(
					AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.MaxTickIntervalRate)), includeAll: true);
			return conflict;
		}

		private static bool IsCall(CodeInstruction instruction, MethodBase target)
		{
			return instruction.opcode == OpCodes.Call && Equals(instruction.operand, target);
		}

		/// <summary>
		/// Accepts both encodings of <c>this</c>: the short form the compiler emits and the general form with
		/// the argument index, in case a foreign transpiler re-emitted it.
		/// </summary>
		private static bool IsThisLoad(CodeInstruction instruction)
		{
			if (instruction.opcode == OpCodes.Ldarg_0)
				return true;
			if (instruction.opcode != OpCodes.Ldarg && instruction.opcode != OpCodes.Ldarg_S)
				return false;
			if (instruction.operand is int index)
				return index == 0;
			return instruction.operand is ParameterInfo parameter && parameter.Position == 0;
		}

		private static bool IsLocalLoad(CodeInstruction instruction)
		{
			var code = instruction.opcode.Value;
			return code == OpCodes.Ldloc.Value || code == OpCodes.Ldloc_S.Value ||
				   (code >= OpCodes.Ldloc_0.Value && code <= OpCodes.Ldloc_3.Value);
		}

		private static bool IsUnsignedOrSignedBranchGreaterOrEqual(OpCode opcode)
		{
			var code = opcode.Value;
			return code == OpCodes.Bge.Value || code == OpCodes.Bge_S.Value ||
				   code == OpCodes.Bge_Un.Value || code == OpCodes.Bge_Un_S.Value;
		}
	}
}
