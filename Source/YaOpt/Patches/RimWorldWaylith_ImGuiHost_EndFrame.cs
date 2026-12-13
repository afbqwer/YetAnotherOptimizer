using HarmonyLib;
using RimWorldWaylith.Imgui;
using RimWorldWaylith.Rendering;
using UnityStubs.Rendering;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Drains <see cref="PortraitBakeBatcher"/> at the end of the frame's UI build.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Portrait reads happen while the UI is being built, and the frame's own command buffer is recorded
	/// afterwards on the render thread. Flushing here therefore keeps the ordering that matters - the
	/// bake reaches the queue before anything samples those textures - while turning the whole frame's
	/// bakes into one command buffer, published for the render thread to send with its own frame submit.
	/// </para>
	/// <para>
	/// This patch is installed whether or not the option is on, and is the only drain point. That keeps
	/// a batch queued before the option was switched off from being stranded: it is baked here like any
	/// other, instead of leaving its render texture stale and its rented draw items unfreed.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptPortraitBakeBatching"/>
	/// <seealso cref="Helpers.PortraitBakeBatcher"/>
	/// <seealso cref="Patches.Waylith_GraphicsDevice_SubmitGraphicsAndPresent"/>
	[HarmonyPatch(typeof(ImGuiHost), nameof(ImGuiHost.EndFrame))]
	internal static class RimWorldWaylith_ImGuiHost_EndFrame
	{
		static void Postfix()
		{
			PortraitBakeBatcher.Flush(CameraTextureRenderer.Current as CameraTextureBaker);
		}
	}
}
