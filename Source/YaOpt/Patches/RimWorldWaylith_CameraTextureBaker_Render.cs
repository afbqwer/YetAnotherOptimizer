using System.Collections.Generic;
using HarmonyLib;
using RimWorldWaylith.Rendering;
using Verse;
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
	/// The vanilla body resolves the draw commands, looks up the target resources, records its pass and then
	/// submits one command buffer, blocking on a fence. The batcher reproduces all of that except the wait:
	/// the pass is recorded here, at the bake's own call, into the frame's single command buffer, and only
	/// the submit is deferred to the end of the frame. Returning false keeps the vanilla method out of the
	/// way; a false answer from <c>TryQueue</c> (disabled, disposed, no draw item maker, an empty resolve,
	/// a failed record, a worker thread) runs the original method unchanged.
	/// </para>
	/// <para>
	/// The original body also flushes pending texture commands and mesh uploads before resolving. The batcher
	/// drains them when the frame opens and again when a draw command fails to resolve, which is the only case
	/// where their result changes what gets recorded.
	/// </para>
	/// <para>
	/// This prefix skips a whole engine method, so it is only as correct as the batcher's copy of it.
	/// Re-read the vanilla body on every engine update: the argument handling, the target lookup, the
	/// begin/end of the render pass, the clear path and the submit are all mirrored, and none of those
	/// mirrors fails to compile when the original changes shape. The reader-facing consequence of that
	/// risk belongs in the batcher's own remarks; the maintenance note lives there so the two cannot
	/// drift apart.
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
			// A refusal recorded by an earlier install pass describes a state this pass is about to decide
			// again; the note it left behind is rewritten after the pass, not here.
			PortraitBakeBatcher.ForgetInstallRefusal();

			var option = YaOptGlobal.Settings.OptPortraitBakeBatching;
			if (!option.Enabled)
			{
				// The private renderer is created only by the batch. If this pass leaves the batch
				// uninstalled after it ran in an earlier pass, release its GPU resources now instead of
				// keeping them until the baker is disposed at shutdown.
				PortraitBakeBatcher.Release();
				return false;
			}

			// The duplicate table owns the decision, but its answer only takes effect on the next launch:
			// the other side's switch stays on until the restart, so installing here would put the two
			// back on the same render target immediately after the player picked ours in the main menu.
			// The criterion is their setting field, not their Attached flag - that flag is only set once
			// their own install has run, and their install runs from a static constructor whose order
			// against ours is not fixed, so the flag can still be false while the deferral is coming.
			// This is an install gate, not a second way to switch the option off - the option, the conflict
			// default and the saved answer are untouched, and the reason below is the ordinary runtime-skip
			// channel.
			if (PatchConflictDetector.PortraitBakeDeferralInForce)
			{
				// The settings page writes the note from DuplicateResolver.RefreshRuntimeSkipReasons: the
				// install pass clears every runtime skip reason right after it runs, so setting one here
				// would only be wiped again.
				YaOptMod.Log("portrait bake batching deferred to the next launch: " + GppToggle.GppModName
					+ "'s bake-wait deferral is still switched on for this session");
				PortraitBakeBatcher.Release();
				return false;
			}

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
				PortraitBakeBatcher.Release();
				return false;
			}

			// One frame is begun for a whole flush, so each bake has to clear the per-frame caches the engine
			// would have cleared by beginning its own frame. Those are private engine members, and a partial
			// set is not a state the batch can record in: a bake that kept one of them would render with the
			// previous bake's descriptor set or image view. Refuse the whole option instead of baking with
			// half the isolation.
			if (!PortraitBakeBatcher.BindFrameIsolation())
			{
				PortraitBakeBatcher.RefuseInstall("portrait bake batching needs per-bake frame-state isolation, " +
					"but these engine members did not resolve: " + PortraitBakeBatcher.FrameIsolationMissing);
				PortraitBakeBatcher.Release();
				return false;
			}

			return true;
		}

		// Low priority so a foreign prefix gets the first say; the batcher renders the bake itself, so a skip
		// here also drops the body, its transpilers and its postfixes, which PatchConflictDetector reports.
		[HarmonyPriority(Priority.Low)]
		static bool Prefix(CameraTextureBaker __instance, RenderTexture target,
			IReadOnlyList<MeshDrawCommand> commands, CameraView view, Rect viewportRect,
			Color? clearColor)
		{
			// No wait on the previous submission here. This body runs inside the UI build, where blocking
			// for the bake the frame before recorded puts the main thread behind the GPU on every frame
			// that dirties portraits. The fallback records with the baker's own renderer, whose encoder
			// frame state is separate from the batcher's renderer, so its BeginFrame cannot reset the
			// frame state a pending or in-flight batched buffer points into.
			if (PortraitBakeBatcher.TryQueue(__instance, target, commands, view, viewportRect, clearColor))
				return false;

			// The vanilla body runs: it drains the mesh upload queue itself before recording, so the mesh
			// upload deferral must submit on the spot for those batches rather than after this frame's
			// present. Cleared in the postfix below, which Harmony runs because this body ran.
			PortraitBakeBatcher.BeginVanillaBake();
			return true;
		}

		static void Postfix()
		{
			PortraitBakeBatcher.EndVanillaBake();
		}
	}
}
