using HarmonyLib;
using RimWorld;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Throttles dirty-driven portrait rebuilds on the read side, keeping the cached entry dirty when a
	/// rebuild is suppressed so the pending update is not lost.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla's hit path rebuilds the cached portrait whenever its dirty flag is set, then re-adds the
	/// entry with <c>dirty: false</c>. Skipping only the render would let that reinsert clear the bit and
	/// drop the suppressed update permanently. The rewrite therefore records the throttle decision in a
	/// fresh local, and hands that local to the first (hit-path) <c>CachedPortrait</c> constructor in
	/// place of its hard-coded <c>dirty: false</c>: a suppressed read re-adds the entry dirty, so the
	/// next read after the window renders the current appearance.
	/// </para>
	/// <para>
	/// Only the dirty-and-renderable rebuild is gated. The forced render when the render texture was
	/// never created still runs, and the miss path is untouched. Vanilla 1.7 has three <c>RenderPortrait</c>
	/// calls - the never-created branch, this one and the miss path - so the anchor is the first call after
	/// the <c>Dirty</c> test, not a fixed ordinal; the two that share its shape are ordered around it.
	/// </para>
	/// <para>
	/// Side effect to expect in play: <c>PortraitsCache.PortraitsCacheUpdate</c> calls
	/// <c>SetAnimatedPortraitsDirty</c> every frame, and that marks every portrait whose pawn has
	/// <c>Flasher.FlashingNowOrRecently</c> set. A pawn under fire is therefore dirtied every frame on
	/// purpose, so its hit flash in the colonist bar rebuilds at the window rate instead of every frame -
	/// slower the wider the window is. The flash still plays, at that rate. The shipped default is a zero
	/// window, which is no throttle, so this side effect only applies once a player sets a window.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptPortraitRebuildThrottle"/>
	/// <seealso cref="Helpers.PortraitRebuildThrottle"/>
	[HarmonyPatch(typeof(PortraitsCache), nameof(PortraitsCache.Get))]
	internal static class RimWorld_PortraitsCache_Get_RebuildThrottle
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptPortraitRebuildThrottle.Enabled;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
			ILGenerator generator, MethodBase method)
		{
			var list = instructions.ToList();

			var cachedPortrait = AccessTools.Inner(typeof(PortraitsCache), "CachedPortrait");
			var portraitParams = AccessTools.Inner(typeof(PortraitsCache), "PortraitParams");
			var getDirty = AccessTools.PropertyGetter(cachedPortrait, "Dirty");
			var getRenderTexture = AccessTools.PropertyGetter(cachedPortrait, "RenderTexture");
			var renderPortrait = AccessTools.Method(portraitParams, "RenderPortrait",
				new[] { typeof(Pawn), typeof(RenderTexture) });
			var getTime = AccessTools.PropertyGetter(typeof(Time), "time");
			var shouldRebuild = AccessTools.Method(typeof(PortraitRebuildThrottle),
				nameof(PortraitRebuildThrottle.ShouldRebuild));

			if (cachedPortrait == null || portraitParams == null || getDirty == null ||
				getRenderTexture == null || renderPortrait == null || getTime == null ||
				shouldRebuild == null)
			{
				YaOptMod.Warning($"Could not resolve a member needed by the portrait rebuild throttle " +
					$"in {method}; leaving it unchanged.");
				return list;
			}

			var renderCalls = new List<int>(3);
			var ctors = new List<int>(2);
			var dirtyGetter = -1;

			for (var i = 0; i < list.Count; i++)
			{
				if (IsCall(list[i], renderPortrait))
				{
					renderCalls.Add(i);
				}
				else if (list[i].opcode == OpCodes.Call && Equals(list[i].operand, getDirty))
				{
					dirtyGetter = i;
				}
				else if (list[i].opcode == OpCodes.Newobj &&
					list[i].operand is ConstructorInfo ctor &&
					Equals(ctor.DeclaringType, cachedPortrait) &&
					ctor.GetParameters().Length == 3)
				{
					ctors.Add(i);
				}
			}

			if (dirtyGetter < 0)
			{
				YaOptMod.Warning($"Could not find the CachedPortrait dirty getter in {method}; leaving " +
					"it unchanged.");
				return list;
			}
			if (ctors.Count != 2)
			{
				YaOptMod.Warning($"Expected two CachedPortrait constructors in {method}, found " +
					ctors.Count + "; leaving it unchanged.");
				return list;
			}

			if (dirtyGetter < 1 || dirtyGetter + 1 >= list.Count)
			{
				YaOptMod.Warning($"The dirty check in {method} is not where it was expected; leaving " +
					"it unchanged.");
				return list;
			}

			// Dirty check: ldloca.s 2; call get_Dirty; brfalse -> shared reinsert sequence.
			if (!IsLdloca(list[dirtyGetter - 1], 2) ||
				!IsBranch(list[dirtyGetter + 1].opcode, OpCodes.Brfalse, OpCodes.Brfalse_S) ||
				!(list[dirtyGetter + 1].operand is Label))
			{
				YaOptMod.Warning($"The dirty check in {method} did not match the expected shape; " +
					"leaving it unchanged.");
				return list;
			}

			// The dirty rebuild is the first RenderPortrait call after the Dirty test. Location by feature
			// rather than by ordinal keeps this correct when a version adds or reorders the other calls.
			var dirtyRender = -1;
			for (var i = 0; i < renderCalls.Count; i++)
			{
				if (renderCalls[i] > dirtyGetter)
				{
					dirtyRender = renderCalls[i];
					break;
				}
			}
			if (dirtyRender < 0)
			{
				YaOptMod.Warning($"No RenderPortrait call follows the dirty check in {method}; leaving it " +
					"unchanged.");
				return list;
			}
			if (dirtyRender - 4 < 0 || dirtyRender + 1 >= list.Count)
			{
				YaOptMod.Warning($"The dirty rebuild call in {method} is not where it was expected; " +
					"leaving it unchanged.");
				return list;
			}

			// Dirty rebuild: ldloca.s 0; ldarg.0; ldloca.s 2; call get_RenderTexture; call
			// RenderPortrait(Pawn, RenderTexture).
			if (!IsLdloca(list[dirtyRender - 4], 0) ||
				!IsLdarg0(list[dirtyRender - 3]) ||
				!IsLdloca(list[dirtyRender - 2], 2) ||
				list[dirtyRender - 1].opcode != OpCodes.Call ||
				!Equals(list[dirtyRender - 1].operand, getRenderTexture))
			{
				YaOptMod.Warning($"The dirty rebuild call in {method} did not match the expected shape; " +
					"leaving it unchanged.");
				return list;
			}

			var hitCtor = ctors[0];
			if (hitCtor - 6 < 0 || hitCtor + 1 >= list.Count)
			{
				YaOptMod.Warning($"The hit-path CachedPortrait constructor in {method} is not where it " +
					"was expected; leaving it unchanged.");
				return list;
			}

			// Hit-path constructor: ldloc.1; ldarg.0; ldloca.s 2; call get_RenderTexture; ldc.i4.0;
			// call Time.time; newobj .ctor(RenderTexture, bool, float).
			if (list[hitCtor - 6].opcode != OpCodes.Ldloc_1 ||
				!IsLdarg0(list[hitCtor - 5]) ||
				!IsLdloca(list[hitCtor - 4], 2) ||
				list[hitCtor - 3].opcode != OpCodes.Call ||
				!Equals(list[hitCtor - 3].operand, getRenderTexture) ||
				list[hitCtor - 2].opcode != OpCodes.Ldc_I4_0 ||
				list[hitCtor - 1].opcode != OpCodes.Call ||
				!Equals(list[hitCtor - 1].operand, getTime))
			{
				YaOptMod.Warning($"The hit-path CachedPortrait constructor in {method} did not match " +
					"the expected shape; leaving it unchanged.");
				return list;
			}

			// Ordering: dirty check, dirty rebuild, hit constructor, miss constructor.
			if (dirtyGetter > dirtyRender - 4 || dirtyRender > hitCtor - 6 || hitCtor > ctors[1])
			{
				YaOptMod.Warning($"The portrait rebuild anchors in {method} are in an unexpected order; " +
					"leaving it unchanged.");
				return list;
			}

			// The dirty branch must land at the start of the shared reinsert sequence, which begins with the
			// two operands of Dictionary.Remove - the dictionary and the pawn - and not necessarily with the
			// Remove call itself. Accept a landing on Remove or up to two instructions before it as long as
			// everything it skips is that operand loading.
			var removeIdx = -1;
			for (var i = dirtyGetter + 2; i < hitCtor; i++)
			{
				if (list[i].opcode == OpCodes.Callvirt &&
					list[i].operand is MethodInfo remove &&
					remove.Name == "Remove")
				{
					removeIdx = i;
					break;
				}
			}
			var dirtyTarget = (Label)list[dirtyGetter + 1].operand;
			var landing = -1;
			for (var i = dirtyGetter + 2; i < hitCtor; i++)
			{
				if (list[i].labels.Contains(dirtyTarget))
				{
					landing = i;
					break;
				}
			}
			if (removeIdx < 0 || landing < 0 || landing > removeIdx || removeIdx - landing > 2)
			{
				YaOptMod.Warning($"The dirty branch in {method} does not land on the reinsert sequence; " +
					"leaving it unchanged.");
				return list;
			}
			for (var i = landing; i < removeIdx; i++)
			{
				if (list[i].opcode != OpCodes.Ldloc_1 && !IsLdarg0(list[i]))
				{
					YaOptMod.Warning($"The dirty branch in {method} skips a {list[i].opcode} before the " +
						"reinsert sequence; leaving it unchanged.");
					return list;
				}
			}

			// The rewritten span and the replaced literal must not be branch or handler targets
			// themselves; only the first instruction of the inserted head may carry their labels.
			for (var i = dirtyRender - 4; i <= dirtyRender; i++)
			{
				if (i > dirtyRender - 4 && list[i].labels.Count > 0)
				{
					YaOptMod.Warning($"The dirty rebuild span in {method} is a branch target; leaving " +
						"it unchanged.");
					return list;
				}
				if (list[i].blocks.Count > 0)
				{
					YaOptMod.Warning($"The dirty rebuild span in {method} carries an exception block; " +
						"leaving it unchanged.");
					return list;
				}
			}
			if (list[hitCtor - 2].blocks.Count > 0)
			{
				YaOptMod.Warning($"The dirty literal in {method} carries an exception block; leaving " +
					"it unchanged.");
				return list;
			}

			if (generator == null)
			{
				YaOptMod.Warning($"No ILGenerator was supplied for the portrait rebuild throttle in " +
					$"{method}; leaving it unchanged.");
				return list;
			}

			var suppressed = generator.DeclareLocal(typeof(bool));
			var skipLabel = generator.DefineLabel();
			var pastLabel = generator.DefineLabel();
			var dirtyLiteral = hitCtor - 2;

			var result = new List<CodeInstruction>(list.Count + 8);
			for (var i = 0; i < list.Count; i++)
			{
				if (i == dirtyRender - 4)
				{
					// Move the head's incoming labels and blocks onto the first inserted instruction.
					var head = new CodeInstruction(OpCodes.Ldarg_0);
					head.labels.AddRange(list[i].labels);
					head.blocks.AddRange(list[i].blocks);
					list[i].labels.Clear();
					list[i].blocks.Clear();

					result.Add(head);
					result.Add(new CodeInstruction(OpCodes.Call, shouldRebuild));
					result.Add(new CodeInstruction(OpCodes.Brfalse, skipLabel));
					result.Add(new CodeInstruction(OpCodes.Ldc_I4_0));
					result.Add(CodeInstruction.StoreLocal(suppressed.LocalIndex));
				}

				if (i == dirtyRender)
				{
					result.Add(list[i]);
					result.Add(new CodeInstruction(OpCodes.Br, pastLabel));

					var skip = new CodeInstruction(OpCodes.Nop);
					skip.labels.Add(skipLabel);
					result.Add(skip);
					result.Add(new CodeInstruction(OpCodes.Ldc_I4_1));
					result.Add(CodeInstruction.StoreLocal(suppressed.LocalIndex));

					var past = new CodeInstruction(OpCodes.Nop);
					past.labels.Add(pastLabel);
					result.Add(past);
					continue;
				}

				if (i >= dirtyRender - 4 && i <= dirtyRender)
				{
					result.Add(list[i]);
					continue;
				}

				if (i == dirtyLiteral)
				{
					result.Add(CodeInstruction.LoadLocal(suppressed.LocalIndex));
					continue;
				}

				result.Add(list[i]);
			}

			return result;
		}

		private static bool IsCall(CodeInstruction instruction, MethodBase target)
		{
			return (instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt) &&
				Equals(instruction.operand, target);
		}

		private static bool IsLdloca(CodeInstruction instruction, int index)
		{
			if (instruction.opcode != OpCodes.Ldloca_S && instruction.opcode != OpCodes.Ldloca)
				return false;

			// Harmony's MethodBodyReader declares the body's locals on the patch generator and carries the
			// resulting LocalBuilder in the instruction operand, which is the representation a transpiler
			// sees at runtime. A replayed or hand-built list may instead carry the raw index or the
			// LocalVariableInfo; all three answer the same question.
			if (instruction.operand is LocalBuilder localBuilder)
				return localBuilder.LocalIndex == index;
			if (instruction.operand is LocalVariableInfo local)
				return local.LocalIndex == index;
			if (instruction.operand is byte shortIndex)
				return shortIndex == index;
			return instruction.operand is int longIndex && longIndex == index;
		}

		private static bool IsLdarg0(CodeInstruction instruction)
		{
			if (instruction.opcode == OpCodes.Ldarg_0)
				return true;
			if (instruction.opcode == OpCodes.Ldarg_S && instruction.operand is byte index)
				return index == 0;
			if (instruction.opcode == OpCodes.Ldarg && instruction.operand is int longIndex)
				return longIndex == 0;
			return false;
		}

		private static bool IsBranch(OpCode opcode, OpCode longForm, OpCode shortForm)
		{
			return opcode == longForm || opcode == shortForm;
		}
	}
}
