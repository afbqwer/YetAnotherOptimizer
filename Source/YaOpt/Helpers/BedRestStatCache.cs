using RimWorld;
using Verse;
using YaOpt.Prepatch;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Caches the <see cref="StatDefOf.BedRestEffectiveness"/> lookup that
	/// <c>Toils_LayDown.ApplyBedRelatedEffects</c> repeats for every sleeping pawn on every tick.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The call site asks <c>StatExtension.GetStatValue</c> for a value with a 15-tick interval.
	/// The interval only skips the recompute: the lookup itself still walks
	/// <c>Find.TickManager</c>, then a <c>Dictionary&lt;Thing, StatCacheEntry&gt;</c> probe with a
	/// struct copy, on every tick of every sleeper. The answer for a bed is a pure function of its
	/// <c>statBases</c> entry and its quality factor — both fixed once it spawns — so the per-bed
	/// field below replaces the whole probe with a comparison.
	/// </para>
	/// <para>
	/// The window is much longer than vanilla's 15 ticks but still bounded, so a mod that appends a
	/// time-varying <c>StatPart</c> to the stat still refreshes within a few seconds instead of
	/// being frozen for the whole job. Vanilla adds only <c>StatPart_Quality</c>.
	/// </para>
	/// <para>
	/// Zero means "not computed yet": <c>ValidUntilTick</c> is compared against the current tick and
	/// <c>TicksGame</c> is never negative, so a fresh bed always misses. No initializer is needed.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptBedRestStatCache"/>
	/// <seealso cref="Patches.RimWorld_Toils_LayDown_ApplyBedRelatedEffects"/>
	public static class BedRestStatCache
	{
		/// <summary>
		/// How long a computed value is reused. At normal speed this is roughly four seconds, which
		/// is short enough for a modded dynamic <c>StatPart</c> to stay unnoticeable and long enough
		/// that the per-tick path is a field read.
		/// </summary>
		private const int Interval = 250;

		/// <summary>
		/// Per-bed cache state, injected by the Prepatcher.
		/// </summary>
		public struct State
		{
			/// <summary>Tick after which <see cref="Value"/> has to be recomputed.</summary>
			public int ValidUntilTick;

			/// <summary>The last computed rest effectiveness.</summary>
			public float Value;
		}

		internal static float GetStatValue(Thing thing, StatDef stat, bool applyPostProcess,
			int cacheStaleAfterTicks)
		{
			// The one patched call site already passes a Building_Bed, but the guard keeps every
			// other shape on the vanilla path.
			if (stat == StatDefOf.BedRestEffectiveness && thing is Building_Bed bed)
			{
				ref var state = ref bed.BedRestStat();
				var now = GenTicks.TicksGame;
				if (now < state.ValidUntilTick)
					return state.Value;

				var value = StatExtension.GetStatValue(thing, stat, applyPostProcess, cacheStaleAfterTicks);
				state.Value = value;
				state.ValidUntilTick = now + Interval;
				return value;
			}

			return StatExtension.GetStatValue(thing, stat, applyPostProcess, cacheStaleAfterTicks);
		}
	}
}
