using System;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Tick-local cache for the celestial sun glow of a map.
	/// </summary>
	internal static class CelestialSunGlowCache
	{
		private static readonly ConditionalWeakTable<Map, Entry> Entries = new ConditionalWeakTable<Map, Entry>();

		static CelestialSunGlowCache()
		{
			UpdateCallbackHelper.RegisterClearCacheCallback(Clear);
		}

		internal static void Clear()
		{
			Entries.Clear();
		}

		internal static bool TryGet(Map map, int ticksAbs, out float value)
		{
			if (!Entries.TryGetValue(map, out var entry))
			{
				value = 0f;
				return false;
			}

			var snapshot = Interlocked.Read(ref entry.Snapshot);
			if (snapshot == long.MinValue || (int)(snapshot >> 32) != ticksAbs)
			{
				value = 0f;
				return false;
			}

			value = BitConverter.Int32BitsToSingle(unchecked((int)snapshot));
			return true;
		}

		internal static void Store(Map map, int ticksAbs, float value)
		{
			var entry = Entries.GetValue(map, static _ => new Entry());
			var snapshot = ((long)(uint)ticksAbs << 32) | (uint)BitConverter.SingleToInt32Bits(value);
			Interlocked.Exchange(ref entry.Snapshot, snapshot);
		}

		private sealed class Entry
		{
			/// <summary>Packs the absolute tick and float bits into one atomically replaced value.</summary>
			internal long Snapshot = long.MinValue;
		}
	}

	/// <summary>
	/// Caches <see cref="GenCelestial.CelestialSunGlow(Map, int)"/> for the same map and absolute tick.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The cache sits on the <c>(Map, int)</c> overload, below <c>GenCelestial.CurCelestialSunGlow(Map)</c>,
	/// instead of on <c>CurCelestialSunGlow</c> itself. <c>CurCelestialSunGlow</c> is the method other mods
	/// commonly postfix to adjust daylight: VEE's LongNight multiplies its result by the current eclipse
	/// stage's light multiplier. A prefix cache on <c>CurCelestialSunGlow</c> skips the original but every
	/// postfix still runs, so the cached value would already contain the multiplier and each replay would
	/// apply it again. Caching one level below lets every postfix on <c>CurCelestialSunGlow</c> run once per
	/// call over the cached value.
	/// </para>
	/// <para>
	/// Map identity and <paramref name="ticksAbs"/> fully key the result while the world grid is unchanged;
	/// a gravship's inactive map does not need a Tile guard.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptCelestialSunGlowCache"/>
	[HarmonyPatch(typeof(GenCelestial), nameof(GenCelestial.CelestialSunGlow), typeof(Map), typeof(int))]
	internal static class RimWorld_GenCelestial_CelestialSunGlow
	{
		private const string SkippedKey = "YaOpt.Setting.Option.CelestialSunGlowCache.Skipped";

		/// <summary>
		/// Mirrors a failed install into the settings row instead of leaving it looking active.
		/// </summary>
		private static void ReportSkip(string reason)
		{
			var option = YaOptGlobal.Settings?.OptCelestialSunGlowCache;
			if (option == null)
				return;

			var text = reason ?? string.Empty;
			if (option.RuntimeSkipReason == text)
				return;

			option.RuntimeSkipReason = text;
			YaOptGlobal.InvalidateMarkers();
		}

		static bool Prepare()
		{
			CelestialSunGlowCache.Clear();
			if (YaOptGlobal.Settings.OptCelestialSunGlowCache.Enabled != true)
			{
				ReportSkip(string.Empty);
				return false;
			}

			if (AccessTools.Method(typeof(GenCelestial), nameof(GenCelestial.CelestialSunGlow),
				new[] { typeof(Map), typeof(int) }) == null)
			{
				YaOptMod.Warning("Celestial sun glow cache: GenCelestial.CelestialSunGlow(Map, int) no longer " +
					"has the expected signature; the option is inactive.");
				ReportSkip(SkippedKey.Translate().ToString());
				return false;
			}

			ReportSkip(string.Empty);
			return true;
		}

		static bool Prefix(Map map, int ticksAbs, ref float __result)
		{
			return map == null || !CelestialSunGlowCache.TryGet(map, ticksAbs, out __result);
		}

		static void Postfix(Map map, int ticksAbs, float __result, bool __runOriginal)
		{
			if (!__runOriginal || map == null)
				return;
			CelestialSunGlowCache.Store(map, ticksAbs, __result);
		}
	}
}