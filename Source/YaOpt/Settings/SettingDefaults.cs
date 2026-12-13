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
		/// <see cref="YaOptSettings.OptOverlayCull"/>. The limit is a cell width in screen pixels; below it
		/// the overlay icons overlap into an unreadable block. The default of ten is, at 1080p, just short
		/// of the end of the vanilla zoom range.
		/// </summary>
		internal static class OverlayCull
		{
			internal const int MinPixelLimit = 6;

			internal const int PixelLimit = 10;

			internal const int MaxPixelLimit = 20;

			internal static void Reset(YaOptSettings settings)
			{
				settings.OverlayPixelLimit = PixelLimit;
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
		/// <see cref="YaOptSettings.OptTaleCullWatermark"/>. The batch is how many extra unused-volatile
		/// tales may sit above the vanilla 350 cap before the next batch cull; 50 keeps the overshoot
		/// small while the scan cadence drops to one per batch.
		/// </summary>
		internal static class TaleCullWatermark
		{
			internal const int MinBatch = 1;

			internal const int Batch = 50;

			internal const int MaxBatch = 200;

			internal static void Reset(YaOptSettings settings)
			{
				settings.OptTaleCullWatermarkBatch = Batch;
			}
		}

		/// <summary>
		/// <see cref="YaOptSettings.OptPortraitRebuildThrottle"/>. Zero, i.e. off, because
		/// <see cref="YaOptSettings.OptPortraitBakeBatching"/> is on by default: a batched bake no longer
		/// blocks the main thread on the GPU, so the window only delays faces and damage flashes instead of
		/// saving frame time. A quarter of a second is still the value a player reaches for when batching is
		/// turned off by hand - the same order as the one-second portrait cache duration and well under the
		/// flash animation, so four renders per second still look immediate.
		/// </summary>
		internal static class PortraitRebuildThrottle
		{
			internal const int WindowMs = 0;

			internal const int MinWindowMs = 0;

			internal const int MaxWindowMs = 1000;

			internal static void Reset(YaOptSettings settings)
			{
				settings.PortraitRebuildWindowMs = WindowMs;
			}
		}

		/// <summary>
		/// <see cref="YaOptSettings.OptHediffPortraitSkip"/>. Conservative by default: only injuries, the
		/// class that produces nearly all of the notify traffic, are treated as cosmetic-neutral.
		/// </summary>
		internal static class HediffPortraitSkip
		{
			internal const bool Aggressive = false;

			internal static void Reset(YaOptSettings settings)
			{
				settings.HediffPortraitSkipAggressive = Aggressive;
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

		/// <summary>
		/// <see cref="YaOptSettings.OptSlowWorldObjectTick"/>. Sixty ticks is one second: a quarter of vanilla's
		/// firing rate, and the point where settlement restocks and quest timers still feel immediate. The floor
		/// is vanilla's own period, because a shorter one would only add work.
		/// </summary>
		internal static class SlowWorldObjectTick
		{
			internal const int Ticks = 60;

			internal const int MinTicks = 15;

			internal const int MaxTicks = 300;

			internal static void Reset(YaOptSettings settings)
			{
				settings.WorldObjectTickPeriod = Ticks;
			}
		}
	}
}
