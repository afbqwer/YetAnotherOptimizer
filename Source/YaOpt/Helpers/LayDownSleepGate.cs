using RimWorld;
using System.Runtime.CompilerServices;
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
		private const int Interval = 10;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		internal static bool ShouldWakeUp(Pawn pawn)
		{
			if (!pawn.IsHashIntervalTick(Interval))
				return false;
			return RestUtility.ShouldWakeUp(pawn);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		internal static bool CanFallAsleep(Pawn pawn)
		{
			if (!pawn.IsHashIntervalTick(Interval))
				return false;
			return RestUtility.CanFallAsleep(pawn);
		}
	}
}
