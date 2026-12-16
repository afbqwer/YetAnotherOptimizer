using System.Collections.Generic;
using RimWorld;
using Verse;
using HarmonyLib;
using YaOpt.Defines;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Disables the celestial sun glow cache when another mod patches the method it replays.
	/// </summary>
	/// <remarks>
	/// The cache skips <c>GenCelestial.CelestialSunGlow(Map, int)</c> and replays the stored result, so any
	/// foreign patch on that method itself would run once while the value is produced and again on a replay
	/// (postfix) or be skipped on replays (prefix/transpiler). Postfixes on <c>CurCelestialSunGlow</c> sit
	/// above the cached method and remain compatible: they run on every call over the cached value, which is
	/// how VEE's LongNight multiplies its daylight by the eclipse stage's light multiplier.
	/// </remarks>
	internal static class LightingOptimizationCompat
	{
		internal static bool Refresh()
		{
			var target = AccessTools.Method(typeof(GenCelestial), nameof(GenCelestial.CelestialSunGlow),
				new[] { typeof(Map), typeof(int) });
			if (target == null)
				return false;

			var reasons = new List<string>();
			PatchConflictGuard.CollectForeignConflicts(target, includeAll: true, reasons);
			PatchConflictGuard.CollectForeignFinalizers(target, reasons);
			if (reasons.Count == 0)
				return false;

			CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptCelestialSunGlowCache), reasons);
			YaOptMod.Warning("OptCelestialSunGlowCache disabled by default: " + string.Join(", ", reasons));
			return true;
		}
	}
}