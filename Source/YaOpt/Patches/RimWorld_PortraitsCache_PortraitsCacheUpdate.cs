using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Stops the per-frame portrait animation invalidation while the simulation is paused.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>PortraitsCacheUpdate</c> runs from <c>Root.Update</c> without looking at the pause state, and
	/// its animation pass re-dirties every cached portrait whose pawn reports
	/// <c>DamageFlasher.FlashingNowOrRecently</c>. That flag is computed from <c>TicksGame</c>
	/// (<c>lastDamageTick + 16 - TicksGame &gt;= -1</c>), which does not advance while paused, so a pawn
	/// damaged in the last seventeen ticks stays "recently damaged" forever and its portrait is rendered
	/// again on every frame of the pause — one full camera render per pawn per frame, with the flash
	/// never ending.
	/// </para>
	/// <para>
	/// With the refresh interval at 0 the animation pass is skipped entirely while paused. A non-zero
	/// interval lets it run at that cadence so a freshly hurt pawn still flashes, just slowly. Render
	/// texture eviction is not dropped along with it: it is re-run once per second, which bounds the
	/// memory that a long pause can hold without paying the whole pawn walk every frame.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptPortraitPauseGuard"/>
	[HarmonyPatch(typeof(PortraitsCache), nameof(PortraitsCache.PortraitsCacheUpdate))]
	internal static class RimWorld_PortraitsCache_PortraitsCacheUpdate
	{
		private const float EvictInterval = 1f;

		private static bool _warnedConflict;

		private static float _lastAnimatedRefresh;

		private static float _nextEvict;

		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || !settings.OptPortraitPauseGuard.Enabled)
				return false;

			var target = AccessTools.Method(typeof(PortraitsCache), nameof(PortraitsCache.PortraitsCacheUpdate));
			if (target == null)
				return false;

			var conflicts = new List<string>(1);
			PatchConflictGuard.CollectForeignSkippedByPrefix(target, Priority.Normal, conflicts);
			if (conflicts.Count != 0)
			{
				if (!_warnedConflict)
				{
					_warnedConflict = true;
					YaOptMod.Warning("Portrait pause guard declined, a foreign patch would be skipped by it: " +
						string.Join("; ", conflicts));
				}
				return false;
			}
			return true;
		}

		static bool Prefix()
		{
			if (Current.ProgramState != ProgramState.Playing)
				return true;

			var tickManager = Find.TickManager;
			if (tickManager == null || !tickManager.Paused)
				return true;

			var now = Time.realtimeSinceStartup;
			var intervalMs = YaOptGlobal.Settings?.PortraitPauseRefreshMs ?? 0;
			if (intervalMs > 0 && now - _lastAnimatedRefresh >= intervalMs / 1000f)
			{
				_lastAnimatedRefresh = now;
				_nextEvict = now + EvictInterval;
				return true;
			}

			if (now >= _nextEvict)
			{
				_nextEvict = now + EvictInterval;
				PortraitsCache.RemoveExpiredCachedPortraits();
			}
			return false;
		}
	}
}
