namespace YaOpt.Settings
{
	/// <summary>
	/// Shipped defaults for the numeric and boolean sub-settings that a few option rows draw under
	/// their checkbox, plus the reset that puts a whole group back to them.
	/// </summary>
	/// <remarks>
	/// Each value used to exist twice: once as the backing field's initializer and once as the
	/// default argument of its <c>Scribe_Values.Look</c> call. "Reset to defaults" had nothing
	/// authoritative to read, and a third copy in the reset path would have been the one most
	/// likely to drift. All three now point at the constants below, and every group's
	/// <c>Reset</c> is what <see cref="OptimizationOption.FuncReset"/> runs.
	///
	/// The groups are named after the option that owns them, so a constant reads as the option
	/// name minus its <c>Opt</c> prefix.
	/// </remarks>
	internal static class SettingDefaults
	{
		/// <summary>
		/// <see cref="YaOptSettings.OptMapMeshUpdateThrottle"/>.
		/// </summary>
		internal static class MapMeshUpdateThrottle
		{
			internal const int Interval = 300;

			internal static void Reset(YaOptSettings settings)
			{
				settings.MapMeshUpdateInterval = Interval;
			}
		}

		/// <summary>
		/// <see cref="YaOptSettings.OptOverlayCull"/>. The limit is the furthest zoom level: overlays are
		/// drawn at every level except the one where a cell is smaller than a few pixels.
		/// </summary>
		internal static class OverlayCull
		{
			internal const int ZoomLimit = 1;

			internal static void Reset(YaOptSettings settings)
			{
				settings.OverlayZoomLimit = ZoomLimit;
			}
		}

		/// <summary>
		/// <see cref="YaOptSettings.OptPortraitPauseGuard"/>. Zero freezes portrait animation while
		/// paused, which is what a paused game shows anyway.
		/// </summary>
		internal static class PortraitPauseGuard
		{
			internal const int RefreshMs = 0;

			internal static void Reset(YaOptSettings settings)
			{
				settings.PortraitPauseRefreshMs = RefreshMs;
			}
		}

		/// <summary>
		/// <see cref="YaOptSettings.OptIdleThrottle"/>. The two dynamic switches pick a range
		/// from the colonist count; with them off the minimum of each range is used.
		/// </summary>
		internal static class IdleThrottle
		{
			internal const bool GetUpDynamic = true;
			internal const int GetUpIntervalMin = 211;
			internal const int GetUpIntervalMax = 600;
			internal const int GetUpPeopleMin = 3;
			internal const int GetUpPeopleMax = 15;

			internal const bool StopWanderDynamic = true;
			internal const int StopWanderIntervalMin = 125;
			internal const int StopWanderIntervalMax = 360;
			internal const int StopWanderPeopleMin = 3;
			internal const int StopWanderPeopleMax = 10;

			internal static void Reset(YaOptSettings settings)
			{
				settings.IdleThrottleGetUpDynamic = GetUpDynamic;
				settings.IdleThrottleGetUpIntervalMin = GetUpIntervalMin;
				settings.IdleThrottleGetUpIntervalMax = GetUpIntervalMax;
				settings.IdleThrottleGetUpPeopleMin = GetUpPeopleMin;
				settings.IdleThrottleGetUpPeopleMax = GetUpPeopleMax;
				settings.IdleThrottleStopWanderDynamic = StopWanderDynamic;
				settings.IdleThrottleStopWanderIntervalMin = StopWanderIntervalMin;
				settings.IdleThrottleStopWanderIntervalMax = StopWanderIntervalMax;
				settings.IdleThrottleStopWanderPeopleMin = StopWanderPeopleMin;
				settings.IdleThrottleStopWanderPeopleMax = StopWanderPeopleMax;
			}
		}

		/// <summary>
		/// <see cref="YaOptSettings.OptGrowerScanThrottle"/>.
		/// </summary>
		internal static class GrowerScanThrottle
		{
			internal const int SowTicks = 300;

			internal static void Reset(YaOptSettings settings)
			{
				settings.GrowerSowThrottleTicks = SowTicks;
			}
		}

		/// <summary>
		/// <see cref="YaOptSettings.OptFightTargetReuse"/>.
		/// </summary>
		internal static class FightTargetReuse
		{
			internal const int Ticks = 60;

			internal static void Reset(YaOptSettings settings)
			{
				settings.FightTargetReuseTicks = Ticks;
			}
		}
	}
}
