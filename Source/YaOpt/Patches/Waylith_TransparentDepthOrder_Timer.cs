using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Brackets the sort call in <c>TransparentDepthOrder.Compute</c> with two timestamps so the
	/// stage's time can be split into "sort" and "everything else".
	/// </summary>
	/// <remarks>
	/// Diagnostic only, and only installed while the render profiling option is on. The inserted
	/// calls are void and take no arguments, which leaves the sort's arguments already on the
	/// evaluation stack untouched.
	///
	/// The radix sort patch may be attached to the same method. Harmony chains transpilers in patch
	/// order, so the sort call is matched by signature rather than by declaring type.
	/// </remarks>
	[ManualPatch]
	internal static class Waylith_TransparentDepthOrder_Timer
	{
		private static bool _matched;

		static void Patch(Harmony harmony)
		{
			if (!YaOptGlobal.Settings.OptMapRenderProfiling.Enabled)
				return;

			var depthOrderType = AccessTools.TypeByName("RimWorldWaylith.Rendering.TransparentDepthOrder");
			var compute = depthOrderType == null ? null : AccessTools.Method(depthOrderType, "Compute");
			if (compute == null)
			{
				YaOptMod.Warning("Depth sort timer could not resolve TransparentDepthOrder.Compute; skipped.");
				return;
			}

			try
			{
				harmony.Patch(compute,
					transpiler: new HarmonyMethod(typeof(Waylith_TransparentDepthOrder_Timer),
						nameof(TimerTranspiler)));
				if (_matched)
				{
					YaOptMod.Log("Depth sort timer installed.");
					return;
				}

				YaOptMod.Warning("Depth sort timer did not match Compute IL; patch removed.");
				harmony.Unpatch(compute, HarmonyPatchType.Transpiler, harmony.Id);
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("Depth sort timer installation failed: " + ex.Message);
			}
		}

		private static IEnumerable<CodeInstruction> TimerTranspiler(IEnumerable<CodeInstruction> instructions)
		{
			_matched = false;
			var codes = new List<CodeInstruction>(instructions);

			var sortIndex = -1;
			for (var i = 0; i < codes.Count; i++)
			{
				var code = codes[i];
				if (code.opcode != OpCodes.Call || code.operand is not MethodInfo method)
					continue;
				if (!IsDepthSort(method))
					continue;

				// More than one match means the shape is not the one this patch was written for.
				if (sortIndex >= 0)
					return codes;

				sortIndex = i;
			}

			if (sortIndex < 0)
				return codes;

			var begin = AccessTools.Method(typeof(TransparentDepthTimer), nameof(TransparentDepthTimer.Begin));
			var end = AccessTools.Method(typeof(TransparentDepthTimer), nameof(TransparentDepthTimer.End));
			if (begin == null || end == null)
				return codes;

			var result = new List<CodeInstruction>(codes.Count + 2);
			for (var i = 0; i < codes.Count; i++)
			{
				if (i == sortIndex)
					result.Add(new CodeInstruction(OpCodes.Call, begin));
				result.Add(codes[i]);
				if (i == sortIndex)
					result.Add(new CodeInstruction(OpCodes.Call, end));
			}

			_matched = true;
			return result;
		}

		private static bool IsDepthSort(MethodInfo method)
		{
			if (method.Name != "Sort")
				return false;

			var parameters = method.GetParameters();
			if (parameters.Length != 4)
				return false;

			return parameters[0].ParameterType == typeof(float[]) &&
				parameters[1].ParameterType == typeof(int[]) &&
				parameters[2].ParameterType == typeof(int) &&
				parameters[3].ParameterType == typeof(int);
		}
	}
}
