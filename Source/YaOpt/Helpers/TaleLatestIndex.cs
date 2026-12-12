using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using RimWorld;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Per-(<see cref="TaleDef"/>, <see cref="Pawn"/>) single-slot index behind
	/// <see cref="TaleManager.GetLatestTale"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla <c>GetLatestTale</c> scans <c>tales</c> for the matching def and dominant pawn, and
	/// keeps the one with the smallest <c>AgeTicks</c>; the comparison is strict <c>&lt;</c>, so a
	/// tie keeps the list-earlier element. <c>AgeTicks = TicksAbs - date</c> and <c>date</c> is fixed
	/// at creation (<c>TaleFactory.MakeRawTale</c>) and never changes, so the smallest AgeTicks is the
	/// largest <c>date</c>. A slot therefore stores the matching tale with the largest date; an equal
	/// date does not replace the incumbent, which is exactly the vanilla tie-break.
	/// </para>
	/// <para>
	/// State is bound to the owning <see cref="TaleManager"/> instance: a new game / save swap gives a
	/// different instance, and the index is cleared on the spot. A <see cref="TaleManager.ExposeData"/>
	/// <c>PostLoadInit</c> postfix clears it as well, because <c>DominantPawn</c> references are
	/// re-resolved while loading and the old slot references are stale.
	/// </para>
	/// <para>
	/// An O(1) fingerprint (<c>tales.Count</c> + first + last) is checked on every query; a mismatch
	/// means a mod touched <see cref="TaleManager.AllTalesListForReading"/> directly, and the index is
	/// rebuilt from the list. The known residual gap is an in-place element replacement that leaves
	/// count and both ends unchanged (see analysis §4.6).
	/// </para>
	/// <para>
	/// <c>_built</c>, not the fingerprint, decides whether the slots describe the list. The fingerprint
	/// only says "this is the list the index was last synchronised with", so a cleared index that still
	/// records the current list — right after a load, or after a manager swap — would look valid and
	/// answer every query with a miss, which the caller cannot tell apart from "no such tale". Every
	/// clear sets <c>_built = false</c> and the next query rebuilds.
	/// </para>
	/// <para>
	/// A miss is answered by one scan that caches its result, including a negative slot
	/// (<c>date = int.MinValue</c>, <c>tale = null</c>) so repeated misses of the same key stay O(1).
	/// The slot whose tale is removed is dropped instead of kept: vanilla would then answer with the
	/// next-newest tale of that key, so the next query has to rescan and cache that answer.
	/// </para>
	/// </remarks>
	internal static class TaleLatestIndex
	{
		/// <summary>
		/// Index key: reference equality on both fields, matching vanilla's <c>==</c> comparisons.
		/// </summary>
		internal readonly struct TaleKey
		{
			public readonly TaleDef def;
			public readonly Pawn pawn;

			public TaleKey(TaleDef def, Pawn pawn)
			{
				this.def = def;
				this.pawn = pawn;
			}
		}

		/// <summary>
		/// Reference-equality comparer. The pawn hash is the object identity hash via
		/// <see cref="RuntimeHelpers.GetHashCode(object)"/>; a null pawn hashes to zero. No
		/// <c>ValueTuple</c> is used: its generic equality path would be materially more expensive on
		/// this hot query.
		/// </summary>
		internal sealed class TaleKeyComparer : IEqualityComparer<TaleKey>
		{
			public static readonly TaleKeyComparer Instance = new TaleKeyComparer();

			public bool Equals(TaleKey x, TaleKey y)
			{
				return ReferenceEquals(x.def, y.def) && ReferenceEquals(x.pawn, y.pawn);
			}

			public int GetHashCode(TaleKey key)
			{
				var defHash = key.def == null ? 0 : key.def.shortHash;
				var pawnHash = key.pawn == null ? 0 : RuntimeHelpers.GetHashCode(key.pawn);
				return unchecked(defHash * 397 ^ pawnHash);
			}
		}

		private struct TaleSlot
		{
			public int date;
			public Tale tale;
		}

		private static TaleManager _owner;
		private static Dictionary<TaleKey, TaleSlot> _slots;

		// Fingerprint snapshot derived from the source list.
		private static int _fpCount = -1;
		private static Tale _fpFirst;
		private static Tale _fpLast;

		// Whether the slots describe the current list. A cleared index that still carries a matching
		// fingerprint is not built: the fingerprint says nothing about the slots being populated.
		private static bool _built;

#if YAOPT_TALE_PROBE
		/// <summary>
		/// Probe-only kill switch: set when a probe assertion disagrees with the vanilla scan, so the
		/// patch falls back to the original method for the rest of the session. A shipping build compiles
		/// no probe, so there is no fold path at all.
		/// </summary>
		internal static bool Folded;
#endif

		// Pending-add marker: written by the Add Prefix, consumed/cleared by the Add Postfix. A tale
		// culled inside TaleManager.Add (CheckCullTales -> RemoveTale) must never leave a slot that
		// points at a removed entry; a Contains scan of the list would be O(N), so this single slot
		// stands in for it.
		private static Tale _pendingAdd;
		private static bool _pendingAddCulled;

		static TaleLatestIndex()
		{
			_slots = new Dictionary<TaleKey, TaleSlot>(TaleKeyComparer.Instance);
		}

		private static void EnsureInstance(TaleManager manager)
		{
			if (ReferenceEquals(_owner, manager))
				return;

			_slots.Clear();
			_owner = manager;
			_pendingAdd = null;
			_pendingAddCulled = false;
			// A cleared index is not built, and the fingerprint is void until a rebuild writes it: an
			// untouched _fpCount would otherwise match the new manager's list on the first query.
			_built = false;
			_fpCount = -1;
			_fpFirst = null;
			_fpLast = null;
#if YAOPT_TALE_PROBE
			TaleLatestProbe.RecordLoad();
#endif
		}

		private static void RefreshFingerprint(TaleManager manager)
		{
			var list = manager.AllTalesListForReading;
			_fpCount = list.Count;
			_fpFirst = _fpCount > 0 ? list[0] : null;
			_fpLast = _fpCount > 0 ? list[_fpCount - 1] : null;
		}

		private static void VerifyFingerprint(TaleManager manager)
		{
			// Built first: a cleared index whose fingerprint happens to match the current list (the load
			// and manager-swap case) must still be rebuilt, otherwise every query answers with a miss.
			if (!_built)
			{
				Rebuild(manager);
				return;
			}

			var list = manager.AllTalesListForReading;
			var count = list.Count;
			var first = count > 0 ? list[0] : null;
			var last = count > 0 ? list[count - 1] : null;
			if (count != _fpCount || !ReferenceEquals(first, _fpFirst) || !ReferenceEquals(last, _fpLast))
			{
				Rebuild(manager);
			}
		}

		private static void Rebuild(TaleManager manager)
		{
			_slots.Clear();
			var list = manager.AllTalesListForReading;
			for (var i = 0; i < list.Count; i++)
			{
				var tale = list[i];
				// A null entry or one without a def is what vanilla's own PostLoadInit pruning drops
				// (TaleManager.cs 22-29); it can only appear here if some mod edits the publicised list
				// directly. Skipping it keeps the rebuild on the same population the vanilla scan sees.
				if (tale?.def == null)
					continue;
				AddSlot(tale);
			}
			_built = true;
			RefreshFingerprint(manager);
#if YAOPT_TALE_PROBE
			TaleLatestProbe.RecordRebuild();
#endif
		}

		private static void AddSlot(Tale tale)
		{
			var key = new TaleKey(tale.def, tale.DominantPawn);
			if (_slots.TryGetValue(key, out var slot))
			{
#if YAOPT_TALE_PROBE
				var wasNegative = slot.tale == null;
#endif
				// Strict > replacement: an equal date keeps the list-earlier tale, matching vanilla's
				// strict AgeTicks comparison. date never changes after creation, so max date == min age.
				// A negative slot holds no tale at all, so any real tale replaces it.
				if (slot.tale == null || tale.date > slot.date)
				{
					_slots[key] = new TaleSlot { date = tale.date, tale = tale };
				}
#if YAOPT_TALE_PROBE
				// Assertion 4: a cached negative answer must never survive the arrival of a matching tale.
				if (wasNegative)
					TaleLatestProbe.RecordNegativeSlotReplace(ReferenceEquals(_slots[key].tale, tale));
#endif
			}
			else
			{
				_slots[key] = new TaleSlot { date = tale.date, tale = tale };
			}
		}

		/// <summary>
		/// Answers a miss by scanning the list once and caching the answer, including a negative slot
		/// for "vanilla would return null".
		/// </summary>
		/// <remarks>
		/// The predicate is the vanilla one verbatim (TaleManager.cs 167-180): reference equality on
		/// def and DominantPawn, strict <c>AgeTicks &lt;</c> so an equal age keeps the list-earlier
		/// tale. The scan is what makes a dropped slot correct: once the slot owner is removed the
		/// key is gone, and vanilla would answer with the next-newest tale of that key.
		/// </remarks>
		private static Tale ScanAndCache(TaleManager manager, TaleKey key)
		{
			var list = manager.AllTalesListForReading;
			Tale best = null;
			var bestAge = 0;
			for (var i = 0; i < list.Count; i++)
			{
				var tale = list[i];
				if (tale?.def == null)
					continue;
				if (tale.def == key.def && tale.DominantPawn == key.pawn &&
					(best == null || tale.AgeTicks < bestAge))
				{
					best = tale;
					bestAge = tale.AgeTicks;
				}
			}

			_slots[key] = best != null
				? new TaleSlot { date = best.date, tale = best }
				: new TaleSlot { date = int.MinValue, tale = null };
			return best;
		}

		/// <summary>Add Prefix: records the tale being added, before vanilla's cull runs.</summary>
		internal static void BeginAdd(TaleManager manager, Tale tale)
		{
			EnsureInstance(manager);
			_pendingAdd = tale;
			_pendingAddCulled = false;
		}

		/// <summary>Add Postfix: registers the tale unless it was removed inside <c>Add</c>.</summary>
		internal static void EndAdd(TaleManager manager, Tale tale)
		{
			EnsureInstance(manager);

			if (_pendingAddCulled || !ReferenceEquals(_pendingAdd, tale))
			{
				// The tale was culled inside Add; do not register it. The marker is cleared so a later
				// unrelated Add starts from a clean state.
				_pendingAdd = null;
				_pendingAddCulled = false;
				return;
			}

			_pendingAdd = null;
			AddSlot(tale);
			RefreshFingerprint(manager);
		}

		/// <summary>RemoveTale Postfix: drops the slot only when the tale was actually removed.</summary>
		internal static void OnRemoved(TaleManager manager, Tale tale)
		{
			EnsureInstance(manager);

			// Vanilla RemoveTale only logs a warning for a used tale and leaves it in the list; the
			// slot is released solely for tales that pass the Unused check.
			if (!tale.Unused)
				return;

			var key = new TaleKey(tale.def, tale.DominantPawn);
			if (_slots.TryGetValue(key, out var slot) && ReferenceEquals(slot.tale, tale))
			{
				// Drop the key rather than leave it pointing at a removed tale: vanilla answers this key
				// with the next-newest tale, so the next query has to rescan instead of trusting a slot.
				_slots.Remove(key);
#if YAOPT_TALE_PROBE
				// Assertion 2: the next query for this key must agree with a full scan (next-newest).
				TaleLatestProbe.RecordSlotDrop(tale.def, tale.DominantPawn);
#endif
			}

			if (ReferenceEquals(_pendingAdd, tale))
			{
				_pendingAddCulled = true;
				_pendingAdd = null;
			}

			RefreshFingerprint(manager);
		}

		/// <summary>ExposeData Postfix (<c>PostLoadInit</c>): drops the whole stale index.</summary>
		internal static void OnPostLoadInit(TaleManager manager)
		{
			// DominantPawn references are re-resolved during loading; slots from the previous session
			// are stale. The next query rebuilds from the list because _built is cleared - the
			// fingerprint alone would match the freshly loaded list and hide the empty index.
			_slots.Clear();
			_owner = manager;
			_pendingAdd = null;
			_pendingAddCulled = false;
			_built = false;
			_fpCount = -1;
			_fpFirst = null;
			_fpLast = null;
#if YAOPT_TALE_PROBE
			// Assertion 1: the first query after a load must agree with a full scan.
			TaleLatestProbe.RecordLoad();
#endif
		}

		/// <summary>
		/// Looks up the latest matching tale. Returns false only after the probe folded the index, so
		/// the caller runs the original method.
		/// </summary>
		internal static bool TryGetLatest(TaleManager manager, TaleDef def, Pawn pawn, out Tale result)
		{
#if YAOPT_TALE_PROBE
			if (Folded)
			{
				// A probe assertion already disagreed with the vanilla scan; hand the whole job back to
				// the original method for the rest of the session.
				result = null;
				return false;
			}

			TaleLatestProbe.Begin(out var startedAt);
			TryGetLatestCore(manager, def, pawn, out result, out var cached);
			TaleLatestProbe.End(startedAt, cached, manager, def, pawn, result);
#else
			TryGetLatestCore(manager, def, pawn, out result, out _);
#endif
			return true;
		}

		private static void TryGetLatestCore(TaleManager manager, TaleDef def, Pawn pawn, out Tale result,
			out bool cached)
		{
			EnsureInstance(manager);
			VerifyFingerprint(manager);

			var key = new TaleKey(def, pawn);
			if (_slots.TryGetValue(key, out var slot))
			{
				// A slot hit, including a negative slot whose tale is null: that is the cached answer.
				cached = true;
				result = slot.tale;
				return;
			}

			// A miss is not "no tale": the key may have lost its slot owner to a removal, and vanilla
			// would then answer with the next-newest tale. Scan once and cache that answer.
			cached = false;
			result = ScanAndCache(manager, key);
		}
	}
}
