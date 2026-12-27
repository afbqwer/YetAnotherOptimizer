using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Waylith.Graphics.Meshes;
using Waylith.Rendering;

namespace YaOpt.Patches
{
	/// <summary>
	/// Short-circuits the two engine lookups <c>DrawItemFactory.TryMake</c> performs for every draw
	/// command, using <see cref="MapDrawItemCache"/>.
	/// </summary>
	/// <remarks>
	/// The instrumented profile puts <c>BindingResolve</c> + <c>TryResolveMesh</c> at 75.8% of the
	/// per-command cost, and the steady-state counters show those lookups are pure hits: zero mesh
	/// rebuilds, zero new bindings, 0.68% binding updates. Both methods therefore spend their time
	/// re-deriving an answer that has not changed.
	///
	/// A prefix returns false only when the memo reproduces exactly what the original would have
	/// returned; a postfix (guarded by <c>__runOriginal</c>) stores the original's result so the
	/// next frame can take the short path. <c>TryMake</c> itself is untouched: it still computes the
	/// render queue and still rents a <c>FinalDrawItem</c>, so override commands, diagnostics,
	/// per-draw storage and the pipeline cache fields keep their vanilla behaviour.
	///
	/// Both targets are patched by reflection because <c>MaterialBindingCache</c> is internal and
	/// <c>TryResolveMesh</c> is private. Neither is publicized by this project.
	/// </remarks>
	[ManualPatch]
	internal static class Waylith_DrawItemFactory_Cache
	{
		static void Patch(Harmony harmony)
		{
			if (!YaOptGlobal.Settings.OptMapDrawItemCache.Enabled)
			{
				// The option can be turned off and unpatched while slots still hold the last epoch's
				// references; no table access follows then, so drop them here while on the main thread.
				MapDrawItemCache.Clear();
				return;
			}

			var factoryType = AccessTools.TypeByName("Waylith.Rendering.DrawItemFactory");
			var bindingCacheType = AccessTools.TypeByName("Waylith.Rendering.MaterialBindingCache");
			var materialType = AccessTools.TypeByName("Waylith.Rendering.Material");
			var resolveMesh = factoryType == null ? null : AccessTools.Method(factoryType, "TryResolveMesh");
			var tryGetOrCreate = bindingCacheType == null
				? null
				: AccessTools.Method(bindingCacheType, "TryGetOrCreate");
			var factoryDispose = factoryType == null ? null : AccessTools.Method(factoryType, "Dispose");
			var materialDispose = materialType == null ? null : AccessTools.Method(materialType, "Dispose");

			// The dispose hooks are part of the invalidation contract: without them a released material
			// or a rebuilt factory leaves the memo pointing at stale bindings.
			if (resolveMesh == null || tryGetOrCreate == null || factoryDispose == null || materialDispose == null)
			{
				YaOptMod.Warning("Map draw item cache could not resolve its engine targets; skipped.");
				return;
			}

			var patched = new List<MethodBase>(4);
			try
			{
				harmony.Patch(resolveMesh,
					prefix: new HarmonyMethod(typeof(Waylith_DrawItemFactory_Cache), nameof(ResolveMeshPrefix)),
					postfix: new HarmonyMethod(typeof(Waylith_DrawItemFactory_Cache), nameof(ResolveMeshPostfix)));
				patched.Add(resolveMesh);

				harmony.Patch(tryGetOrCreate,
					prefix: new HarmonyMethod(typeof(Waylith_DrawItemFactory_Cache), nameof(TryGetOrCreatePrefix)),
					postfix: new HarmonyMethod(typeof(Waylith_DrawItemFactory_Cache), nameof(TryGetOrCreatePostfix)));
				patched.Add(tryGetOrCreate);

				harmony.Patch(materialDispose,
					postfix: new HarmonyMethod(typeof(Waylith_DrawItemFactory_Cache),
						nameof(MaterialDisposePostfix)));
				patched.Add(materialDispose);

				// A new factory (device change, renderer shutdown) discards both engine caches, so
				// every memo entry would point at a binding or geometry the engine no longer owns.
				harmony.Patch(factoryDispose,
					postfix: new HarmonyMethod(typeof(Waylith_DrawItemFactory_Cache),
						nameof(FactoryDisposePostfix)));
				patched.Add(factoryDispose);

				MapDrawItemCache.Install();
				YaOptMod.Log("Map draw item cache installed.");
			}
			catch (Exception ex)
			{
				for (var i = patched.Count - 1; i >= 0; i--)
				{
					try
					{
						harmony.Unpatch(patched[i], HarmonyPatchType.All, harmony.Id);
					}
					catch (Exception unpatchEx)
					{
						YaOptMod.Warning("Map draw item cache rollback failed for " + patched[i] + ": " +
							unpatchEx.Message);
					}
				}
				YaOptMod.Warning("Map draw item cache installation failed; rolled back: " + ex.Message);
			}
		}

		private static bool ResolveMeshPrefix(Mesh mesh, int submeshIndex, bool describeFailure,
			out MeshDrawGeometry meshDraw, out string failureReason, ref bool __result)
		{
			// Diagnostics want the real rejection reason; never take the short path for them.
			if (describeFailure || !MapDrawItemCache.TryGetGeometry(mesh, submeshIndex, out meshDraw))
			{
				meshDraw = null;
				failureReason = null;
				return true;
			}

			failureReason = string.Empty;
			__result = true;
			return false;
		}

		private static void ResolveMeshPostfix(Mesh mesh, int submeshIndex, MeshDrawGeometry meshDraw,
			bool __result, bool __runOriginal)
		{
			if (__runOriginal && __result)
				MapDrawItemCache.StoreGeometry(mesh, submeshIndex, meshDraw);
		}

		private static bool TryGetOrCreatePrefix(Material material, string globalKeywordKey,
			out MaterialBinding binding, ref bool __result)
		{
			if (!MapDrawItemCache.TryGetBinding(material, globalKeywordKey, out binding))
			{
				binding = null;
				return true;
			}

			// The original hit path always refreshes the storage arrays; skipping it would let
			// binding.StorageArrays lag behind material.StorageArrays for instanced draws.
			binding.UpdateStorageArrays(material.StorageArrays);
			__result = true;
			return false;
		}

		private static void TryGetOrCreatePostfix(Material material, string globalKeywordKey,
			MaterialBinding binding, bool __result, bool __runOriginal)
		{
			if (__runOriginal && __result)
				MapDrawItemCache.StoreBinding(material, globalKeywordKey, binding);
		}

		/// <summary>
		/// A released material can leave a cached binding pointing at freed textures. The engine
		/// notices on its own next cache lookup; the memo has to be told explicitly.
		/// </summary>
		private static void MaterialDisposePostfix()
		{
			MapDrawItemCache.Invalidate();
		}

		private static void FactoryDisposePostfix()
		{
			MapDrawItemCache.Invalidate();
		}
	}
}
