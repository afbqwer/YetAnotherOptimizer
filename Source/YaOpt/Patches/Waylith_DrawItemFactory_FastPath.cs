using System;
using System.Numerics;
using System.Reflection;
using HarmonyLib;
using Waylith.Graphics.Meshes;
using Waylith.Rendering;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Takes over <c>DrawItemFactory.TryMake</c> for commands whose answer is already known, so
	/// the whole per-command resolution collapses into one sequential table read plus a rent.
	/// </summary>
	/// <remarks>
	/// The two memo tables patched elsewhere still run on a miss, which keeps this patch strictly
	/// additive: a cold frame or an unfamiliar command behaves exactly as it does today.
	///
	/// What a hit saves, per command:
	///
	/// <list type="bullet">
	/// <item>two Harmony prefix entries into <c>TryResolveMesh</c> and <c>MaterialBindingCache.TryGetOrCreate</c></item>
	/// <item>two hashed table probes, replaced by one index-addressed read</item>
	/// <item>the <c>binding.RenderQueue</c> property chain, cached in the entry</item>
	/// </list>
	///
	/// Commands that carry per-draw overrides are left to the original method: applying them
	/// needs the property arena and the resolver, and there are few enough of them that taking
	/// the slow path costs nothing. Commands with a diagnostic prefix are also left alone, because
	/// the original method is what produces the rejection reason.
	/// </remarks>
	/// <seealso cref="MapDrawItemCache.TryGetFused"/>
	/// <seealso cref="YaOptSettings.OptMapDrawItemFastPath"/>
	[ManualPatch]
	internal static class Waylith_DrawItemFactory_FastPath
	{
		private delegate FinalDrawItem RentDelegate(Matrix4x4 matrix, byte passId,
			MeshDrawGeometry meshDraw, MaterialBinding binding, bool hasOverride,
			in MaterialUniformBytes overrideUniforms,
			in MaterialTextureResourceSet<Texture> overrideResources, int queueOrder, int renderQueue,
			InstancedDrawInfo instancing, int layer, ushort hostOrder, InstanceStorageBinding[] storage);

		private static RentDelegate _rent;

		static void Patch(Harmony harmony)
		{
			if (!YaOptGlobal.Settings.OptMapDrawItemFastPath.Enabled)
				return;

			var factoryType = AccessTools.TypeByName("Waylith.Rendering.DrawItemFactory");
			var tryMake = factoryType == null ? null : AccessTools.Method(factoryType, "TryMake");
			if (tryMake == null || !ResolveRent())
			{
				YaOptMod.Warning("Draw item fast path could not resolve its targets; skipped.");
				return;
			}

			try
			{
				harmony.Patch(tryMake,
					prefix: new HarmonyMethod(typeof(Waylith_DrawItemFactory_FastPath),
						nameof(TryMakePrefix)),
					postfix: new HarmonyMethod(typeof(Waylith_DrawItemFactory_FastPath),
						nameof(TryMakePostfix)));
				YaOptMod.Log("Draw item fast path installed.");
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("Draw item fast path installation failed: " + ex.Message);
			}
		}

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
		/// Returning false skips the original method entirely, so every parameter the original
		/// would have forwarded to <c>FinalDrawItem.Rent</c> has to be forwarded here. Anything
		/// this method is not completely sure about returns true instead.
		/// </summary>
		private static bool TryMakePrefix(ref MeshDrawCommand command, DrawPropertyArena propertyArena,
			string globalKeywordKey, int queueOrder, string diagnosticPrefix, ushort hostOrder,
			ref FinalDrawItem __result)
		{
			// The diagnostic path exists to report why a command was rejected; only the original
			// method produces that reason.
			if (diagnosticPrefix != null)
				return true;

			// Override commands need the property arena and differ from the cached binding.
			if (!command.PropertyRange.IsEmpty)
				return true;

			if (!MapDrawItemCache.TryGetFused(in command, globalKeywordKey, queueOrder,
					out var geometry, out var binding, out var cachedQueue))
				return true;

			var renderQueue = command.RenderQueueOverride > 0
				? command.RenderQueueOverride
				: cachedQueue;

			__result = _rent(command.Matrix, command.PassId, geometry, binding, false, default,
				default, queueOrder, renderQueue, command.Instancing, command.Layer, hostOrder,
				command.Storage);
			return false;
		}

		/// <summary>
		/// Runs only when the original method actually executed. The finished draw item carries
		/// the engine's own geometry and binding, so the fused slot is filled with values that
		/// were never re-derived here.
		/// </summary>
		private static void TryMakePostfix(ref MeshDrawCommand command, string globalKeywordKey,
			int queueOrder, FinalDrawItem __result, bool __runOriginal)
		{
			if (!__runOriginal || __result == null)
				return;
			MapDrawItemCache.StoreFused(in command, globalKeywordKey, queueOrder, __result.Mesh,
				__result.Binding);
		}
	}
}
