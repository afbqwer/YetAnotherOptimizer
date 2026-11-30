using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Waylith.Rendering;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Replaces the unconditional submission sort in <c>MeshDrawSubmission.CaptureSnapshot()</c>
	/// with <see cref="SnapshotSortFastPath.SortIfNeeded{T}"/>.
	/// </summary>
	/// <remarks>
	/// The target sorts a span of a private nested struct with a cached <c>Comparison&lt;T&gt;</c>
	/// delegate. The helper keeps the same signature and the same semantics but scans first, and the
	/// scan is exact because the comparer can never report two elements as equal (Order then a
	/// globally unique Sequence). Only the call operand is rewritten, so no instruction is moved and
	/// labels, blocks and exception handlers stay valid.
	///
	/// Every anchor is validated before the single rewrite: exactly one generic
	/// <c>System.MemoryExtensions.Sort&lt;T&gt;(Span&lt;T&gt;, Comparison&lt;T&gt;)</c> call, and a
	/// <c>Comparison&lt;T&gt;</c> load within reach of it. A mismatch leaves the method untouched.
	/// </remarks>
	[ManualPatch]
	internal static class Waylith_MeshDrawSubmission_SnapshotSort
	{
		private const string MemoryExtensionsTypeName = "System.MemoryExtensions";

		private static bool _matched;

		static void Patch(Harmony harmony)
		{
			if (!YaOptGlobal.Settings.OptMapSnapshotSortSkip.Enabled)
				return;

			var target = AccessTools.Method(typeof(MeshDrawSubmission), nameof(MeshDrawSubmission.CaptureSnapshot));
			if (target == null)
			{
				YaOptMod.Warning("Snapshot sort fast path could not resolve MeshDrawSubmission.CaptureSnapshot; skipped.");
				return;
			}

			try
			{
				harmony.Patch(target,
					transpiler: new HarmonyMethod(typeof(Waylith_MeshDrawSubmission_SnapshotSort),
						nameof(SnapshotTranspiler)));
				if (_matched)
				{
					YaOptMod.Log("Snapshot sort fast path installed.");
					return;
				}

				YaOptMod.Warning("Snapshot sort fast path did not match CaptureSnapshot IL; patch removed.");
				harmony.Unpatch(target, HarmonyPatchType.Transpiler, harmony.Id);
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("Snapshot sort fast path installation failed: " + ex.Message);
			}
		}

		private static IEnumerable<CodeInstruction> SnapshotTranspiler(IEnumerable<CodeInstruction> instructions)
		{
			_matched = false;
			var codes = new List<CodeInstruction>(instructions);

			var sortIndex = -1;
			var sortArg = default(Type);
			for (var i = 0; i < codes.Count; i++)
			{
				var code = codes[i];
				if (code.opcode != OpCodes.Call || code.operand is not MethodInfo method)
					continue;
				if (!IsSpanSort(method))
					continue;

				// A second match means the shape is not the one this patch was written against.
				if (sortIndex >= 0)
					return codes;

				sortIndex = i;
				sortArg = method.GetGenericArguments()[0];
			}

			if (sortIndex < 0 || sortArg == null)
				return codes;
			if (!HasComparisonOperand(codes, sortIndex, sortArg))
				return codes;

			var replacement = AccessTools.Method(typeof(SnapshotSortFastPath),
				nameof(SnapshotSortFastPath.SortIfNeeded));
			if (replacement == null)
				return codes;

			codes[sortIndex].operand = replacement.MakeGenericMethod(sortArg);
			_matched = true;
			return codes;
		}

		private static bool IsSpanSort(MethodInfo method)
		{
			if (method.Name != nameof(MemoryExtensions.Sort) || !method.IsGenericMethod)
				return false;
			if (method.DeclaringType == null || method.DeclaringType.FullName != MemoryExtensionsTypeName)
				return false;

			var genericArguments = method.GetGenericArguments();
			if (genericArguments.Length != 1)
				return false;

			var parameters = method.GetParameters();
			if (parameters.Length != 2)
				return false;
			if (parameters[0].ParameterType != typeof(Span<>).MakeGenericType(genericArguments[0]))
				return false;
			return parameters[1].ParameterType == typeof(Comparison<>).MakeGenericType(genericArguments[0]);
		}

		/// <summary>
		/// The operand on the stack must be the same <c>Comparison&lt;T&gt;</c> the replaced method
		/// expects; a cached delegate field load or a fresh delegate construction both qualify.
		/// </summary>
		private static bool HasComparisonOperand(List<CodeInstruction> codes, int sortIndex, Type argType)
		{
			var comparisonType = typeof(Comparison<>).MakeGenericType(argType);
			for (var i = sortIndex - 1; i >= 0 && sortIndex - i <= 16; i--)
			{
				var code = codes[i];
				if (code.operand is FieldInfo field && field.FieldType == comparisonType)
					return true;
				if (code.operand is ConstructorInfo ctor && ctor.DeclaringType == comparisonType)
					return true;
			}
			return false;
		}
	}
}
