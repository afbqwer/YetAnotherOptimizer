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
	/// Redirects HairAnim's <c>DrawUnder(...) trailing-mesh</c> vertex upload to the direct CpuStorage writer.
	/// </summary>
	/// <remarks>
	/// When the hair has a trailing strand, <c>DrawUnder</c> pushes <c>skin.back</c> onto the lazy
	/// <c>backMesh</c> through the compatibility wrapper. The transpiler replaces that one
	/// <c>SetVertices</c> call with the direct writer. If the compiled instruction shape differs from
	/// the expected HairAnim 0.1.0 layout, the original body is left untouched.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptHairAnimUploadFastPath"/>
	[HarmonyPatch]
	internal static class HairAnim_HairMesh_DrawUnder
	{
		private const string SkippedKey = "YaOpt.Setting.Option.HairAnimUploadFastPath.Skipped";

		private static OptimizationOption _option;
		private static MethodInfo _drawUnder;
		private static MethodInfo _setVertices;
		private static MethodInfo _writePositionsAll;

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
			var state = hairMesh?.GetNestedType("State", BindingFlags.Public | BindingFlags.NonPublic);
			if (hairMesh == null || plane == null || state == null)
			{
				YaOptMod.Warning("HairAnim upload fast-path: HairAnim.HairMesh/Plane/State not found; the option is inactive.");
				ReportSkip(option, SkippedKey.Translate().ToString());
				return false;
			}

			_drawUnder = AccessTools.Method(hairMesh, "DrawUnder", new[]
			{
				typeof(PawnRenderNode), state, plane,
				typeof(Matrix4x4), typeof(Color), typeof(float)
			});
			_setVertices = AccessTools.Method(typeof(UnityEngine.Mesh), nameof(UnityEngine.Mesh.SetVertices),
				new[] { typeof(Vector3[]) });
			_writePositionsAll = AccessTools.Method(typeof(HairAnimMeshWriter),
				nameof(HairAnimMeshWriter.WritePositionsAll));

			if (_drawUnder == null || _setVertices == null || _writePositionsAll == null)
			{
				YaOptMod.Warning("HairAnim upload fast-path: the DrawUnder target signature no longer matches; the option is inactive.");
				ReportSkip(option, SkippedKey.Translate().ToString());
				return false;
			}

			ReportSkip(option, string.Empty);
			return true;
		}

		static MethodBase TargetMethod()
		{
			return _drawUnder;
		}

		private static bool IsCall(CodeInstruction instruction, MethodInfo target)
		{
			return (instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt) &&
				Equals(instruction.operand as MethodInfo, target);
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var original = new List<CodeInstruction>(instructions);

			var setVerticesIndices = new List<int>();
			for (int i = 0; i < original.Count; i++)
			{
				if (IsCall(original[i], _setVertices))
					setVerticesIndices.Add(i);
			}

			if (setVerticesIndices.Count != 1)
			{
				YaOptMod.Warning("HairAnim upload fast-path: the DrawUnder instruction shape changed; the vanilla upload path is kept.");
				ReportSkip(_option, SkippedKey.Translate().ToString());
				return original;
			}

			var target = setVerticesIndices[0];
			var result = new List<CodeInstruction>(original.Count);
			for (int i = 0; i < original.Count; i++)
			{
				if (i == target)
				{
					result.Add(new CodeInstruction(OpCodes.Call, _writePositionsAll)
					{
						labels = original[i].labels,
						blocks = original[i].blocks
					});
				}
				else
				{
					result.Add(original[i]);
				}
			}

			return result;
		}
	}
}
