using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Installs sampled sub-stage scopes and exact counters inside DrawItemFactory.TryMake.
	/// </summary>
	/// <remarks>
	/// Patching TryResolveMesh itself makes Harmony rebuild a method that indexes a
	/// ReadOnlySpan, which is fragile on this runtime. Instead the TryMake transpiler wraps the
	/// four calls in place. All targets are resolved by name because RimWorldWaylith internals
	/// are not compile-time references. A mismatch leaves the method body untouched and rolls
	/// back the whole patch set.
	///
	/// TryMake deliberately carries no Harmony prefix, postfix or finalizer. Those run once per
	/// draw command (thousands per frame), and their cost is charged to the very stage being
	/// measured. The transpiler emits a single static call for the per-command counter instead;
	/// the TryMake context itself is owned by the enclosing loop in CaptureFrame.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMapRenderProfiling"/>
	[ManualPatch]
	internal static class Waylith_DrawItemFactory_Profiling
	{
		private static bool _transpilerMatched;

		static void Patch(Harmony harmony)
		{
			if (!YaOptGlobal.Settings.OptMapRenderProfiling.Enabled)
				return;

			var factoryType = AccessTools.TypeByName("Waylith.Rendering.DrawItemFactory");
			var tryMake = factoryType == null ? null : AccessTools.Method(factoryType, "TryMake");
			var bindingUpdate = AccessTools.TypeByName("Waylith.Rendering.MaterialBinding") == null
				? null
				: AccessTools.Method(AccessTools.TypeByName("Waylith.Rendering.MaterialBinding"), "Update");
			var meshGeometryCtor = FirstConstructor(AccessTools.TypeByName("Waylith.Rendering.MeshDrawGeometry"));
			var bindingCtor = FirstConstructor(AccessTools.TypeByName("Waylith.Rendering.MaterialBinding"));

			if (tryMake == null || bindingUpdate == null || meshGeometryCtor == null || bindingCtor == null)
			{
				YaOptMod.Warning("Map render profiling could not resolve TryMake sub-stage targets; no counters installed.");
				return;
			}

			var patched = new List<(MethodBase Target, MethodInfo Patch)>(8);
			try
			{
				var transpiler = new HarmonyMethod(typeof(Waylith_DrawItemFactory_Profiling),
					nameof(TryMakeTranspiler));
				harmony.Patch(tryMake, transpiler: transpiler);
				patched.Add((tryMake, transpiler.method));
				if (!_transpilerMatched)
				{
					YaOptMod.Warning("Map render profiling did not match TryMake IL; instrumentation rolled back.");
					Rollback(harmony, patched);
					return;
				}

				AddPostfix(harmony, patched, meshGeometryCtor, nameof(MeshGeometryCtorPostfix));
				AddPostfix(harmony, patched, bindingCtor, nameof(BindingCtorPostfix));
				AddPostfix(harmony, patched, bindingUpdate, nameof(BindingUpdatePostfix));
			}
			catch (Exception ex)
			{
				Rollback(harmony, patched);
				YaOptMod.Warning("Map render profiling TryMake installation failed; instrumentation rolled back: " + ex.Message);
				return;
			}

			YaOptMod.Debug("Map render profiling TryMake scopes and counters installed.");
		}

		private static ConstructorInfo FirstConstructor(Type type)
		{
			if (type == null)
				return null;
			var constructors = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			return constructors.Length == 0 ? null : constructors[0];
		}

		private static void AddPostfix(Harmony harmony, List<(MethodBase Target, MethodInfo Patch)> patched,
			MethodBase target, string postfixName)
		{
			var postfix = new HarmonyMethod(typeof(Waylith_DrawItemFactory_Profiling), postfixName);
			harmony.Patch(target, postfix: postfix);
			patched.Add((target, postfix.method));
		}

		private static void Rollback(Harmony harmony, List<(MethodBase Target, MethodInfo Patch)> patched)
		{
			for (var i = patched.Count - 1; i >= 0; i--)
			{
				try
				{
					harmony.Unpatch(patched[i].Target, patched[i].Patch);
				}
				catch (Exception ex)
				{
					YaOptMod.Warning("Map render profiling rollback failed for " + patched[i].Patch + ": " + ex.Message);
				}
			}
			patched.Clear();
		}

		private static void MeshGeometryCtorPostfix() => MapRenderProfiler.CountMeshGeometryNew();

		private static void BindingCtorPostfix() => MapRenderProfiler.CountBindingNew();

		private static void BindingUpdatePostfix() => MapRenderProfiler.CountBindingUpdate();

		private static CodeInstruction Call(string methodName)
		{
			return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(MapRenderProfiler), methodName));
		}

		private static IEnumerable<CodeInstruction> TryMakeTranspiler(IEnumerable<CodeInstruction> instructions)
		{
			_transpilerMatched = false;
			var codes = new List<CodeInstruction>(instructions);
			var enter = Call(nameof(MapRenderProfiler.EnterTryMake));
			var beginResolve = Call(nameof(MapRenderProfiler.BeginTryResolveMesh));
			var endResolve = Call(nameof(MapRenderProfiler.EndTryResolveMesh));
			var countResolve = Call(nameof(MapRenderProfiler.CountResolveFailureIfFalse));
			var beginBinding = Call(nameof(MapRenderProfiler.BeginBindingResolve));
			var endBinding = Call(nameof(MapRenderProfiler.EndBindingResolve));
			var countOverride = Call(nameof(MapRenderProfiler.CountOverrideCommand));
			var beginOverrides = Call(nameof(MapRenderProfiler.BeginApplyOverrides));
			var endOverrides = Call(nameof(MapRenderProfiler.EndApplyOverrides));
			var countProperties = Call(nameof(MapRenderProfiler.CountPropertySpan));
			var beginRent = Call(nameof(MapRenderProfiler.BeginRentAndWrite));
			var endRent = Call(nameof(MapRenderProfiler.EndRentAndWrite));
			var countRent = Call(nameof(MapRenderProfiler.CountRent));
			if (enter.operand == null || beginResolve.operand == null || endResolve.operand == null ||
				countResolve.operand == null ||
				beginBinding.operand == null || endBinding.operand == null || countOverride.operand == null ||
				beginOverrides.operand == null || endOverrides.operand == null || countProperties.operand == null ||
				beginRent.operand == null || endRent.operand == null || countRent.operand == null)
				return codes;

			var resolveIndex = -1;
			var bindingIndex = -1;
			var isEmptyIndex = -1;
			var getPropertiesIndex = -1;
			var applyOverridesIndex = -1;
			var rentIndices = new List<int>(2);
			for (var i = 0; i < codes.Count; i++)
			{
				if (!(codes[i].operand is MethodInfo method) || method.DeclaringType == null)
					continue;
				var declaringType = method.DeclaringType.Name;
				if (resolveIndex < 0 && declaringType == "DrawItemFactory" && method.Name == "TryResolveMesh")
					resolveIndex = i;
				else if (bindingIndex < 0 && declaringType == "MaterialBindingCache" && method.Name == "TryGetOrCreate")
					bindingIndex = i;
				else if (isEmptyIndex < 0 && declaringType == "DrawPropertyRange" && method.Name == "get_IsEmpty")
					isEmptyIndex = i;
				else if (getPropertiesIndex < 0 && declaringType == "DrawPropertyArena" && method.Name == "GetProperties")
					getPropertiesIndex = i;
				else if (applyOverridesIndex < 0 && declaringType == "MaterialBindingResolver" && method.Name == "ApplyOverrides")
					applyOverridesIndex = i;
				else if (declaringType == "FinalDrawItem" && method.Name == "Rent")
					rentIndices.Add(i);
			}

			if (resolveIndex < 0 || bindingIndex <= resolveIndex || isEmptyIndex <= bindingIndex ||
				getPropertiesIndex <= isEmptyIndex || applyOverridesIndex <= getPropertiesIndex ||
				rentIndices.Count != 2 || rentIndices[0] <= isEmptyIndex ||
				rentIndices[0] >= getPropertiesIndex || rentIndices[1] <= applyOverridesIndex)
				return codes;

			var branchIndex = isEmptyIndex + 1;
			if (branchIndex >= codes.Count ||
				(codes[branchIndex].opcode != OpCodes.Brfalse && codes[branchIndex].opcode != OpCodes.Brfalse_S) ||
				!(codes[branchIndex].operand is Label overrideLabel))
				return codes;

			var overrideStart = -1;
			for (var i = branchIndex + 1; i < getPropertiesIndex; i++)
			{
				if (codes[i].labels.Contains(overrideLabel))
				{
					overrideStart = i;
					break;
				}
			}
			if (overrideStart < 0)
				return codes;

			var insertBefore = new Dictionary<int, List<CodeInstruction>>();
			var insertAfter = new Dictionary<int, List<CodeInstruction>>();
			AddBefore(insertBefore, resolveIndex, beginResolve);
			AddAfter(insertAfter, resolveIndex, endResolve, new CodeInstruction(OpCodes.Dup), countResolve);
			AddBefore(insertBefore, bindingIndex, beginBinding);
			AddAfter(insertAfter, bindingIndex, endBinding);
			AddBefore(insertBefore, overrideStart, countOverride);
			AddBefore(insertBefore, getPropertiesIndex, beginOverrides);
			AddAfter(insertAfter, getPropertiesIndex, new CodeInstruction(OpCodes.Dup), countProperties);
			AddAfter(insertAfter, applyOverridesIndex, endOverrides);
			AddBefore(insertBefore, rentIndices[0], beginRent);
			AddAfter(insertAfter, rentIndices[0], endRent, countRent);
			AddBefore(insertBefore, rentIndices[1], beginRent);
			AddAfter(insertAfter, rentIndices[1], endRent, countRent);

			// Close the wall-clock interval on every exit. TryMake has four returns (two null,
			// two FinalDrawItem.Rent); missing one would leave the timer open and charge the
			// caller's time to the next command. A fresh instance per site keeps labels and
			// blocks independent.
			var endTryMakeMethod = AccessTools.Method(typeof(MapRenderProfiler),
				nameof(MapRenderProfiler.EndTryMake));
			if (endTryMakeMethod == null)
				return codes;
			var exitCount = 0;
			for (var i = 0; i < codes.Count; i++)
			{
				if (codes[i].opcode != OpCodes.Ret)
					continue;
				// An exception-handler boundary cannot be crossed by a plain insert.
				if (codes[i].blocks.Count > 0)
					return codes;
				AddBefore(insertBefore, i, new CodeInstruction(OpCodes.Call, endTryMakeMethod));
				exitCount++;
			}

			var result = new List<CodeInstruction>(codes.Count + 21 + exitCount);
			for (var i = 0; i < codes.Count; i++)
			{
				if (i == 0)
				{
					// Entry counter for the per-command rate; the enclosing loop in CaptureFrame
					// has already marked this thread as inside TryMake.
					TransferLabels(codes[0], enter);
					result.Add(enter);
				}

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

		private static void TransferLabels(CodeInstruction from, CodeInstruction to)
		{
			if (from.labels.Count == 0)
				return;
			to.labels.AddRange(from.labels);
			from.labels.Clear();
		}
	}
}
