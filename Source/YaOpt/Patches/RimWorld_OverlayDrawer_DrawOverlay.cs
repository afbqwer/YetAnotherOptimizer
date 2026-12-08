using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Skips the per-thing overlay draw for things outside the camera's visible rect.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>OverlayDrawer.DrawAllOverlays</c> starts by walking every handle and calling
	/// <c>DrawOverlay</c>, which is the only way an overlay enters <c>overlaysToDraw</c>; the second
	/// loop then iterates that dictionary and submits the draws. Filtering here therefore shrinks both
	/// the dictionary churn and the submitted batches down to what the screen can show, without
	/// touching the handle bookkeeping.
	/// </para>
	/// <para>
	/// The rect, the zoom limit and the handle-count floor live in <see cref="OverlayCull"/> and are
	/// decided once per frame by the <c>DrawAllOverlays</c> prefix. Overlays with a type of
	/// <c>None</c> are passed through so vanilla's own early return stays in charge of them.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptOverlayCull"/>
	/// <seealso cref="RimWorld_OverlayDrawer_DrawAllOverlays"/>
	[HarmonyPatch(typeof(OverlayDrawer), nameof(OverlayDrawer.DrawOverlay))]
	internal static class RimWorld_OverlayDrawer_DrawOverlay
	{
		private static bool _warnedConflict;

		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || !settings.OptOverlayCull.Enabled)
				return false;

			var target = AccessTools.Method(typeof(OverlayDrawer), nameof(OverlayDrawer.DrawOverlay));
			if (target == null)
				return false;

			var conflicts = new List<string>(1);
			PatchConflictGuard.CollectForeignSkippedByPrefix(target, Priority.Normal, conflicts);
			if (conflicts.Count != 0)
			{
				if (!_warnedConflict)
				{
					_warnedConflict = true;
					YaOptMod.Warning("Overlay culling declined, a foreign patch would be skipped by it: " +
						string.Join("; ", conflicts));
				}
				return false;
			}

			OverlayCull.Reset();
			return true;
		}

		static bool Prefix(Thing t, OverlayTypes overlayType)
		{
			if (overlayType == OverlayTypes.None)
				return true;
			return OverlayCull.InView(t);
		}
	}
}
