using System.Collections.Generic;
using HarmonyLib;
using RimWorldWaylith.Rendering;
using Waylith.Rendering;
using YaOpt.Helpers;
using Color = UnityEngine.Color;
using Rect = UnityEngine.Rect;
using RenderTexture = UnityEngine.RenderTexture;

namespace YaOpt.Patches
{
	/// <summary>
	/// Diverts the per-portrait bake into <see cref="PortraitBakeBatcher"/> so one frame's bakes share a
	/// single submit, and none of them wait for it.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The vanilla body resolves the draw commands, looks up the target resources and then records and
	/// submits one command buffer, blocking on a fence. All of that is reproduced by the batcher for the
	/// whole frame, so the prefix only has to hand the request over; returning false keeps the vanilla
	/// method out of the way. A false answer from <c>TryQueue</c> (disabled, disposed, no draw item
	/// maker, a full queue) runs the original method unchanged.
	/// </para>
	/// <para>
	/// The original body also flushes pending texture commands and mesh uploads before rendering. The
	/// batcher drains them when a draw command fails to resolve, which is the only case where their
	/// result changes what gets recorded.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptPortraitBakeBatching"/>
	/// <seealso cref="Helpers.PortraitBakeBatcher"/>
	/// <seealso cref="Patches.RimWorldWaylith_ImGuiHost_EndFrame"/>
	[HarmonyPatch(typeof(CameraTextureBaker), nameof(CameraTextureBaker.Render))]
	internal static class RimWorldWaylith_CameraTextureBaker_Render
	{
		static bool Prepare()
		{
			if (!YaOptGlobal.Settings.OptPortraitBakeBatching.Enabled)
				return false;

			var method = AccessTools.Method(typeof(CameraTextureBaker), nameof(CameraTextureBaker.Render),
				new[]
				{
					typeof(RenderTexture), typeof(IReadOnlyList<MeshDrawCommand>), typeof(CameraView),
					typeof(Rect), typeof(Color?)
				});
			if (method == null)
			{
				YaOptMod.Warning("CameraTextureBaker.Render no longer matches the expected signature; " +
					"portrait bake batching stays off.");
				return false;
			}
			return true;
		}

		static bool Prefix(CameraTextureBaker __instance, RenderTexture target,
			IReadOnlyList<MeshDrawCommand> commands, CameraView view, Rect viewportRect,
			Color? clearColor)
		{
			// No wait on the previous submission here. This body runs inside the UI build, where blocking
			// for the bake the frame before recorded puts the main thread behind the GPU on every frame
			// that dirties portraits. A fallback render records into the encoder state of this frame's
			// submission index, which is a different slot from the one our submission used.
			return !PortraitBakeBatcher.TryQueue(__instance, target, commands, view, viewportRect,
				clearColor);
		}
	}
}
