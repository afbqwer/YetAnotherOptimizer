using HarmonyLib;
using RimWorldWaylith.Rendering;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Settle the batcher's outstanding submissions before the baker's destroying entry points free what
	/// they may still reference.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The batcher submits once per frame into a two-slot ring and does not wait for it, so a submission
	/// the frame before can still be on the queue when the vanilla paths run, and the frame being recorded
	/// can still be unpublished. <c>WaitInFlight</c> closes and sends whatever is still unpublished before it
	/// waits, so a caller that destroys something a recorded pass refers to destroys it after the GPU has run
	/// that pass. Only two entry points break an assumption that held while every bake waited for its own
	/// fence:
	/// </para>
	/// <list type="bullet">
	/// <item><c>ReleaseTarget</c> destroys the target's framebuffer and releases its depth buffer on the
	/// spot; the portrait cache calls it whenever an entry is evicted, and the outstanding submission
	/// may still be inside the pass that draws into them.</item>
	/// <item><c>TryReadPixels</c> copies a target back on the render thread. Queue order would already
	/// cover it, but waiting here makes the readback see the finished bake rather than depend on that
	/// ordering - it is also the one entry point that runs off the main thread.</item>
	/// </list>
	/// <para>
	/// The recording entry points, <c>RenderItems</c> and <c>RecordIntoTarget</c>, deliberately do not
	/// wait. They call <c>BeginFrame</c>, which resets the encoder state of
	/// <c>RenderContext.SubmissionFrameIndex</c> - the slot for the frame being recorded, which the engine
	/// keeps separate for at least two frames in flight and which our submission from the frame before
	/// therefore does not occupy. Waiting there as well would put the main thread behind a submission
	/// that is one frame old, which is precisely the mid-frame stall the batching is meant to remove.
	/// </para>
	/// <para>
	/// Both are installed whether or not the option is on: with nothing in flight they are a field
	/// test, and a submission can be in flight after the option was switched off between patch passes.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptPortraitBakeBatching"/>
	/// <seealso cref="Helpers.PortraitBakeBatcher"/>
	/// <seealso cref="Patches.RimWorldWaylith_CameraTextureBaker_Render"/>
	[HarmonyPatch(typeof(CameraTextureBaker), nameof(CameraTextureBaker.ReleaseTarget))]
	internal static class RimWorldWaylith_CameraTextureBaker_ReleaseTarget
	{
		static void Prefix()
		{
			PortraitBakeBatcher.WaitInFlight();
		}
	}

	/// <seealso cref="RimWorldWaylith_CameraTextureBaker_ReleaseTarget"/>
	[HarmonyPatch(typeof(CameraTextureBaker), nameof(CameraTextureBaker.TryReadPixels))]
	internal static class RimWorldWaylith_CameraTextureBaker_TryReadPixels
	{
		static void Prefix()
		{
			PortraitBakeBatcher.WaitInFlight();
		}
	}
}
