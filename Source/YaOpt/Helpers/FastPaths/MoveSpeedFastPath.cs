using System;
using System.Runtime.CompilerServices;
using RimWorld;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Splits <see cref="StatDefOf.MoveSpeed"/> into the part that depends only on pawn state and the
	/// part that changes with position, caches the first and recomputes the second on every call.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla evaluates the whole stat for every cell a pawn enters: <c>Pawn.TicksPerMove</c> calls
	/// <c>GetStatValue(MoveSpeed)</c> from <c>EnterCell</c>, and nothing on that path passes an
	/// interval, so <c>StatWorker.GetValue</c> runs <c>GetValueUnfinalized</c> and
	/// <c>FinalizeValue</c> in full. Of everything those two do, only <c>StatPart_Glow</c>
	/// (ground glow at the current cell), the roof/weather factor inside <c>TicksPerMove</c> and
	/// <c>StatPart_RevenantSpeed</c> vary between two consecutive cells.
	/// </para>
	/// <para>
	/// The cheap part is therefore not the value but the accumulator: the result of
	/// <c>GetValueUnfinalized</c>, which walks traits, hediffs, ideology, genes, life stage, apparel,
	/// equipment and capacities. It is stored per pawn for <see cref="Interval"/> ticks and refilled
	/// by vanilla's own method on a miss, so no term of that walk is reproduced here. Everything that
	/// does move between cells is not cached at all: <c>FinalizeValue</c> still runs on every call, so
	/// every <see cref="StatPart"/> sees the live request and the clamp is the vanilla clamp.
	/// </para>
	/// <para>
	/// This is deliberately <b>not</b> a value cache. Caching the finalized value would freeze the
	/// glow factor, which is what the previous interval-based option did, and a longer interval would
	/// have made that freeze visible. Caching the accumulator cannot freeze anything positional
	/// because position never enters it.
	/// </para>
	/// <para>
	/// Standing still on one cell is the case that pays: the path follower asks again for the same
	/// cell while a pawn waits, and every such call now costs a table lookup plus the three parts.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMoveSpeedStatCache"/>
	/// <seealso cref="Patches.RimWorld_StatWorker_GetValue_MoveSpeedFastPath"/>
	internal static class MoveSpeedFastPath
	{
		/// <summary>
		/// How long the accumulator may be reused. Two seconds is chosen against the slowest term that
		/// changes without an event: severity drift inside one hediff stage, capacity drift while
		/// bleeding, and inspiration start or end. Everything a player can feel changing - gear,
		/// hediff additions and removals, stage changes, glow - is handled before this expires.
		/// </summary>
		private const int Interval = 120;

		/// <summary>
		/// One accumulator per pawn. Held weakly so a destroyed pawn does not keep its entry alive.
		/// </summary>
		private sealed class Entry
		{
			internal float Unfinalized;

			internal int ExpiryTick;
		}

		private static readonly ConditionalWeakTable<Pawn, Entry> Cache =
			new ConditionalWeakTable<Pawn, Entry>();

		private static bool _logged;

		static MoveSpeedFastPath()
		{
			UpdateCallbackHelper.RegisterClearCacheCallback(Invalidate);
		}

		/// <summary>Drops every entry, e.g. when a game is unloaded.</summary>
		internal static void Invalidate()
		{
			Cache.Clear();
		}

		/// <summary>
		/// Drops one pawn's entry. Called from the apparel, equipment and hediff notifications, which
		/// are the changes that alter the accumulator in a way a player can see immediately.
		/// </summary>
		internal static void Invalidate(Pawn pawn)
		{
			if (pawn != null)
				Cache.Remove(pawn);
		}

		/// <summary>
		/// Computes <c>MoveSpeed</c> for a pawn, or returns false to let vanilla do it.
		/// </summary>
		/// <remarks>
		/// False is returned for the cases where the bookkeeping cannot help or must not be trusted:
		/// an unspawned pawn (no map, so nothing walks), and a revenant, whose
		/// <c>StatPart_RevenantSpeed</c> reads a tick curve and is re-evaluated by
		/// <c>FinalizeValue</c> anyway - excluding it keeps the option from ever being blamed for a
		/// revenant that feels wrong.
		/// </remarks>
		internal static bool TryCompute(Pawn pawn, bool applyPostProcess, out float value)
		{
			value = 0f;
			if (pawn == null || !pawn.Spawned)
				return false;

			if (ModsConfig.AnomalyActive && pawn.kindDef == PawnKindDefOf.Revenant)
				return false;

			var worker = StatDefOf.MoveSpeed.Worker;
			var request = StatRequest.For(pawn);
			var now = GenTicks.TicksGame;

			var entry = Cache.GetValue(pawn, CreateEntry);
			if (now >= entry.ExpiryTick)
			{
				entry.Unfinalized = worker.GetValueUnfinalized(request);

				// Stagger the refill by the pawn id. A colony-wide synchronous refill would turn the
				// cache into a periodic spike every Interval ticks instead of a steady saving.
				entry.ExpiryTick = now + Interval - pawn.thingIDNumber % Interval;

				if (!_logged)
				{
					_logged = true;
					YaOptMod.Debug($"Move speed fast path is active: accumulator cached for {Interval} " +
						"ticks, glow and every stat part re-evaluated per call.");
				}
			}

			var val = entry.Unfinalized;
			worker.FinalizeValue(request, ref val, applyPostProcess);
			value = val;
			return true;
		}

		private static Entry CreateEntry(Pawn pawn)
		{
			return new Entry();
		}
	}
}
