using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Waylith.Graphics.Meshes;
using Waylith.Rendering;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Installs frame-profiler scopes around the sub-stages of MapRenderFeature.CaptureFrame.
	/// </summary>
	/// <remarks>
	/// RimWorldWaylith is not a compile-time reference of this project, so all of its types are
	/// resolved by name. The four helper-method patches only open a scope while a map capture is
	/// in progress on the current thread; the same helpers are also called by other render
	/// features and by the render thread. The CaptureFrame transpiler adds the remaining three
	/// scopes around the draw-item loop, the persistent-source loop and final payload setup.
	/// Every anchor is validated before the first insertion; a mismatch leaves the method body
	/// unchanged and the whole patch set is rolled back.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMapRenderProfiling"/>
	/// <seealso cref="MapRenderProfiler"/>
	[ManualPatch]
	internal static class Waylith_MapRenderFeature_Profiling
	{
		private static bool _transpilerMatched;

		static void Patch(Harmony harmony)
		{
			if (!YaOptGlobal.Settings.OptMapRenderProfiling.Enabled)
				return;

			var mapRenderType = AccessTools.TypeByName("RimWorldWaylith.Rendering.MapRenderFeature");
			var depthOrderType = AccessTools.TypeByName("RimWorldWaylith.Rendering.TransparentDepthOrder");
			var capture = mapRenderType == null ? null : AccessTools.Method(mapRenderType, "CaptureFrame");
			var compute = depthOrderType == null ? null : AccessTools.Method(depthOrderType, "Compute");
			var flush = AccessTools.Method(typeof(GpuTextureService), "FlushPendingTextureCommands");
			var drain = AccessTools.Method(typeof(MeshUploader), "DrainPendingUploads");
			var snapshot = AccessTools.Method(typeof(MeshDrawSubmission), "CaptureSnapshot");
			if (capture == null || compute == null || flush == null || drain == null || snapshot == null)
			{
				YaOptMod.Warning("Map render profiling could not resolve its targets; no instrumentation installed.");
				return;
			}

			var patched = new List<MethodBase>(5);
			try
			{
				MapRenderProfiler.Enable();
				harmony.Patch(capture,
					prefix: new HarmonyMethod(typeof(Waylith_MapRenderFeature_Profiling), nameof(CapturePrefix)),
					postfix: new HarmonyMethod(typeof(Waylith_MapRenderFeature_Profiling), nameof(CapturePostfix)),
					finalizer: new HarmonyMethod(typeof(Waylith_MapRenderFeature_Profiling), nameof(CaptureFinalizer)),
					transpiler: new HarmonyMethod(typeof(Waylith_MapRenderFeature_Profiling), nameof(CaptureTranspiler)));
				patched.Add(capture);
				if (!_transpilerMatched)
				{
					YaOptMod.Warning("Map render profiling did not match CaptureFrame IL; instrumentation rolled back.");
					Rollback(harmony, patched);
					return;
				}

				PatchHelper(harmony, patched, flush, nameof(FlushPrefix), nameof(FlushPostfix), nameof(FlushFinalizer));
				PatchHelper(harmony, patched, drain, nameof(DrainPrefix), nameof(DrainPostfix), nameof(DrainFinalizer));
				PatchHelper(harmony, patched, snapshot, nameof(SnapshotPrefix), nameof(SnapshotPostfix), nameof(SnapshotFinalizer));
				PatchHelper(harmony, patched, compute, nameof(DepthOrderPrefix), nameof(DepthOrderPostfix), nameof(DepthOrderFinalizer));
			}
			catch (Exception ex)
			{
				Rollback(harmony, patched);
				YaOptMod.Warning("Map render profiling installation failed; instrumentation rolled back: " + ex.Message);
				return;
			}

			YaOptMod.Debug("Map render profiling scopes installed.");
		}

		private static void PatchHelper(Harmony harmony, List<MethodBase> patched, MethodBase target,
			string prefixName, string postfixName, string finalizerName)
		{
			harmony.Patch(target,
				prefix: new HarmonyMethod(typeof(Waylith_MapRenderFeature_Profiling), prefixName),
				postfix: new HarmonyMethod(typeof(Waylith_MapRenderFeature_Profiling), postfixName),
				finalizer: new HarmonyMethod(typeof(Waylith_MapRenderFeature_Profiling), finalizerName));
			patched.Add(target);
		}

		private static void Rollback(Harmony harmony, List<MethodBase> patched)
		{
			for (var i = patched.Count - 1; i >= 0; i--)
			{
				try
				{
					harmony.Unpatch(patched[i], HarmonyPatchType.All, harmony.Id);
				}
				catch (Exception ex)
				{
					YaOptMod.Warning("Map render profiling rollback failed for " + patched[i] + ": " + ex.Message);
				}
			}
			patched.Clear();
		}

		private static void CapturePrefix()
		{
			MapRenderProfiler.EnterMapCapture();
		}

		private static void CapturePostfix()
		{
			MapRenderProfiler.LeaveMapCapture();
		}

		private static void CaptureFinalizer(Exception __exception)
		{
			MapRenderProfiler.LeaveMapCapture();
		}

		private static void FlushPrefix()
		{
			if (MapRenderProfiler.ShouldInstrument)
				MapRenderProfiler.BeginFlushTextures();
		}

		private static void DrainPrefix()
		{
			if (MapRenderProfiler.ShouldInstrument)
				MapRenderProfiler.BeginDrainMeshUploads();
		}

		private static void SnapshotPrefix()
		{
			if (MapRenderProfiler.ShouldInstrument)
				MapRenderProfiler.BeginSnapshotCommands();
		}

		private static void DepthOrderPrefix(MeshDrawCommand[] commands, int count)
		{
			if (!MapRenderProfiler.ShouldInstrument)
				return;
			// Count before the scope opens: the scan is diagnostic bookkeeping and must not be
			// charged to the stage it is describing.
			MapRenderProfiler.CountDepthOrderCommands(commands, count);
			MapRenderProfiler.BeginDepthOrder();
		}

		/// <summary>
		/// Each helper keeps its own postfix/finalizer pair so nested calls can never close a
		/// scope opened by a different stage. A handle that was never opened is inert.
		/// </summary>
		private static void FlushPostfix() => MapRenderProfiler.EndFlushTextures();

		private static void FlushFinalizer(Exception __exception) => MapRenderProfiler.EndFlushTextures();

		private static void DrainPostfix() => MapRenderProfiler.EndDrainMeshUploads();

		private static void DrainFinalizer(Exception __exception) => MapRenderProfiler.EndDrainMeshUploads();

		private static void SnapshotPostfix() => MapRenderProfiler.EndSnapshotCommands();

		private static void SnapshotFinalizer(Exception __exception) => MapRenderProfiler.EndSnapshotCommands();

		private static void DepthOrderPostfix() => MapRenderProfiler.EndDepthOrder();

		private static void DepthOrderFinalizer(Exception __exception) => MapRenderProfiler.EndDepthOrder();

		private static IEnumerable<CodeInstruction> CaptureTranspiler(IEnumerable<CodeInstruction> instructions)
		{
			_transpilerMatched = false;
			var codes = new List<CodeInstruction>(instructions);

			var beginMake = new CodeInstruction(OpCodes.Call,
				AccessTools.Method(typeof(MapRenderProfiler), nameof(MapRenderProfiler.BeginMakeDrawItems)));
			var endMake = new CodeInstruction(OpCodes.Call,
				AccessTools.Method(typeof(MapRenderProfiler), nameof(MapRenderProfiler.EndMakeDrawItems)));
			var beginPersist = new CodeInstruction(OpCodes.Call,
				AccessTools.Method(typeof(MapRenderProfiler), nameof(MapRenderProfiler.BeginPersistAndGrabs)));
			var endPersist = new CodeInstruction(OpCodes.Call,
				AccessTools.Method(typeof(MapRenderProfiler), nameof(MapRenderProfiler.EndPersistAndGrabs)));
			var beginFinalize = new CodeInstruction(OpCodes.Call,
				AccessTools.Method(typeof(MapRenderProfiler), nameof(MapRenderProfiler.BeginFinalize)));
			var endFinalize = new CodeInstruction(OpCodes.Call,
				AccessTools.Method(typeof(MapRenderProfiler), nameof(MapRenderProfiler.EndFinalize)));
			if (beginMake.operand == null || endMake.operand == null || beginPersist.operand == null ||
				endPersist.operand == null || beginFinalize.operand == null || endFinalize.operand == null)
				return codes;

			var computeIndex = -1;
			var tryMakeIndex = -1;
			var unitYIndex = -1;
			var lastRet = -1;
			for (var i = 0; i < codes.Count; i++)
			{
				var code = codes[i];
				if (computeIndex < 0 && code.Calls("Compute") && code.operand is MethodInfo computeMethod &&
					computeMethod.DeclaringType != null && computeMethod.DeclaringType.Name == "TransparentDepthOrder")
					computeIndex = i;
				else if (tryMakeIndex < 0 && code.Calls("TryMake") && code.operand is MethodInfo makeMethod &&
						 makeMethod.DeclaringType != null && makeMethod.DeclaringType.Name == "DrawItemFactory")
					tryMakeIndex = i;
				else if (unitYIndex < 0 && code.opcode == OpCodes.Call && code.operand is MethodInfo unitY &&
						 unitY.Name == "get_UnitY" && unitY.DeclaringType == typeof(System.Numerics.Vector3))
					unitYIndex = i;

				if (code.opcode == OpCodes.Ret)
					lastRet = i;
			}

			if (computeIndex < 0 || tryMakeIndex <= computeIndex || unitYIndex <= tryMakeIndex || lastRet <= unitYIndex)
				return codes;

			var loopExit = -1;
			for (var i = tryMakeIndex + 1; i < unitYIndex; i++)
			{
				if (codes[i].opcode == OpCodes.Blt || codes[i].opcode == OpCodes.Blt_S)
				{
					loopExit = i;
					break;
				}
			}
			if (loopExit < 0)
				return codes;

			var insertBefore = new Dictionary<int, List<CodeInstruction>>();
			var insertAfter = new Dictionary<int, List<CodeInstruction>>();
			AddAfter(insertAfter, computeIndex, beginMake);
			AddAfter(insertAfter, loopExit, endMake, beginPersist);
			AddBefore(insertBefore, unitYIndex, endPersist, beginFinalize);
			AddBefore(insertBefore, lastRet, endFinalize);

			var result = new List<CodeInstruction>(codes.Count + 6);
			for (var i = 0; i < codes.Count; i++)
			{
				if (insertBefore.TryGetValue(i, out var before))
				{
					TransferLabels(codes[i], before[0]);
					result.AddRange(before);
				}

				result.Add(codes[i]);

				if (insertAfter.TryGetValue(i, out var after))
				{
					if (i + 1 < codes.Count)
						TransferLabels(codes[i + 1], after[0]);
					result.AddRange(after);
				}
			}

			_transpilerMatched = true;
			return result;
		}

		private static void AddBefore(Dictionary<int, List<CodeInstruction>> map, int index, params CodeInstruction[] items)
		{
			if (!map.TryGetValue(index, out var list))
			{
				list = new List<CodeInstruction>();
				map.Add(index, list);
			}
			list.AddRange(items);
		}

		private static void AddAfter(Dictionary<int, List<CodeInstruction>> map, int index, params CodeInstruction[] items)
		{
			if (!map.TryGetValue(index, out var list))
			{
				list = new List<CodeInstruction>();
				map.Add(index, list);
			}
			list.AddRange(items);
		}

		/// <summary>
		/// Keeps branch targets valid when a scope boundary is inserted at a jump destination.
		/// </summary>
		private static void TransferLabels(CodeInstruction from, CodeInstruction to)
		{
			if (from.labels.Count == 0)
				return;
			to.labels.AddRange(from.labels);
			from.labels.Clear();
		}
	}
}
