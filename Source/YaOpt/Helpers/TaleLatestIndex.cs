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
			_fpCount = -1;
			_fpFirst = null;
			_fpLast = null;
			RefreshFingerprint(manager);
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
			RefreshFingerprint(manager);
		}

		private static void AddSlot(Tale tale)
		{
			var key = new TaleKey(tale.def, tale.DominantPawn);
			if (_slots.TryGetValue(key, out var slot))
			{
				// Strict > replacement: an equal date keeps the list-earlier tale, matching vanilla's
				// strict AgeTicks comparison. date never changes after creation, so max date == min age.
				if (tale.date > slot.date)
				{
					_slots[key] = new TaleSlot { date = tale.date, tale = tale };
				}
			}
			else
			{
				_slots[key] = new TaleSlot { date = tale.date, tale = tale };
			}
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
				_slots.Remove(key);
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
			// are stale. The next query rebuilds from the list lazily via the fingerprint check.
			_slots.Clear();
			_owner = manager;
			_pendingAdd = null;
			_pendingAddCulled = false;
			RefreshFingerprint(manager);
		}

		/// <summary>
		/// Looks up the latest matching tale. Returns false when no slot exists, so the caller runs
		/// the vanilla scan as the fallback.
		/// </summary>
		internal static bool TryGetLatest(TaleManager manager, TaleDef def, Pawn pawn, out Tale result)
		{
#if YAOPT_TALE_PROBE
			TaleLatestProbe.Begin(out var startedAt);
			var hit = TryGetLatestCore(manager, def, pawn, out result);
			TaleLatestProbe.End(startedAt, hit, manager, def, pawn, result);
			return hit;
#else
			return TryGetLatestCore(manager, def, pawn, out result);
#endif
		}

		private static bool TryGetLatestCore(TaleManager manager, TaleDef def, Pawn pawn, out Tale result)
		{
			EnsureInstance(manager);
			VerifyFingerprint(manager);

			var key = new TaleKey(def, pawn);
			if (_slots.TryGetValue(key, out var slot) && slot.tale != null)
			{
				result = slot.tale;
				return true;
			}

			result = null;
			return false;
		}
	}
}
