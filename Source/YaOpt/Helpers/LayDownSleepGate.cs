using RimWorld;
using System.Runtime.CompilerServices;
#if YAOPT_AI_PROBE
using System.Diagnostics;
#endif
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// 10-tick hash-phase gate around the sleep/wake judgements that <c>Toils_LayDown.LayDown</c>'s
	/// tickAction evaluates every tick.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Off the pawn's phase tick both helpers answer <c>false</c> without calling into
	/// <see cref="RestUtility"/>. On the phase tick the original vanilla method runs unchanged, so the
	/// judgement can trail by at most <see cref="Interval"/> ticks. The phase derives from the pawn's
	/// own ID hash through <see cref="Thing.IsHashIntervalTick(int)"/>, so lying pawns spread across the
	/// tick window instead of checking together.
	/// </para>
	/// <para>
	/// The gate sits on the two RestUtility calls only: the surrounding <c>Job.forceSleep</c> branches
	/// in the toil are untouched, so a forced-sleep pawn still falls asleep immediately and a forced
	/// sleep still keeps the pawn from waking up.
	/// </para>
	/// </remarks>
	internal static class LayDownSleepGate
	{
		internal const int Interval = 10;

#if YAOPT_AI_PROBE
		internal static long ProbeWakeCalls;
		internal static long ProbeWakePassed;
		internal static long ProbeFallCalls;
		internal static long ProbeFallPassed;
		internal static long ProbeGuardTicks;

		internal static void ResetProbe()
		{
			ProbeWakeCalls = 0;
			ProbeWakePassed = 0;
			ProbeFallCalls = 0;
			ProbeFallPassed = 0;
			ProbeGuardTicks = 0;
		}
#endif

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		internal static bool ShouldWakeUp(Pawn pawn)
		{
#if YAOPT_AI_PROBE
			var start = Stopwatch.GetTimestamp();
			var due = pawn.IsHashIntervalTick(Interval);
			ProbeWakeCalls++;
			ProbeGuardTicks += Stopwatch.GetTimestamp() - start;
			if (!due)
				return false;
			ProbeWakePassed++;
			return RestUtility.ShouldWakeUp(pawn);
#else
			if (!pawn.IsHashIntervalTick(Interval))
				return false;
			return RestUtility.ShouldWakeUp(pawn);
#endif
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		internal static bool CanFallAsleep(Pawn pawn)
		{
#if YAOPT_AI_PROBE
			var start = Stopwatch.GetTimestamp();
			var due = pawn.IsHashIntervalTick(Interval);
			ProbeFallCalls++;
			ProbeGuardTicks += Stopwatch.GetTimestamp() - start;
			if (!due)
				return false;
			ProbeFallPassed++;
			return RestUtility.CanFallAsleep(pawn);
#else
			if (!pawn.IsHashIntervalTick(Interval))
				return false;
			return RestUtility.CanFallAsleep(pawn);
#endif
		}
	}
}
