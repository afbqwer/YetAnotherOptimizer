using RimWorld;
using UnityEngine;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Per-instance due-tick gate behind <see cref="TaleManager.TaleManagerTick"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla <c>TaleManagerTick</c> calls <c>RemoveExpiredTales</c> every tick, which scans every tale
	/// and evaluates <see cref="Tale.Expired"/>: <c>Unused</c> && <c>def.type == Expirable</c> &&
	/// <c>(float)AgeTicks &gt; expireDays * 60000f</c>. This gate remembers the earliest absolute tick at
	/// which any still-eligible tale reaches expiry, and skips the whole vanilla scan until that tick
	/// arrives.
	/// </para>
	/// <para>
	/// Equivalence: between now and the remembered due tick, no tale's <c>AgeTicks</c> has crossed its own
	/// threshold, so the vanilla scan that would have run on each skipped round would remove zero tales.
	/// A round that passes through still runs the unmodified vanilla body, so whatever vanilla would
	/// delete in that round is deleted; the gate never performs its own removal.
	/// </para>
	/// <para>
	/// Due-tick alignment with <see cref="Tale.Expired"/>: expiry is <c>AgeTicks &gt; x</c> with
	/// <c>x = expireDays * 60000f</c> and an integer <c>AgeTicks</c>. The first integer age satisfying
	/// the strict comparison is <c>floor(x) + 1</c>, so the first absolute tick is
	/// <c>date + (long)Mathf.Floor(x) + 1</c> — the exact expression mirrored here. long arithmetic avoids
	/// int overflow on a large <c>expireDays</c>; the gate compares against <c>TicksAbs</c> (int) on the
	/// wider long side.
	/// </para>
	/// <para>
	/// State is bound to the owning <see cref="TaleManager"/> instance: a new game / save swap produces a
	/// different instance, and the gate resets on the spot. <see cref="OnPostLoadInit"/> re-opens the gate
	/// after a load — references and <c>uses</c> are re-resolved, so the next tick passes and recomputes
	/// from the loaded list instead of trusting a stale due tick.
	/// </para>
	/// <para>
	/// Per-round cost: a passed round pays the vanilla scan plus one gate recompute (the Postfix rebuilds
	/// the due tick after vanilla has removed its expired tales); a skipped round touches the list zero
	/// times — only a <c>TicksAbs</c> read and two integer comparisons. A due tick is allowed through
	/// without a Prefix recompute, so the same round never scans the list twice.
	/// </para>
	/// <para>
	/// The 6000-tick fallback covers changes <see cref="MarkDirty"/> cannot see: a tale's <c>uses</c> can
	/// drop back to zero through <c>Notify_ReferenceDestroyed</c> without going through <c>Add</c> /
	/// <c>RemoveTale</c>, and a mod may alter <c>expireDays</c> after the last recompute.
	/// </para>
	/// </remarks>
	internal static class TaleExpiryGate
	{
		/// <summary>Hard ceiling on how long a stale snapshot may serve, in absolute ticks.</summary>
		private const long FallbackTicks = 6000;

		private static TaleManager _owner;
		private static long _nextDueAbs = long.MinValue;
		private static bool _dirty = true;
		private static long _lastRecomputeAbs = long.MinValue;

		private static void EnsureInstance(TaleManager manager)
		{
			if (!ReferenceEquals(_owner, manager))
			{
				_owner = manager;
				_nextDueAbs = long.MinValue;
				_dirty = true;
				_lastRecomputeAbs = long.MinValue;
			}
		}

		/// <summary>
		/// Prefix gate. Returns true when the vanilla expiry scan should run, false to skip this round.
		/// </summary>
		internal static bool ShouldRun(TaleManager manager, long ticksAbs)
		{
			EnsureInstance(manager);

			if (NeedsRecompute(ticksAbs))
				Recompute(manager, ticksAbs);

			// The due tick itself passes: a stale or already-reached due tick lets vanilla run, and the
			// Postfix recomputes once after the vanilla removals.
			return ticksAbs >= _nextDueAbs;
		}

		/// <summary>
		/// True only when the snapshot is untrustworthy: dirty after a list change, TicksAbs rolled back
		/// (older save loaded), or the fallback ceiling elapsed. A reached due tick does not trigger a
		/// Prefix recompute — that round passes through and rebuilds in the Postfix instead.
		/// </summary>
		private static bool NeedsRecompute(long ticksAbs)
		{
			if (_dirty)
				return true;
			if (ticksAbs < _lastRecomputeAbs)
				return true;
			return ticksAbs - _lastRecomputeAbs > FallbackTicks;
		}

		/// <summary>
		/// <c>Add</c> / <c>RemoveTale</c> postfix: mark the list stale; the recompute defers to the next
		/// tick instead of scanning inside the caller.
		/// </summary>
		internal static void MarkDirty(TaleManager manager)
		{
			EnsureInstance(manager);
			_dirty = true;
		}

		/// <summary>
		/// <see cref="TaleManager.ExposeData"/> <c>PostLoadInit</c> postfix: drop the stale due tick and
		/// reopen the gate, so the next tick passes before any snapshot is trusted again.
		/// </summary>
		internal static void OnPostLoadInit(TaleManager manager)
		{
			_owner = manager;
			_nextDueAbs = long.MinValue;
			_dirty = true;
			_lastRecomputeAbs = long.MinValue;
		}

		/// <summary>Postfix after a passed-through vanilla tick: rebuild the due tick from the list.</summary>
		internal static void OnTickPassed(TaleManager manager, long ticksAbs)
		{
			EnsureInstance(manager);
			Recompute(manager, ticksAbs);
		}

		private static void Recompute(TaleManager manager, long ticksAbs)
		{
#if YAOPT_TALE_PROBE
			TaleExpiryProbe.BeginRecompute(out var startedAt);
#endif
			var list = manager.AllTalesListForReading;
			long nextDue = long.MaxValue;
			for (var i = 0; i < list.Count; i++)
			{
				var tale = list[i];
				// Same population as vanilla: def-less entries are pruned by TaleManager.PostLoadInit
				// (TaleManager.cs 22-29) and can only be re-inserted by a mod editing the list directly,
				// so they must not be timed here either.
				if (tale?.def == null)
					continue;
				if (!tale.Unused)
					continue;
				if (tale.def.type != TaleType.Expirable)
					continue;

				// Same float shape as Tale.Expired: AgeTicks > expireDays * 60000f. The first integer
				// age past the strict threshold is floor(x) + 1, hence the first due absolute tick.
				float x = tale.def.expireDays * 60000f;
				long due;
				if (float.IsNaN(x) || float.IsPositiveInfinity(x))
				{
					// Vanilla's comparison is false for every age here, so the tale never expires and it must
					// never pull the due tick in. The guard also keeps (long) off a non-finite float, where the
					// conversion result is undefined and could arm the gate with a garbage tick.
					due = long.MaxValue;
				}
				else if (float.IsNegativeInfinity(x))
				{
					// Vanilla's comparison is true for every age, zero included, so the very next tick has to
					// pass and let the scan run.
					due = long.MinValue;
				}
				else
				{
					// Finite, including 0 and negatives: floor(x) + 1 is already accurate there, and vanilla
					// expires at that age or earlier, so do not special-case it.
					due = tale.date + (long)Mathf.Floor(x) + 1;
				}

				if (due < nextDue)
					nextDue = due;
			}

			_nextDueAbs = nextDue;
			_dirty = false;
			_lastRecomputeAbs = ticksAbs;
#if YAOPT_TALE_PROBE
			TaleExpiryProbe.EndRecompute(startedAt);
#endif
		}
	}
}
