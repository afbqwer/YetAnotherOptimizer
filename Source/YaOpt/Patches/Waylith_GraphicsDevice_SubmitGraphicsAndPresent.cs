using System;
using System.Reflection;
using Brutal.VulkanApi;
using HarmonyLib;
using Waylith.Graphics;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Sends the batched portrait bakes on the render thread, just before the frame's own submit and
	/// present.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>SubmitGraphicsAndPresent</c> holds the graphics queue mutex across <c>vkQueuePresentKHR</c>, and
	/// the present is paced to the display. Any <c>SubmitGraphics</c> raised from another thread in that
	/// window waits for the present to finish - measured here at 13 to 15 ms per frame, which is the whole
	/// frame budget - and the batcher would pay it every frame that dirties portraits, inside the UI build
	/// where the profiler reports it as <c>ImGuiRenderFeature</c>.
	/// </para>
	/// <para>
	/// This prefix runs on the render thread, before that same method takes the mutex, so the submit finds
	/// the queue free by construction: the thread that presents is the thread that submits. The bake still
	/// reaches the queue before the frame's command buffer, which is what the UI samples, and the batcher
	/// falls back to submitting on the spot if the render thread never gets here.
	/// </para>
	/// <para>
	/// The mesh upload copies no longer have a prefix on this method - they are submitted inline by
	/// <c>MeshUploader</c> again, on the main thread, in the order the draw loop asks for them - so the only
	/// thing ordered here is the bake submit itself.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptPortraitBakeBatching"/>
	/// <seealso cref="Helpers.PortraitBakeBatcher"/>
	[HarmonyPatch]
	internal static class Waylith_GraphicsDevice_SubmitGraphicsAndPresent
	{
		static MethodBase TargetMethod()
		{
			return AccessTools.Method(typeof(GraphicsDevice), "SubmitGraphicsAndPresent", new[]
			{
				typeof(Span<VkSemaphore>), typeof(Span<VkPipelineStageFlags>),
				typeof(Span<CommandBuffer>), typeof(Span<VkSemaphore>), typeof(VkFence),
				typeof(Func<VkResult>), typeof(string), typeof(string)
			});
		}

		/// <summary>
		/// Answers false when the batched bake submit is not wanted, true when the patch is in.
		/// </summary>
		static bool Prepare()
		{
			if (!YaOptGlobal.Settings.OptPortraitBakeBatching.Enabled)
				return false;

			if (TargetMethod() != null)
				return true;

			YaOptMod.Warning("GraphicsDevice.SubmitGraphicsAndPresent no longer matches the expected " +
				"signature; the batched portrait submit stays on the main thread.");
			return false;
		}

		// The bake submit is the only prefix left on this method: mesh upload copies are submitted inline by
		// MeshUploader again, so nothing has to be ordered ahead of it here.
		[HarmonyPriority(Priority.Normal)]
		static void Prefix()
		{
			PortraitBakeBatcher.SubmitPending();
		}
	}
}
