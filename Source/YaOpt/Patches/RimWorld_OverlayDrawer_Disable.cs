using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Stops <c>OverlayDrawer.Disable</c> from creating an overlay handle just to remove nothing.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>Enable</c> and <c>Disable</c> both route through <c>GetOverlaysHandle</c>, which adds an entry
	/// on first use. Every forbiddable item calls <c>Disable</c> from its post-spawn setup before it has
	/// ever enabled anything, so a large stockpile leaves one empty handle entry per item. The overlay
	/// pass walks those entries every frame and runs <c>Fogged</c> on each of them before the empty
	/// overlay type makes it return.
	/// </para>
	/// <para>
	/// <c>ThingOverlaysHandle.Disable</c> already returns immediately when the caller's handle is null,
	/// so skipping the lookup in that case produces the same observable result with no entry created.
	/// A caller that does hold a handle is untouched.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptOverlayEmptyHandle"/>
	[HarmonyPatch(typeof(OverlayDrawer), nameof(OverlayDrawer.Disable))]
	internal static class RimWorld_OverlayDrawer_Disable
	{
		private static bool _warnedConflict;

		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || !settings.OptOverlayEmptyHandle.Enabled)
				return false;

			var target = AccessTools.Method(typeof(OverlayDrawer), nameof(OverlayDrawer.Disable));
			if (target == null)
				return false;

			var conflicts = new List<string>(1);
			PatchConflictGuard.CollectForeignSkippedByPrefix(target, Priority.Normal, conflicts);
			if (conflicts.Count != 0)
			{
				if (!_warnedConflict)
				{
					_warnedConflict = true;
					YaOptMod.Warning("Overlay handle cleanup declined, a foreign patch would be skipped by it: " +
						string.Join("; ", conflicts));
				}
				return false;
			}
			return true;
		}

		static bool Prefix(ref OverlayHandle? handle)
		{
			return handle.HasValue;
		}
	}
}
