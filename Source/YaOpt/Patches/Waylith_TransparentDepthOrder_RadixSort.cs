using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Replaces <c>Array.Sort&lt;float, int&gt;(float[], int[], int, int)</c> inside
	/// <c>TransparentDepthOrder.Compute</c> with <see cref="TransparentDepthSort.Sort"/>, a stable
	/// radix sort over the same argument shape.
	/// </summary>
	/// <remarks>
	/// The depth order is one of the two remaining hot spots in the map capture path, and its cost
	/// is dominated by that sort: the stage is O(n) filtering plus O(k) key building plus
	/// O(k log k) sorting, and only the last term is removable without touching the transform or the
	/// rank assignment.
	///
	/// Only the call operand changes, so the surrounding key generation, the distinct-key count and
	/// the 65535 scaling stay vanilla. The one behavioural difference is tie order: every radix pass
	/// is stable, while the generic introsort is not. Equal keys share a rank either way, so the
	/// assigned ranks are identical; only the draw order within one rank group differs.
	///
	/// Off by default: whether this pays depends on how many transparent commands a frame actually
	/// has, which the <c>transparent</c> counter reports.
	/// </remarks>
	[ManualPatch]
	internal static class Waylith_TransparentDepthOrder_RadixSort
	{
		private static bool _matched;

		static void Patch(Harmony harmony)
		{
			if (!YaOptGlobal.Settings.OptMapTransparentRadixSort.Enabled)
				return;

			var depthOrderType = AccessTools.TypeByName("RimWorldWaylith.Rendering.TransparentDepthOrder");
			var compute = depthOrderType == null ? null : AccessTools.Method(depthOrderType, "Compute");
			if (compute == null)
			{
				YaOptMod.Warning("Transparent depth radix sort could not resolve TransparentDepthOrder.Compute; skipped.");
				return;
			}

			try
			{
				harmony.Patch(compute,
					transpiler: new HarmonyMethod(typeof(Waylith_TransparentDepthOrder_RadixSort),
						nameof(SortTranspiler)));
				if (_matched)
				{
					YaOptMod.Log("Transparent depth radix sort installed.");
					return;
				}

				YaOptMod.Warning("Transparent depth radix sort did not match Compute IL; patch removed.");
				harmony.Unpatch(compute, HarmonyPatchType.Transpiler, harmony.Id);
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("Transparent depth radix sort installation failed: " + ex.Message);
			}
		}

		private static IEnumerable<CodeInstruction> SortTranspiler(IEnumerable<CodeInstruction> instructions)
		{
			_matched = false;
			var codes = new List<CodeInstruction>(instructions);

			var sortIndex = -1;
			for (var i = 0; i < codes.Count; i++)
			{
				var code = codes[i];
				if (code.opcode != OpCodes.Call || code.operand is not MethodInfo method)
					continue;
				if (!IsFloatIntArraySort(method))
					continue;

				// More than one match means the shape is not the one this patch was written for.
				if (sortIndex >= 0)
					return codes;

				sortIndex = i;
			}

			if (sortIndex < 0)
				return codes;

			var replacement = AccessTools.Method(typeof(TransparentDepthSort), nameof(TransparentDepthSort.Sort));
			if (replacement == null)
				return codes;

			codes[sortIndex].operand = replacement;
			_matched = true;
			return codes;
		}

		private static bool IsFloatIntArraySort(MethodInfo method)
		{
			if (method.Name != "Sort" || !method.IsGenericMethod)
				return false;
			if (method.DeclaringType != typeof(Array))
				return false;

			var genericArguments = method.GetGenericArguments();
			if (genericArguments.Length != 2)
				return false;
			if (genericArguments[0] != typeof(float) || genericArguments[1] != typeof(int))
				return false;

			var parameters = method.GetParameters();
			if (parameters.Length != 4)
				return false;
			if (parameters[0].ParameterType != typeof(float[]))
				return false;
			if (parameters[1].ParameterType != typeof(int[]))
				return false;
			return parameters[2].ParameterType == typeof(int) && parameters[3].ParameterType == typeof(int);
		}
	}
}
