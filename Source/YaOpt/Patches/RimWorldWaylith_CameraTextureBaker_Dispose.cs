using HarmonyLib;
using RimWorldWaylith.Rendering;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Waits for the batcher's in-flight submissions before the baker destroys the command pool they
	/// were allocated from.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The vanilla path waits on a fence inside every <c>Render</c>, so it never has a submission in
	/// flight when it is disposed. The batcher defers that wait to the next flush, which means one can
	/// still be in flight at shutdown; this waits for it and hands back the fence and command buffer we
	/// allocated. <c>Dispose</c> itself goes on to an idle wait, so this is about our handles rather
	/// than about the GPU.
	/// </para>
	/// <para>
	/// This patch is installed whether or not the option is on, deliberately: the queue is drained by
	/// <c>ImGuiHost.EndFrame</c> regardless, so a submission can be in flight even if the option was
	/// switched off between patch passes.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptPortraitBakeBatching"/>
	/// <seealso cref="Helpers.PortraitBakeBatcher"/>
	[HarmonyPatch(typeof(CameraTextureBaker), nameof(CameraTextureBaker.Dispose))]
	internal static class RimWorldWaylith_CameraTextureBaker_Dispose
	{
		static void Prefix()
		{
			PortraitBakeBatcher.Release();
		}
	}
}
