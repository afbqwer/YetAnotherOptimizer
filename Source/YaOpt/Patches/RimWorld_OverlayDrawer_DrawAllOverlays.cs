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
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptOverlayCull"/>
	/// <seealso cref="OverlayCull"/>
	[HarmonyPatch(typeof(OverlayDrawer), nameof(OverlayDrawer.DrawAllOverlays))]
	internal static class RimWorld_OverlayDrawer_DrawAllOverlays
	{
		private static bool _warnedConflict;

		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || !settings.OptOverlayCull.Enabled)
				return false;

			var target = AccessTools.Method(typeof(OverlayDrawer), nameof(OverlayDrawer.DrawAllOverlays));
			if (target == null)
				return false;

			var conflicts = new List<string>(1);
			PatchConflictGuard.CollectForeignSkippedByPrefix(target, Priority.Normal, conflicts);
			if (conflicts.Count != 0)
			{
				if (!_warnedConflict)
				{
					_warnedConflict = true;
					YaOptMod.Warning("Overlay zoom limit declined, a foreign patch would be skipped by it: " +
						string.Join("; ", conflicts));
				}
				return false;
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
