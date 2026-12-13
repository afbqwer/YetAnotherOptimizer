using HarmonyLib;
using RimWorldWaylith.Imgui;
using RimWorldWaylith.Rendering;
using UnityStubs.Rendering;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Closes and publishes <see cref="PortraitBakeBatcher"/>'s frame at the end of the frame's UI build.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Each bake is recorded into the frame's command buffer at the bake's own call, inside the UI build;
	/// what is left for this point is closing it and handing the single buffer to the render thread, which
	/// sends it with its own frame submit. That keeps the ordering that matters - the bake reaches the queue
	/// before anything samples those textures - while turning the whole frame's bakes into one submission.
	/// </para>
	/// <para>
	/// This patch is installed whether or not the option is on, and is the only point that closes a frame.
	/// That keeps a buffer recorded before the option was switched off from being left open: it is closed
	/// and sent here like any other, instead of holding its slot and its render textures stale.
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
