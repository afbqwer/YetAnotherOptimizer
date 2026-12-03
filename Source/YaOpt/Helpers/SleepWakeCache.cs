using Verse;
using YaOpt.Prepatch;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Caches the two hediff lookups that <see cref="RimWorld.RestUtility.ShouldWakeUp"/> performs
	/// for every sleeping pawn on every tick.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>Pawn.Deathresting</c> scans the hediff list for Deathrest and
	/// <c>HediffSet.HasHediffBlocksSleeping</c> scans it again with a stage predicate. Both are
	/// answered by a single boolean that changes only when the hediff set changes.
	/// </para>
	/// <para>
	/// Every mutation funnels through <c>Pawn_HealthTracker.Notify_HediffChanged</c> into
	/// <c>HediffSet.DirtyCache</c>, including a severity change that moves a hediff into a new
	/// stage, so that method is the single invalidation point. The cache holds the method's original
	/// answer and never computes its own.
	/// </para>
	/// <para>
	/// The state is injected into <see cref="HediffSet"/> by the Prepatcher, so the read is a plain
	/// field load rather than a table lookup on this per-tick path. A zero value means "unknown",
	/// which is correct for an uninitialized instance.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptSleepHediffCache"/>
	public static class SleepWakeCache
	{
		private const byte Unknown = 0;
		private const byte No = 1;
		private const byte Yes = 2;

		/// <summary>
		/// Per-hediff-set cache state, injected by the Prepatcher.
		/// </summary>
		public struct State
		{
			public byte BlocksSleeping;
			public byte Deathrest;
		}

		internal static bool TryGetBlocksSleeping(HediffSet set, out bool value)
		{
			if (set == null)
			{
				value = false;
				return false;
			}

			var cached = set.SleepWakeState().BlocksSleeping;
			switch (cached)
			{
				case Yes:
					value = true;
					return true;
				case No:
					value = false;
					return true;
				default:
					value = false;
					return false;
			}
		}

		internal static void StoreBlocksSleeping(HediffSet set, bool value)
		{
			if (set == null)
				return;
			set.SleepWakeState().BlocksSleeping = value ? Yes : No;
		}

		internal static bool TryGetDeathrest(HediffSet set, out bool value)
		{
			if (set == null)
			{
				value = false;
				return false;
			}

			switch (set.SleepWakeState().Deathrest)
			{
				case Yes:
					value = true;
					return true;
				case No:
					value = false;
					return true;
				default:
					value = false;
					return false;
			}
		}

		internal static void StoreDeathrest(HediffSet set, bool value)
		{
			if (set == null)
				return;
			set.SleepWakeState().Deathrest = value ? Yes : No;
		}

		/// <summary>
		/// Drops both answers. Called from <c>HediffSet.DirtyCache</c>, which vanilla runs after every
		/// hediff add, remove or stage change.
		/// </summary>
		internal static void Invalidate(HediffSet set)
		{
			if (set == null)
				return;
			set.SleepWakeState().BlocksSleeping = Unknown;
			set.SleepWakeState().Deathrest = Unknown;
		}
	}
}
