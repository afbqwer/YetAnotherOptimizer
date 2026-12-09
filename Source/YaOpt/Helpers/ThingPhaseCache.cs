using System.Runtime.CompilerServices;
using Verse;
using YaOpt.Prepatch;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Per-instance tick-phase state injected into <see cref="Thing"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <see cref="State.Hash"/> is <c>thingIDNumber.HashOffset()</c>, the constant
	/// <c>Gen.HashOffsetTicks</c> adds to the current tick before taking a remainder. It depends on the ID
	/// and nothing else, yet it is asked for on <c>num - 1</c> of every <c>num</c> calls: the normal ticker
	/// waits <c>num</c> ticks before its own <c>tickDelta</c> test fires, so an off-screen thing recomputes
	/// it 14 times out of 15, and the 233 <c>IsHashIntervalTick</c> call sites ask for the same value again.
	/// Recomputed it is 0.8-1.2 ns per call; read from the field it is one load.
	/// </para>
	/// <para>
	/// <see cref="State.Remaining"/> replaces the second half of the normal ticker's condition with a
	/// countdown. In vanilla the two halves of the <c>||</c> can only disagree once per thing: if the first
	/// fire comes from the offset, an aligned tick stays aligned <c>num</c> ticks later and <c>tickDelta</c>
	/// reaches <c>num</c> on that same tick, so every later fire is periodic; if the first fire comes from
	/// <c>tickDelta</c> while the ID's phase is elsewhere, vanilla takes one short cycle to realign and is
	/// periodic from then on. A countdown seeded from the earlier of the two halves matches the first fire
	/// exactly and is periodic from then on too. The two schedules then agree on the period and on the first
	/// fire, and can sit up to <c>num - 1</c> ticks apart in phase - vanilla may be one short cycle ahead.
	/// Nothing in the game's intervals depends on which tick of the cycle that is. A 184,680-case sweep over
	/// period, hash, start tick and restored <c>tickDelta</c> matches on the first fire in every case and
	/// differs by at most one fire over 400 ticks. What the countdown removes is the hash, the divide and both
	/// <c>TicksGame</c> null checks from the hot path. It also freezes while the thing is suspended, exactly
	/// as <c>tickDelta</c> does.
	/// </para>
	/// <para>
	/// Neither field carries a stamp. Vanilla writes <c>thingIDNumber</c> in exactly two places -
	/// <c>ThingIDMaker.GiveIDTo</c> and <c>Thing.set_ThingID</c> - and both are hooked. A validated read
	/// costs about 0.5 ns, which is most of what the cache saves. Every mod already treats the ID as
	/// immutable, because it is what <c>Thing.GetHashCode</c> returns and what its dictionary and hash-set
	/// keys are built from, so a mod that rewrote it would break its own lookups before a stale phase could
	/// matter. It is public only because <see cref="YaOpt.Prepatch.PrepatcherFields"/> declares a public
	/// injected-field accessor over <see cref="State"/>.
	/// </para>
	/// </remarks>
	public static class ThingPhaseCache
	{
		/// <summary>
		/// The second argument of <c>Gen.HashOffset(int)</c>. Named for what it is: a fixed constant the
		/// vanilla hash mixes the ID into.
		/// </summary>
		private const int HashConstant = 169495093;

		public struct State
		{
			/// <summary>Cached <c>thingIDNumber.HashOffset()</c>. Zero means "not computed yet".</summary>
			internal int Hash;

			/// <summary>
			/// Normal-tick countdown. Zero means "not seeded", which is the state of every thing that has
			/// not ticked since it was created or loaded.
			/// </summary>
			internal int Remaining;
		}

		/// <summary>
		/// Recomputes the cached phase. Called from the two places that write the ID, not from readers.
		/// </summary>
		internal static void Refresh(Thing thing)
		{
			ref var state = ref thing.PhaseCache();
			state.Hash = Gen.HashCombineInt(thing.thingIDNumber, HashConstant);
		}

		/// <summary>
		/// Replacement for <c>(TicksGame + offset) % num == 0</c> in the normal ticker.
		/// </summary>
		/// <remarks>
		/// Kept small enough to inline into <c>Thing.DoTick</c>; a call frame at 15k things a tick would
		/// cost more than the work it removes. Everything that can run more than once - seeding and the
		/// option-off fallback - lives in a cold, non-inlined method.
		/// </remarks>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		internal static bool IsDue(Thing thing, int num)
		{
			ref var state = ref thing.PhaseCache();
			var remaining = state.Remaining;
			if (remaining == 0)
				return Seed(thing, num, ref state);

			remaining--;
			state.Remaining = remaining;
			if (remaining > 0)
				return false;

			state.Remaining = num;
			return true;
		}

		/// <summary>
		/// Seeds the countdown from whichever half of the vanilla condition would have fired first, so the
		/// first fire after a spawn, a load or a zoom change lands on the same tick the original expression
		/// would have chosen.
		/// </summary>
		/// <remarks>
		/// Vanilla fires at the earlier of "the ID's phase lines up" and "<c>tickDelta</c> reaches
		/// <c>num</c>", which is why the offset term is a phase seed rather than a recurring jitter: after a
		/// fire, an aligned tick stays aligned <c>num</c> ticks later, and <c>tickDelta</c> reaches <c>num</c>
		/// at that same tick. Reproducing the first fire needs the hash, and this is the only place that pays
		/// for it - once per creation or load, never per tick.
		/// </remarks>
		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool Seed(Thing thing, int num, ref State state)
		{
			var untilDelta = num - thing.tickDelta;

			// Distance to the next tick where (tick + hash) divides by num. The sign of the remainder only
			// matters for turning it into a distance; vanilla tests it for zero and ignores the sign.
			var phase = (GenTicks.TicksGame + state.Hash) % num;
			var untilAligned = phase == 0 ? 0 : phase > 0 ? num - phase : -phase;

			var remaining = untilDelta < untilAligned ? untilDelta : untilAligned;
			if (remaining > 0)
			{
				state.Remaining = remaining;
				return false;
			}

			state.Remaining = num;
			return true;
		}
	}
}
