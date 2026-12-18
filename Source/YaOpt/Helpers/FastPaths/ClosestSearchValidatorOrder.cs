using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;
using Verse.AI;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Moves the search validator ahead of the reachability check in the two global closest-thing
	/// searches.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>ClosestThing_Global_Reachable</c> and the global fallback of <c>ClosestThingReachable</c>
	/// both call <c>Reachability.CanReach</c> first and the caller's validator second: a candidate
	/// that the validator rejects still pays a region traversal. Work scans accept well under one
	/// candidate per thousand, so almost every traversal is wasted. Vanilla already orders the
	/// unreachable variant this way - <c>ClosestThing_Global</c>'s validator runs before the priority
	/// getter - which is why only the reachable pair needs the swap.
	/// </para>
	/// <para>
	/// Both bodies are compiler-generated local functions and both were checked against the 1.7
	/// assembly. The guard is recognised by its exact instruction shape rather than by name offsets:
	/// <c>ldarg display; ldfld validator; brfalse; ldarg display; ldfld validator; ldarg thing;
	/// callvirt Predicate&lt;Thing&gt;.Invoke; brtrue; ret</c>. The rewritten body runs that same
	/// guard once at the head and then falls through to the untouched reachability call, priority
	/// computation and result assignment. The tail guard is removed, so an accepting validator is
	/// still invoked exactly once.
	/// </para>
	/// <para>
	/// The reorder is only equivalent when the validator has no side effects and its result does not
	/// depend on the reachability answer. Every vanilla validator satisfies that; the option is
	/// therefore enableable and documented as assuming it. A foreign transpiler on one of the two
	/// methods is reported by <see cref="PatchConflictDetector"/>, because it anchors instructions
	/// that this rewrite relocates.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptClosestValidatorFirst"/>
	/// <seealso cref="Patches.Verse_GenClosest_ClosestThing_Global_Reachable_ValidateThing"/>
	/// <seealso cref="Patches.Verse_GenClosest_ClosestThingReachable_GlobalValidator"/>
	internal static class ClosestSearchValidatorOrder
	{
		/// <summary>
		/// Name prefix of the local function that validates a candidate in
		/// <c>ClosestThing_Global_Reachable</c>. The suffix after the pipe is a compiler-assigned
		/// ordinal, so only the prefix is stable.
		/// </summary>
		internal const string GlobalReachableValidateThingPrefix =
			"<ClosestThing_Global_Reachable>g__ValidateThing|";

		/// <summary>
		/// Name prefix of the local function that validates a candidate in the global fallback of
		/// <c>ClosestThingReachable</c>.
		/// </summary>
		internal const string ReachableGlobalValidatorPrefix =
			"<ClosestThingReachable>g__GlobalValidator|";

		private const string ValidatorFieldName = "validator";

		private const string DisplayClassPrefix = "<>c__DisplayClass";

		private static readonly MethodInfo ValidatorInvoke =
			AccessTools.Method(typeof(Predicate<Thing>), "Invoke");

		private static readonly MethodInfo CanReach = AccessTools.Method(typeof(Reachability),
			nameof(Reachability.CanReach),
			new[]
			{
				typeof(IntVec3), typeof(LocalTargetInfo), typeof(PathEndMode), typeof(TraverseParms)
			});

		/// <summary>
		/// Resolves a compiler-generated local function of <see cref="GenClosest"/> by name prefix,
		/// searching the type itself for the static forms and its display classes for the instance
		/// forms.
		/// </summary>
		/// <returns>The method, or null when the current game assembly no longer has that shape.</returns>
		internal static MethodBase FindLocalFunction(string namePrefix)
		{
			const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
				BindingFlags.Static | BindingFlags.Instance;

			foreach (var method in typeof(GenClosest).GetMethods(flags))
			{
				if (method.Name.StartsWith(namePrefix, StringComparison.Ordinal))
					return method;
			}

			foreach (var nested in typeof(GenClosest).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
			{
				foreach (var method in nested.GetMethods(flags))
				{
					if (method.Name.StartsWith(namePrefix, StringComparison.Ordinal))
						return method;
				}
			}

			return null;
		}

		/// <summary>
		/// Rewrites <paramref name="list"/> so the validator guard runs before everything else.
		/// </summary>
		/// <param name="list">The body produced by the vanilla compiler, rewritten in place.</param>
		/// <param name="generator">Used to define the label of the continuation instruction.</param>
		/// <param name="displayArg">Argument index that holds the compiler-generated display class.</param>
		/// <param name="thingArg">Argument index that holds the candidate <see cref="Thing"/>.</param>
		/// <param name="reason">Why the rewrite was refused; null on success.</param>
		/// <returns>
		/// True when <paramref name="list"/> was rewritten in place. False leaves it byte-for-byte
		/// unchanged, so the caller can return it as the vanilla body.
		/// </returns>
		internal static bool TryMoveValidatorFirst(List<CodeInstruction> list, ILGenerator generator,
			int displayArg, int thingArg, out string reason)
		{
			reason = null;
			if (ValidatorInvoke == null || CanReach == null)
			{
				reason = "Harmony could not resolve Predicate<Thing>.Invoke or Reachability.CanReach";
				return false;
			}

			if (list == null || list.Count < 10)
			{
				reason = "method body is too short";
				return false;
			}

			// The reorder assumes the only reachability call is the one the guard moves past. A second
			// call would mean the body no longer matches the shape this rewrite was validated against.
			var reachabilityCalls = 0;
			for (var i = 0; i < list.Count; i++)
			{
				if (list[i].Calls(CanReach))
					reachabilityCalls++;
			}
			if (reachabilityCalls != 1)
			{
				reason = "expected exactly one Reachability.CanReach call, found " + reachabilityCalls;
				return false;
			}

			var blockStart = -1;
			var blockLength = 0;
			FieldInfo validatorField = null;
			for (var i = 1; i + 8 < list.Count; i++)
			{
				if (!IsLdarg(list[i], displayArg))
					continue;
				if (!IsValidatorFieldLoad(list[i + 1], out var field))
					continue;
				if (!IsBranch(list[i + 2].opcode, OpCodes.Brfalse, OpCodes.Brfalse_S) ||
					!(list[i + 2].operand is Label))
					continue;
				if (!IsLdarg(list[i + 3], displayArg))
					continue;
				if (list[i + 4].opcode != OpCodes.Ldfld || !Equals(list[i + 4].operand, field))
					continue;
				if (!IsLdarg(list[i + 5], thingArg))
					continue;
				if (!IsInvoke(list[i + 6]))
					continue;
				if (!IsBranch(list[i + 7].opcode, OpCodes.Brtrue, OpCodes.Brtrue_S) ||
					!(list[i + 7].operand is Label))
					continue;

				int length;
				if (list[i + 8].opcode == OpCodes.Ret)
				{
					length = 9;
				}
				else if (list[i + 8].opcode == OpCodes.Ldc_I4_0 &&
					i + 9 < list.Count && list[i + 9].opcode == OpCodes.Ret)
				{
					length = 10;
				}
				else
				{
					continue;
				}

				if (blockStart >= 0)
				{
					reason = "found more than one validator guard";
					return false;
				}

				blockStart = i;
				blockLength = length;
				validatorField = field;
			}

			if (blockStart < 0 || validatorField == null)
			{
				reason = "could not find the validator guard";
				return false;
			}

			var end = blockStart + blockLength;
			if (end >= list.Count)
			{
				reason = "the validator guard has no continuation";
				return false;
			}

			// Both guard branches must land on the same instruction; otherwise the removed guard would
			// drop a branch target.
			var rejectTarget = (Label)list[blockStart + 2].operand;
			var acceptTarget = (Label)list[blockStart + 7].operand;
			var continuation = list[end];
			if (!continuation.labels.Contains(rejectTarget) || !continuation.labels.Contains(acceptTarget))
			{
				reason = "the validator guard does not fall through to the next instruction";
				return false;
			}

			// Only the guard's first instruction may be a branch target. Exception blocks anywhere in
			// the guard would be discarded with it.
			for (var i = blockStart; i < end; i++)
			{
				if (i > blockStart && list[i].labels.Count > 0)
				{
					reason = "the validator guard contains a second branch target";
					return false;
				}
				if (list[i].blocks.Count > 0)
				{
					reason = "the validator guard contains an exception block";
					return false;
				}
			}

			if (generator == null)
			{
				reason = "no ILGenerator was supplied";
				return false;
			}

			var continueLabel = generator.DefineLabel();

			var prologue = new List<CodeInstruction>(blockLength)
			{
				CodeInstruction.LoadArgument(displayArg),
				new CodeInstruction(OpCodes.Ldfld, validatorField),
				new CodeInstruction(OpCodes.Brfalse, continueLabel),
				CodeInstruction.LoadArgument(displayArg),
				new CodeInstruction(OpCodes.Ldfld, validatorField),
				CodeInstruction.LoadArgument(thingArg),
				new CodeInstruction(OpCodes.Callvirt, ValidatorInvoke),
				new CodeInstruction(OpCodes.Brtrue, continueLabel)
			};
			if (blockLength == 10)
				prologue.Add(new CodeInstruction(OpCodes.Ldc_I4_0));
			prologue.Add(new CodeInstruction(OpCodes.Ret));

			// Move the removed guard's incoming labels to the continuation, then delete the guard.
			continuation.labels.AddRange(list[blockStart].labels);
			list[blockStart].labels.Clear();
			list.RemoveRange(blockStart, blockLength);

			// Keep the entry labels and exception blocks on the first emitted instruction.
			var entry = list[0];
			prologue[0].labels.AddRange(entry.labels);
			prologue[0].blocks.AddRange(entry.blocks);
			entry.labels.Clear();
			entry.blocks.Clear();
			entry.labels.Add(continueLabel);

			list.InsertRange(0, prologue);
			return true;
		}

		private static bool IsValidatorFieldLoad(CodeInstruction instruction, out FieldInfo field)
		{
			field = instruction.opcode == OpCodes.Ldfld ? instruction.operand as FieldInfo : null;
			return field != null &&
				field.Name == ValidatorFieldName &&
				field.FieldType == typeof(Predicate<Thing>) &&
				field.DeclaringType != null &&
				field.DeclaringType.Name.StartsWith(DisplayClassPrefix, StringComparison.Ordinal);
		}

		private static bool IsInvoke(CodeInstruction instruction)
		{
			return (instruction.opcode == OpCodes.Callvirt || instruction.opcode == OpCodes.Call) &&
				Equals(instruction.operand, ValidatorInvoke);
		}

		private static bool IsLdarg(CodeInstruction instruction, int index)
		{
			switch (index)
			{
				case 0:
					return instruction.opcode == OpCodes.Ldarg_0;
				case 1:
					return instruction.opcode == OpCodes.Ldarg_1;
				case 2:
					return instruction.opcode == OpCodes.Ldarg_2;
				case 3:
					return instruction.opcode == OpCodes.Ldarg_3;
			}

			if (instruction.opcode == OpCodes.Ldarg_S)
				return instruction.operand is byte shortIndex && shortIndex == index;
			if (instruction.opcode == OpCodes.Ldarg)
				return instruction.operand is int longIndex && longIndex == index;
			return false;
		}

		private static bool IsBranch(OpCode opcode, OpCode longForm, OpCode shortForm)
		{
			return opcode == longForm || opcode == shortForm;
		}
	}
}
