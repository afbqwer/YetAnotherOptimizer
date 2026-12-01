using HarmonyLib;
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
	/// Replaces the fixed rebuild interval of <see cref="FloatMenuMap.DoWindowContents"/> with
	/// <see cref="FloatMenuThrottle.SkipRefreshThisFrame"/>, which stretches the interval as the menu
	/// grows.
	/// </summary>
	/// <remarks>
	/// Vanilla compiles the interval into <c>frameCount % 4 == 0</c>. This patch consumes the whole
	/// three-instruction shape - getter call, integer constant, remainder - and leaves a boolean on the
	/// stack for the following, untouched <c>brfalse</c>. That branch jumps to the rebuild when its
	/// operand is zero, which is why the helper returns "skip this frame?" rather than "rebuild now?".
	/// The <c>|| lastOptionsForRevalidation == null</c> half of the condition is left alone, so the first
	/// draw after the menu opens always rebuilds.
	///
	/// The constant is not compared against a specific value, since a foreign mod may already have
	/// replaced it with its own. Only the shape is required. If the shape is missing the menu keeps
	/// vanilla's every-four-frames behavior and a warning names the method.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptFloatMenuThrottle"/>
	/// <seealso cref="FloatMenuThrottle"/>
	[HarmonyPatch]
	internal static class Verse_FloatMenuMap_DoWindowContents
	{
		private static MethodBase TargetMethod()
		{
			return AccessTools.Method(typeof(FloatMenuMap), nameof(FloatMenuMap.DoWindowContents));
		}

		private static bool Prepare()
		{
			return YaOptGlobal.Settings.OptFloatMenuThrottle.Enabled;
		}

		private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase method)
		{
			var list = instructions.ToList();
			var frameCount = AccessTools.PropertyGetter(typeof(Time), nameof(Time.frameCount));
			var skipRefresh = AccessTools.Method(typeof(FloatMenuThrottle),
				nameof(FloatMenuThrottle.SkipRefreshThisFrame));
			if (frameCount == null || skipRefresh == null)
			{
				YaOptMod.Warning($"Could not resolve the interval helpers for {method.FullName()}; adaptive float menu refresh skipped.");
				return list;
			}

			var anchor = -1;
			for (var i = 0; i + 2 < list.Count; i++)
			{
				if (list[i].opcode != OpCodes.Call || !Equals(list[i].operand, frameCount))
					continue;
				if (!LoadsIntegerConstant(list[i + 1]) || list[i + 2].opcode != OpCodes.Rem)
					continue;
				if (anchor >= 0)
				{
					YaOptMod.Warning($"Found more than one frame interval anchor in {method.FullName()}; adaptive float menu refresh skipped.");
					return list;
				}

				anchor = i;
			}

			if (anchor < 0)
			{
				YaOptMod.Warning($"Could not find the frame interval anchor in {method.FullName()}; adaptive float menu refresh skipped.");
				return list;
			}

			// `this` replaces the frame count, the helper call replaces the remainder, and the result is
			// still a boolean for the untouched brfalse that follows - the helper answers "skip?" so that
			// a false result still means "rebuild", exactly as a zero remainder did. Labels and exception
			// blocks of all three replaced instructions are carried over to the two that remain.
			var loadThis = new CodeInstruction(OpCodes.Ldarg_0);
			loadThis.labels.AddRange(list[anchor].labels);
			loadThis.blocks.AddRange(list[anchor].blocks);

			var call = new CodeInstruction(OpCodes.Call, skipRefresh);
			call.labels.AddRange(list[anchor + 1].labels);
			call.blocks.AddRange(list[anchor + 1].blocks);
			call.labels.AddRange(list[anchor + 2].labels);
			call.blocks.AddRange(list[anchor + 2].blocks);

			list[anchor] = loadThis;
			list[anchor + 1] = call;
			list.RemoveAt(anchor + 2);
			return list;
		}

		/// <summary>
		/// True for any integer constant load. <c>Ldc_I4_M1</c> through <c>Ldc_I4_8</c> are one
		/// contiguous opcode range and carry no operand.
		/// </summary>
		private static bool LoadsIntegerConstant(CodeInstruction instruction)
		{
			if (instruction.opcode == OpCodes.Ldc_I4 || instruction.opcode == OpCodes.Ldc_I4_S)
				return true;
			var value = instruction.opcode.Value;
			return value >= OpCodes.Ldc_I4_M1.Value && value <= OpCodes.Ldc_I4_8.Value;
		}
	}
}
