using System.Reflection;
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
	/// that pass. Three entry points break an assumption that held while every bake waited for its own
	/// fence:
	/// </para>
	/// <list type="bullet">
	/// <item><c>ReleaseTarget</c> and <c>DestroyTarget</c> destroy the target's framebuffer and release its
	/// depth buffer on the spot; the portrait cache calls the former whenever an entry is evicted, and a
	/// resized or reallocated render texture reaches the latter from <c>GetOrCreateTarget</c>. An
	/// outstanding submission may still be inside the pass that draws into them.</item>
	/// <item><c>TryReadPixels</c> copies a target back on the render thread. Queue order would already
	/// cover it, but waiting here makes the readback see the finished bake rather than depend on that
	/// ordering - it is also the one entry point that runs off the main thread.</item>
	/// </list>
	/// <para>
	/// The recording entry points, <c>RenderItems</c> and <c>RecordIntoTarget</c>, deliberately do not
	/// wait: the batch records with its own <c>MeshBatchRenderer</c>, whose encoder frame states are not
	/// shared with the baker's renderer, so beginning a vanilla frame cannot reset what a pending or
	/// in-flight batched buffer points into. Waiting there as well would put the main thread behind a
	/// submission that is one frame old, which is precisely the mid-frame stall the batching is meant to
	/// remove.
	/// </para>
	/// <para>
	/// All three are installed whether or not the option is on: with nothing in flight they are a field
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

	/// <summary>
	/// Covers the rebuild path in <c>GetOrCreateTarget</c>, which frees the old framebuffer and depth buffer
	/// directly without going through <c>ReleaseTarget</c>.
	/// </summary>
	/// <seealso cref="RimWorldWaylith_CameraTextureBaker_ReleaseTarget"/>
	[HarmonyPatch]
	internal static class RimWorldWaylith_CameraTextureBaker_DestroyTarget
	{
		static MethodBase TargetMethod()
		{
			return AccessTools.Method(typeof(CameraTextureBaker), "DestroyTarget");
		}

		static bool Prepare()
		{
			// The install probe checks the same member and refuses the option when it is gone, so a missing
			// target here only leaves this safety net uninstalled while batching is off.
			return TargetMethod() != null;
		}

		static void Prefix()
		{
			PortraitBakeBatcher.WaitInFlight();
		}
	}
}
