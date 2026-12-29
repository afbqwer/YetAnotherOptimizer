using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace YaOpt.Patches.Compatibility.HairAnim
{
	/// <summary>
	/// Redirects HairAnim's <c>Upload(Plane)</c> mesh uploads to the direct CpuStorage writer.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>Upload</c> pushes the main mesh vertices, the lock-mask UV1 channel when the hair is inked,
	/// and the plain sub-hair slice. The transpiler replaces each wrapper <c>SetVertices</c>/<c>SetUVs</c>
	/// call with <see cref="Helpers.HairAnimMeshWriter"/> calls, and removes the <c>First(verts, gridVerts)</c>
	/// slice allocation for the plain mesh.
	/// </para>
	/// <para>
	/// If the compiled instruction shape no longer matches the expected HairAnim 0.1.0 layout, the
	/// original instruction list is returned untouched and the vanilla wrapper path keeps running.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptHairAnimUploadFastPath"/>
	[HarmonyPatch]
	internal static class HairAnim_HairMesh_Upload
	{
		private const string SkippedKey = "YaOpt.Setting.Option.HairAnimUploadFastPath.Skipped";

		private static OptimizationOption _option;
		private static MethodInfo _upload;
		private static MethodInfo _setVertices;
		private static MethodInfo _setUv1;
		private static MethodInfo _first;
		private static MethodInfo _writePositionsAll;
		private static MethodInfo _writePositionsRange;
		private static MethodInfo _writeUv1;

		private static void ReportSkip(OptimizationOption option, string reason)
		{
			if (option == null || option.RuntimeSkipReason == reason)
				return;

			option.RuntimeSkipReason = reason;
			YaOptGlobal.InvalidateMarkers();
		}

		static bool Prepare()
		{
			_option = YaOptGlobal.Settings?.OptHairAnimUploadFastPath;
			var option = _option;
			if (option == null || !option.Enabled)
			{
				ReportSkip(option, string.Empty);
				return false;
			}

			var hairMesh = TypeLookup.Get("HairAnim.HairMesh");
			var plane = hairMesh?.GetNestedType("Plane", BindingFlags.Public | BindingFlags.NonPublic);
			if (hairMesh == null || plane == null)
			{
				YaOptMod.Warning("HairAnim upload fast-path: HairAnim.HairMesh/Plane not found; the option is inactive.");
				ReportSkip(option, SkippedKey.Translate().ToString());
				return false;
			}

			_upload = AccessTools.Method(hairMesh, "Upload", new[] { plane });
			_setVertices = AccessTools.Method(typeof(UnityEngine.Mesh), nameof(UnityEngine.Mesh.SetVertices),
				new[] { typeof(Vector3[]) });
			_setUv1 = AccessTools.Method(typeof(UnityEngine.Mesh), nameof(UnityEngine.Mesh.SetUVs),
				new[] { typeof(int), typeof(Vector2[]) });
			_first = ResolveFirst(hairMesh);
			_writePositionsAll = AccessTools.Method(typeof(HairAnimMeshWriter),
				nameof(HairAnimMeshWriter.WritePositionsAll));
			_writePositionsRange = AccessTools.Method(typeof(HairAnimMeshWriter),
				nameof(HairAnimMeshWriter.WritePositionsRange));
			_writeUv1 = AccessTools.Method(typeof(HairAnimMeshWriter),
				nameof(HairAnimMeshWriter.WriteUv1));

			if (_upload == null || _setVertices == null || _setUv1 == null || _first == null ||
				_writePositionsAll == null || _writePositionsRange == null || _writeUv1 == null)
			{
				YaOptMod.Warning("HairAnim upload fast-path: the Upload target signature no longer matches; the option is inactive.");
				ReportSkip(option, SkippedKey.Translate().ToString());
				return false;
			}

			ReportSkip(option, string.Empty);
			return true;
		}

		static MethodBase TargetMethod()
		{
			return _upload;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var original = new List<CodeInstruction>(instructions);

			var setVerticesIndices = new List<int>();
			var setUv1Indices = new List<int>();
			int firstIndex = -1;

			for (int i = 0; i < original.Count; i++)
			{
				var instruction = original[i];
				if (instruction.opcode == OpCodes.Call && IsFirst(instruction.operand as MethodInfo))
					firstIndex = i;
				else if (IsCall(instruction, _setVertices))
					setVerticesIndices.Add(i);
				else if (IsCall(instruction, _setUv1))
					setUv1Indices.Add(i);
			}

			// The plain-mesh SetVertices is the call right after the First<Vector3> slice; the other
			// SetVertices call is the main mesh. The UV1 call appears exactly once in the compiled body.
			int plainSetVertices = -1;
			if (firstIndex >= 0 && firstIndex + 1 < original.Count &&
				IsCall(original[firstIndex + 1], _setVertices))
			{
				plainSetVertices = firstIndex + 1;
			}

			int mainSetVertices = -1;
			foreach (var index in setVerticesIndices)
			{
				if (index != plainSetVertices)
					mainSetVertices = index;
			}

			// The First call is dropped, so it must carry no branch target or handler metadata that the
			// move to the surviving plain-mesh call could lose.
			bool firstIsFree = firstIndex < 0 ||
				(original[firstIndex].labels.Count == 0 && original[firstIndex].blocks.Count == 0);

			// The writer consumes the channel constant left on the stack. The compiler evaluates the call
			// arguments left to right, so the fixed lock-mask channel (ldc.i4.1) is three instructions
			// before SetUVs: ldc.i4.1, ldloc.0, ldfld HairSkin::lockIds.
			bool uvChannelConstantIsExpected = setUv1Indices.Count == 1 &&
				setUv1Indices[0] >= 3 &&
				original[setUv1Indices[0] - 3].opcode == OpCodes.Ldc_I4_1;

			bool shapeOk = firstIndex >= 0 && plainSetVertices >= 0 && mainSetVertices >= 0 &&
				setUv1Indices.Count == 1 && setVerticesIndices.Count == 2 &&
				firstIsFree && uvChannelConstantIsExpected;

			if (!shapeOk)
			{
				YaOptMod.Warning("HairAnim upload fast-path: the Upload instruction shape changed; the vanilla upload path is kept.");
				ReportSkip(_option, SkippedKey.Translate().ToString());
				return original;
			}

			var result = new List<CodeInstruction>(original.Count);
			for (int i = 0; i < original.Count; i++)
			{
				var instruction = original[i];

				if (i == firstIndex)
				{
					// Drop the First<Vector3> allocation; its labels/blocks move to the next surviving
					// instruction, which is the redirected plain-mesh write.
					original[firstIndex + 1].labels.AddRange(instruction.labels);
					original[firstIndex + 1].blocks.AddRange(instruction.blocks);
					continue;
				}

				if (i == mainSetVertices)
				{
					result.Add(ReplaceCall(instruction, _writePositionsAll));
					continue;
				}

				if (i == plainSetVertices)
				{
					result.Add(ReplaceCall(instruction, _writePositionsRange));
					continue;
				}

				if (i == setUv1Indices[0])
				{
					result.Add(ReplaceCall(instruction, _writeUv1));
					continue;
				}

				result.Add(instruction);
			}

			return result;
		}

		private static bool IsCall(CodeInstruction instruction, MethodInfo target)
		{
			return (instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt) &&
				Equals(instruction.operand as MethodInfo, target);
		}

		private static CodeInstruction ReplaceCall(CodeInstruction instruction, MethodInfo target)
		{
			return new CodeInstruction(OpCodes.Call, target)
			{
				labels = instruction.labels,
				blocks = instruction.blocks
			};
		}

		private static MethodInfo ResolveFirst(Type hairMesh)
		{
			foreach (var method in hairMesh.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
			{
				if (method.IsGenericMethodDefinition && method.Name == "First")
					return method;
			}
			return null;
		}

		private static bool IsFirst(MethodInfo method)
		{
			return _first != null && method != null && method.IsGenericMethod &&
				method.GetGenericMethodDefinition() == _first &&
				method.GetGenericArguments().Length == 1 &&
				method.GetGenericArguments()[0] == typeof(Vector3);
		}
	}
}
