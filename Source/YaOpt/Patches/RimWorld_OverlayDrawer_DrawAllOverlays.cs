using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Skips the whole overlay pass while the camera is zoomed out past the configured limit.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The gate has to run before the per-thing test, not instead of it: at the furthest zoom levels the
	/// visible rect covers the whole map, so culling finds nothing to remove and the per-thing
	/// comparison would be pure overhead on every handle. Skipping the frame also skips the handle walk
	/// and its per-thing <c>Fogged</c> call, which is the part that does not shrink with the view.
	/// </para>
	/// <para>
	/// <c>overlaysToDraw</c> is cleared here before returning, because vanilla only clears it inside the
	/// body being skipped; a mod that calls <c>DrawOverlay</c> directly would otherwise leave entries
	/// behind for as long as the camera stays zoomed out.
	/// </para>
	/// <para>
	/// Skipping the body also skips whatever another mod inserted into it, which is why the same check
	/// that guards the caching patches would decline this one. It is accepted here because the body only
	/// draws: the state it touches is <c>overlaysToDraw</c>, <c>curOffset</c> and <c>drawBatch</c>, all
	/// per-frame scratch that the next frame rebuilds from the handles. A transpiler's edit is drawing
	/// code inside the loop being skipped - at the configured zoom that drawing is exactly what this
	/// option exists to drop. A foreign prefix that would have changed arguments or short-circuited the
	/// body is dropped with it for the same reason. The one case this cannot cover is a mod injecting
	/// game-state work into this method; it would miss that work while zoomed out, and that is called
	/// out in the option's compatibility note rather than guarded at runtime.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptOverlayCull"/>
	/// <seealso cref="OverlayCull"/>
	[HarmonyPatch(typeof(OverlayDrawer), nameof(OverlayDrawer.DrawAllOverlays))]
	internal static class RimWorld_OverlayDrawer_DrawAllOverlays
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			if (!settings.OptOverlayCull.Enabled)
				return false;

			var target = AccessTools.Method(typeof(OverlayDrawer), nameof(OverlayDrawer.DrawAllOverlays));
			if (target != null)
			{
				// Not a conflict: reported at debug level only, so a log can still answer "why did the
				// pipe overlay stop drawing when I zoomed out" without turning a rendering trade-off
				// into a startup warning.
				var skipped = new List<string>(1);
				PatchConflictGuard.CollectForeignSkippedByPrefix(target, Priority.Normal, skipped);
				if (skipped.Count != 0)
				{
					YaOptMod.Debug("Overlay zoom limit will skip foreign work while zoomed out: " +
						string.Join("; ", skipped));
				}
			}

			OverlayCull.Reset();
			return true;
		}

		static bool Prefix(OverlayDrawer __instance)
		{
			OverlayCull.BeginFrame(__instance.overlayHandles.Count);
			if (!OverlayCull.SkipFrame)
				return true;

			__instance.overlaysToDraw.Clear();
			return false;
		}
	}
}
