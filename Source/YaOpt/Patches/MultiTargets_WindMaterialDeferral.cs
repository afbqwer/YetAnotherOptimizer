using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Moves the per-tick plant material wind write out of <c>WindManagerTick</c> and onto the render
	/// frame that draws the map those materials belong to.
	/// </summary>
	/// <remarks>
	/// Vanilla writes <c>ShaderPropertyIDs.SwayHead</c> into every entry of
	/// <c>WindManager.plantMaterials</c> once per tick, from inside
	/// <c>WindManager.WindManagerTick</c> - a method <c>MapPreTick</c> calls for every map, gated on
	/// <c>Find.CurrentMap</c>. The value it writes only changes on a tick, so at most one write per
	/// frame can ever be observed; every further write inside that frame writes a value the previous
	/// write in the same frame already produced.
	///
	/// Cost model: the write count becomes <c>min(tps, fps)</c> batches per second instead of
	/// <c>tps</c>, so the saving is <c>1 - min(1, fps/tps)</c> - zero at 1x/60fps, 0.5 at 1x/30fps,
	/// 0.93 at 15x/60fps. The added per-frame cost is two reflection-backed field reads plus three
	/// comparisons, and the write loop itself is the same one vanilla runs, so the frame that does
	/// write pays exactly what vanilla paid that tick.
	///
	/// Both halves live in this one <see cref="ManualPatchAttribute"/> method on purpose. Once the
	/// transpiler has removed the vanilla loop, the frame prefix is the only writer, and neither
	/// half is allowed to exist alone: a kept loop plus an installed prefix double the writes, a
	/// removed loop without a prefix freezes the sway outright. Installing them from a single
	/// <c>Patch</c> makes the decision ordered and reversible, which a <c>[HarmonyPatch]</c> class
	/// plus a separate ManualPatch could not express - <c>TryPatchAll</c> walks types in reflection
	/// order, so neither half could read the other's outcome.
	/// </remarks>
	/// <seealso cref="WindHelper"/>
	/// <seealso cref="YaOptSettings.OptWindUpdate"/>
	[ManualPatch]
	internal static class MultiTargets_WindMaterialDeferral
	{
		/// <summary>
		/// Methods and fields the transpiler validates against. Resolved once in <see cref="Patch"/>
		/// so the transpiler itself stays free of reflection lookups.
		/// </summary>
		private static MethodInfo _countGetter;

		private static MethodInfo _setFloat;
		private static FieldInfo _plantMaterialsField;
		private static FieldInfo _swayHeadIdField;
		private static MethodInfo _replacement;
		private static bool _matched;

		static void Patch(Harmony harmony)
		{
			if (!YaOptGlobal.Settings.OptWindUpdate.Enabled)
				return;

			var tick = AccessTools.Method(typeof(WindManager), nameof(WindManager.WindManagerTick));
			var drawMapMesh = AccessTools.Method(typeof(MapDrawer), nameof(MapDrawer.DrawMapMesh));
			var swayHead = AccessTools.Field(typeof(WindManager), "plantSwayHead");
			_plantMaterialsField = AccessTools.Field(typeof(WindManager), "plantMaterials");
			_countGetter = AccessTools.PropertyGetter(typeof(List<Material>), "Count");
			_setFloat = AccessTools.Method(typeof(Material), nameof(Material.SetFloat),
				new[] { typeof(int), typeof(float) });
			_swayHeadIdField = AccessTools.Field(typeof(ShaderPropertyIDs), nameof(ShaderPropertyIDs.SwayHead));
			_replacement = AccessTools.Method(typeof(WindHelper), nameof(WindHelper.DeferredMaterialCount));

			if (tick == null || drawMapMesh == null || swayHead == null || _plantMaterialsField == null ||
				_countGetter == null || _setFloat == null || _swayHeadIdField == null || _replacement == null)
			{
				YaOptMod.Warning(
					"Plant sway deferral could not resolve one of WindManagerTick / DrawMapMesh / " +
					"WindManager.plantSwayHead / WindManager.plantMaterials / List<Material>.Count / " +
					"Material.SetFloat / ShaderPropertyIDs.SwayHead; option left inactive (vanilla behaviour).");
				return;
			}

			if (!WindHelper.Bind(swayHead, _plantMaterialsField))
			{
				YaOptMod.Warning(
					"Plant sway deferral could not bind WindManager.plantSwayHead / plantMaterials; " +
					"option left inactive (vanilla behaviour).");
				return;
			}

			try
			{
				harmony.Patch(tick, transpiler: new HarmonyMethod(
					typeof(MultiTargets_WindMaterialDeferral), nameof(Transpiler)));

				if (!_matched)
				{
					// Nothing was rewritten, so vanilla still runs. Unpatch to drop the no-op entry
					// rather than leave Harmony holding a recompiled copy of the body.
					YaOptMod.Warning(
						"Plant sway deferral did not match WindManagerTick IL; option left inactive " +
						"(vanilla behaviour).");
					harmony.Unpatch(tick, HarmonyPatchType.Transpiler, harmony.Id);
					return;
				}

				harmony.Patch(drawMapMesh, prefix: new HarmonyMethod(
					typeof(MultiTargets_WindMaterialDeferral), nameof(DrawMapMeshPrefix)));

				YaOptMod.Debug(
					"Plant sway writes moved to the render frame; WindManagerTick loop bound substituted.");
			}
			catch (Exception ex)
			{
				// The transpiler already removed the vanilla loop; without the frame prefix nothing
				// would ever write again. Take the transpiler back out so the failure stays visible
				// as "not optimized" instead of "sway frozen".
				YaOptMod.Warning("Plant sway deferral installation failed and was rolled back: " + ex.Message);
				try
				{
					harmony.Unpatch(tick, HarmonyPatchType.Transpiler, harmony.Id);
				}
				catch (Exception unpatchEx)
				{
					YaOptMod.Error("Plant sway deferral rollback failed: " + unpatchEx.Message);
				}
			}
		}

		/// <summary>
		/// Replaces the loop bound of the vanilla write loop -
		/// <c>ldsfld WindManager.plantMaterials</c> followed by <c>callvirt List&lt;Material&gt;.get_Count</c>
		/// - with a call that reports zero materials, so the loop body runs no iterations.
		/// </summary>
		/// <remarks>
		/// Only the call operand and opcode change, and the stack shape is identical: a static method
		/// whose first parameter is the list pops the same value <c>callvirt get_Count</c> popped and
		/// pushes the same <c>int</c>. No instruction is inserted, moved or removed, so labels, branch
		/// targets and exception ranges stay where they are - the reason this is preferred over
		/// truncating the method at the <c>Find.CurrentMap</c> comparison.
		///
		/// The loop body, the <c>Find.CurrentMap</c> guard and everything after the loop stay vanilla.
		/// Any shape mismatch returns <paramref name="instructions"/> untouched, which leaves the
		/// vanilla write in place; <see cref="Patch"/> then refuses to install the frame prefix.
		/// </remarks>
		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			_matched = false;
			var codes = new List<CodeInstruction>(instructions);

			var boundIndex = -1;
			var setFloatCount = 0;
			var swayIdCount = 0;
			for (var i = 0; i < codes.Count; i++)
			{
				var code = codes[i];
				if ((code.opcode == OpCodes.Callvirt || code.opcode == OpCodes.Call) &&
					Equals(code.operand, _countGetter))
				{
					// Two bounds means this is not the single-loop shape the patch was written for.
					if (boundIndex >= 0 || i == 0)
						return codes;
					var previous = codes[i - 1];
					if (previous.opcode != OpCodes.Ldsfld || !Equals(previous.operand, _plantMaterialsField))
						return codes;
					boundIndex = i;
				}
				else if (code.opcode == OpCodes.Callvirt && Equals(code.operand, _setFloat))
				{
					setFloatCount++;
				}
				else if (code.opcode == OpCodes.Ldsfld && Equals(code.operand, _swayHeadIdField))
				{
					swayIdCount++;
				}
			}

			// The bound alone is not enough evidence: require the body it bounds to still be the
			// single SetFloat(SwayHead, plantSwayHead) call.
			if (boundIndex < 0 || setFloatCount != 1 || swayIdCount != 1)
				return codes;

			codes[boundIndex].opcode = OpCodes.Call;
			codes[boundIndex].operand = _replacement;
			_matched = true;
			return codes;
		}

		/// <summary>
		/// Runs at <c>MapDrawer.DrawMapMesh</c>, which <c>Map.MapUpdate</c> calls immediately before
		/// the static and dynamic geometry of the current map is submitted, and only when that map is
		/// actually being drawn.
		/// </summary>
		/// <remarks>
		/// Hooking here rather than at <c>DynamicDrawThings</c> keeps both halves of the map in step:
		/// plants live in the section meshes drawn by <c>DrawMapMesh</c>, so writing after it would
		/// leave the static plants one frame behind the dynamic ones.
		/// </remarks>
		static void DrawMapMeshPrefix(Map ___map)
		{
			WindHelper.UpdateFor(___map);
		}
	}
}
