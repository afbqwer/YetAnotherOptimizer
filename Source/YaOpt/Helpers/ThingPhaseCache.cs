using System;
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
	/// fire, and can sit up to <c>num - 1</c> ticks apart in phase. A rate change is the one place they differ
	/// by more than phase: the countdown finishes the cycle it started and applies the new period from the
	/// next fire, where vanilla switches immediately. Nothing in the game's intervals depends on which tick of
	/// the cycle that is, and both schedules stay inside the range the caller's own clamp produces. A
	/// 184,680-case sweep over period, hash, start tick and restored <c>tickDelta</c> matches on the first
	/// fire in every case and differs by at most one fire over 400 ticks. What the countdown removes is the
	/// hash, the divide and both <c>TicksGame</c> null checks from the hot path. It also freezes while the
	/// thing is suspended, exactly as <c>tickDelta</c> does.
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
	/// <para>
	/// <see cref="Available"/> probes that accessor once, the way <see cref="ThingCompTickCache"/> probes its
	/// stamp. The two refresh postfixes sit on the path every created thing walks, so a field that cannot be
	/// written has to degrade to "no cache" instead of throwing inside <c>ThingIDMaker.GiveIDTo</c>, and the
	/// gate that owns the three replacements reads the same answer.
	/// </para>
	/// </remarks>
	public static class ThingPhaseCache
	{
		/// <summary>
		/// The second argument of <c>Gen.HashOffset(int)</c>, which is <c>HashCombineInt(seed, this)</c>.
		/// Shared with <see cref="PrepatcherMethods.ThingHashOffset"/> so the fallback and the cached answer
		/// cannot drift apart.
		/// </summary>
		internal const int HashConstant = 169495093;

		/// <summary>A value no zeroed field holds, so the probe can tell a working field from a missing one.</summary>
		private const int ProbeValue = 0x5A17;

		/// <summary>
		/// Whether the injected field can be written and read back. False leaves the cache inert and the gate
		/// closed, so every replacement answers the vanilla expression.
		/// </summary>
		internal static readonly bool Available = Probe();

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
		/// Writes and reads both fields of an uninitialized thing, which is enough to prove the accessor
		/// resolves to a real field.
		/// </summary>
		private static bool Probe()
		{
			var available = false;
			try
			{
				var thing = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing));
				ref var state = ref thing.PhaseCache();
				state.Hash = ProbeValue;
				state.Remaining = ProbeValue;
				available = state.Hash == ProbeValue && state.Remaining == ProbeValue;
			}
			catch (Exception)
			{
				available = false;
			}

			if (!available)
			{
				YaOptMod.Warning("The cached thing tick phase is unavailable: its injected Thing field could not " +
					"be written or read back. The option stays inactive and both Gen replacements answer the " +
					"vanilla expression.");
			}
			return available;
		}

		/// <summary>
		/// Recomputes the cached phase. Called from the two places that write the ID, not from readers.
		/// </summary>
		internal static void Refresh(Thing thing)
		{
			if (!Available)
				return;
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

			// One stays in place of a non-positive period so a thing the caller lets fire every tick keeps
			// counting down instead of re-entering Seed on every call.
			state.Remaining = num > 0 ? num : 1;
			return true;
		}

		/// <summary>
		/// The same countdown as <see cref="IsDue"/>, with vanilla's <c>tickDelta &gt;= num</c> half kept in
		/// front of it.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Used when another mod patches a tick-rate getter (<c>Pawn.UpdateRateTicks</c>,
		/// <c>Thing.UpdateRateTicks</c> or <c>Thing.MaxTickIntervalRate</c>). Such a mod can shrink a thing's
		/// rate from a large off-screen value back to a small one between two fires; vanilla's <c>||</c>
		/// switches on the next call as soon as <c>tickDelta</c> reaches the new period, while the plain
		/// countdown finishes the cycle it started and can arrive up to <c>num - 1</c> ticks later. Keeping
		/// the first half costs one field read and one compare per call and restores the immediate switch.
		/// </para>
		/// <para>
		/// Mirrors <see cref="Seed"/>'s post-fire state: a fire leaves <c>Remaining</c> at the period, and
		/// <c>Thing.DoTick</c> resets <c>tickDelta</c> to zero right after the call returns true.
		/// </para>
		/// </remarks>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		internal static bool IsDueSafe(Thing thing, int num)
		{
			if (thing.tickDelta >= num)
			{
				ref var state = ref thing.PhaseCache();
				state.Remaining = num > 0 ? num : 1;
				return true;
			}
			return IsDue(thing, num);
		}

		/// <summary>
		/// Seeds the countdown from whichever half of the vanilla condition would have fired first, so the
		/// first fire after a spawn or a load lands on the same tick the original expression would have
		/// chosen.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Vanilla fires at the earlier of "the ID's phase lines up" and "<c>tickDelta</c> reaches
		/// <c>num</c>", which is why the offset term is a phase seed rather than a recurring jitter: after a
		/// fire, an aligned tick stays aligned <c>num</c> ticks later, and <c>tickDelta</c> reaches <c>num</c>
		/// at that same tick. Reproducing the first fire needs the hash, and this is the only place that pays
		/// for it - once per creation or load, never per tick.
		/// </para>
		/// <para>
		/// A rate change does not reseed, because <see cref="State.Remaining"/> is only zero before the first
		/// tick: the countdown finishes the cycle it started and the new period applies from the next fire.
		/// That fire can arrive up to <c>num - 1</c> ticks later than vanilla's, which would switch
		/// immediately, and the <c>tickDelta</c> handed to <c>TickInterval</c> on it can be the old period
		/// rather than the new one. Both stay inside the range vanilla itself produces for that thing.
		/// </para>
		/// </remarks>
		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool Seed(Thing thing, int num, ref State state)
		{
			// Vanilla's `tickDelta >= num || ...` short-circuits, so a non-positive period never reaches the
			// remainder and simply fires on every tick. Dividing by it here would throw instead.
			if (num <= 0)
			{
				state.Remaining = 1;
				return true;
			}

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
