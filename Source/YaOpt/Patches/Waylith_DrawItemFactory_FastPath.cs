using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Waylith.Graphics.Meshes;
using Waylith.Rendering;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Takes over draw-item creation at the call site so <see cref="MapDrawItemCache"/> answers
	/// before <c>DrawItemFactory.TryMake</c> is entered.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The first shape of this patch put a prefix and a postfix on <c>TryMake</c>. That method runs
	/// once per draw command — 2331 commands per frame in the reference measurement in
	/// <c>.analysis/1.7-MAPRENDER-IMPLEMENTATION-PLAN.md</c> §11.1 — so the two Harmony wrappers were
	/// paid 4662 times per frame and, worse, were charged to the very stage
	/// (<c>MakeDrawItems</c>) the map render profiler reports on. <see cref="MapRenderProfiler"/>
	/// already notes that per-command Harmony patches distort that measurement.
	/// </para>
	/// <para>
	/// A transpiler that swaps the callee costs nothing per command: the evaluation stack already
	/// holds the factory instance followed by the six arguments, which is exactly the parameter list
	/// of the static replacement, so the edit is a single <c>callvirt</c> → <c>call</c> operand swap
	/// and label/exception-block preservation is automatic. The memo probe the prefix used to run now
	/// happens inside the replacement, still once per command but without the wrapper.
	/// </para>
	/// <para>
	/// What a hit saves per command is the same as before: two nested Harmony prefixes, two hashed
	/// table probes in the engine, and the <c>binding.RenderQueue</c> property chain. Override
	/// commands and commands with a diagnostic prefix still run the original body, which also keeps
	/// the per-command learning path that fills the memo.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMapDrawItemFastPath"/>
	/// <seealso cref="MapDrawItemCache.TryGetFused"/>
	[ManualPatch]
	internal static class Waylith_DrawItemFactory_FastPath
	{
		private delegate FinalDrawItem RentDelegate(Matrix4x4 matrix, byte passId,
			MeshDrawGeometry meshDraw, MaterialBinding binding, bool hasOverride,
			in MaterialUniformBytes overrideUniforms,
			in MaterialTextureResourceSet<Texture> overrideResources, int queueOrder, int renderQueue,
			InstancedDrawInfo instancing, int layer, ushort hostOrder, InstanceStorageBinding[] storage);

		private static RentDelegate _rent;

		private static MethodInfo _tryMake;

		private static MethodInfo _replacement;

		private static MethodInfo _transpiler;

		private static bool _matched;

		static void Patch(Harmony harmony)
		{
			if (YaOptGlobal.Settings.OptMapDrawItemFastPath.Enabled != true)
				return;

			var factoryType = AccessTools.TypeByName("Waylith.Rendering.DrawItemFactory");
			_tryMake = factoryType == null ? null : AccessTools.Method(factoryType, "TryMake");
			_replacement = AccessTools.Method(typeof(Waylith_DrawItemFactory_FastPath), nameof(TryMake));
			_transpiler = AccessTools.Method(typeof(Waylith_DrawItemFactory_FastPath), nameof(CallSiteTranspiler));
			if (_tryMake == null || _replacement == null || _transpiler == null || !ResolveRent())
			{
				YaOptMod.Warning("Draw item fast path could not resolve its targets; skipped.");
				return;
			}

			// Both call sites iterate draw commands: the map pass builds every item here, and the
			// render-texture features go through the MeshDrawSubmission helper. Any other caller of
			// TryMake keeps the original body plus the memo patches in Waylith_DrawItemFactory_Cache.
			var targets = new List<MethodBase>(2);
			var capture = AccessTools.Method(
				AccessTools.TypeByName("RimWorldWaylith.Rendering.MapRenderFeature"), "CaptureFrame");
			if (capture != null)
				targets.Add(capture);

			var submission = AccessTools.Method(typeof(MeshDrawSubmission),
				nameof(MeshDrawSubmission.TryMakeDrawItem));
			if (submission != null)
				targets.Add(submission);

			if (targets.Count == 0)
			{
				YaOptMod.Warning("Draw item fast path found no call site to rewrite; skipped.");
				return;
			}

			var installed = 0;
			foreach (var target in targets)
			{
				try
				{
				_matched = false;
				harmony.Patch(target, transpiler: new HarmonyMethod(_transpiler));
				if (_matched)
				{
					installed++;
					continue;
				}

				// A transpiler that matched nothing would still leave the method wrapped and the
				// call-site loop rebuilt for no benefit, so the failed patch is removed instead.
				// Remove only this patch: CaptureFrame also carries the profiler's transpiler, and
				// an Unpatch by type/id would silently tear that one down as well.
				harmony.Unpatch(target, _transpiler);
				}
				catch (Exception ex)
				{
					YaOptMod.Warning("Draw item fast path could not rewrite " + target + ": " + ex.Message);
				}
			}

			if (installed == 0)
				YaOptMod.Warning(
					"Draw item fast path installed no call-site rewrite; the engine path is unchanged.");
			else
				YaOptMod.Log("Draw item fast path installed at " + installed + " call site(s).");
		}

		/// <summary>
		/// Keeps <c>FinalDrawItem.Rent</c> bound once. Rent is the engine's own pool entry point, so
		/// reusing it keeps the pool accounting identical to a vanilla call.
		/// </summary>
		private static bool ResolveRent()
		{
			if (_rent != null)
				return true;
			try
			{
				var method = AccessTools.Method(typeof(FinalDrawItem), "Rent");
				if (method == null)
					return false;
				_rent = (RentDelegate)Delegate.CreateDelegate(typeof(RentDelegate), method);
				return _rent != null;
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("Draw item fast path could not bind FinalDrawItem.Rent: " + ex.Message);
				return false;
			}
		}

		/// <summary>
		/// Replacement for <c>DrawItemFactory.TryMake</c> at the rewritten call sites. The parameter
		/// list is the instance followed by the original arguments, so the callee swap needs no stack
		/// shuffling.
		/// </summary>
		/// <remarks>
		/// Returning early skips the original method entirely, so everything it would have forwarded
		/// to <c>FinalDrawItem.Rent</c> is forwarded here, argument for argument.
		/// </remarks>
		public static FinalDrawItem TryMake(DrawItemFactory factory, in MeshDrawCommand command,
			DrawPropertyArena propertyArena, string globalKeywordKey, int queueOrder,
			string diagnosticPrefix, ushort hostOrder)
		{
			// The diagnostic path exists to report why a command was rejected; only the original
			// method produces that reason. Override commands need the property arena and differ from
			// the cached binding.
			if (diagnosticPrefix == null && command.PropertyRange.IsEmpty && _rent != null &&
				MapDrawItemCache.TryGetFused(in command, globalKeywordKey, queueOrder,
					out var geometry, out var binding, out var cachedQueue))
			{
				var renderQueue = command.RenderQueueOverride > 0
					? command.RenderQueueOverride
					: cachedQueue;

				var cachedItem = _rent(command.Matrix, command.PassId, geometry, binding, false, default,
					default, queueOrder, renderQueue, command.Instancing, command.Layer, hostOrder,
					command.Storage);
				// The engine's TryMake now marks the item's textures as used (and rehydrates them
				// under the default on-demand residency policy) after Rent. Skipping that on a hit
				// leaves cached draw textures looking cold to TextureResidency, so they are evicted
				// or offloaded while still on screen and never selected by Promote.
				if (RenderThread.IsProducerThread)
					cachedItem.EnsureTexturesResident();
				return cachedItem;
			}

			// A completed vanilla run carries the engine's own geometry and binding, so the fused slot
			// is filled with values that were never re-derived here.
			var item = factory.TryMake(in command, propertyArena, globalKeywordKey, queueOrder,
				diagnosticPrefix, hostOrder);
			if (item != null)
				MapDrawItemCache.StoreFused(in command, globalKeywordKey, queueOrder, item.Mesh,
					item.Binding);
			return item;
		}

		/// <summary>
		/// Swaps the <c>TryMake</c> callee for <see cref="TryMake"/>. Only the operand changes, so the
		/// instruction keeps its labels and exception blocks and the evaluation stack stays balanced:
		/// the instance on the stack becomes argument 0 of the static method.
		/// </summary>
		/// <remarks>
		/// Every match is counted before anything is mutated, and the method is left untouched unless
		/// exactly one call site is found. A shape change therefore disables this optimization and
		/// keeps the vanilla path plus the memo patches working.
		/// </remarks>
		private static IEnumerable<CodeInstruction> CallSiteTranspiler(
			IEnumerable<CodeInstruction> instructions)
		{
			_matched = false;
			var codes = new List<CodeInstruction>(instructions);
			if (_tryMake == null || _replacement == null)
				return codes;

			var matches = 0;
			var lastMatch = -1;
			for (var i = 0; i < codes.Count; i++)
			{
				var code = codes[i];
				if (code.opcode != OpCodes.Callvirt && code.opcode != OpCodes.Call)
					continue;
				if (!_tryMake.Equals(code.operand))
					continue;

				matches++;
				lastMatch = i;
			}

			if (matches != 1)
			{
				YaOptMod.Warning(
					"Draw item fast path expected exactly one DrawItemFactory.TryMake call in the command loop, " +
					"found " + matches + ". The engine path is left unchanged.");
				return codes;
			}

			codes[lastMatch].opcode = OpCodes.Call;
			codes[lastMatch].operand = _replacement;
			_matched = true;
			return codes;
		}
	}
}
