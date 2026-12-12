#if YAOPT_TALE_PROBE
// Diagnostic probe for OptTaleIndex (Probes/TaleLatestProbe.cs). Compiled only when the
// YAOPT_TALE_PROBE symbol is set:
//
//   dotnet build Source/YaOpt.sln -c Release -p:YaOptTaleProbe=true
//
// A normal build leaves this file empty; keep the probe out of shipped assemblies.
//
// What is measured:
//
//   - Call count, cached/scanned/null answer split, per-call elapsed of TaleLatestIndex.TryGetLatest.
//   - A 1/4096 sample of every query and a 1/64 sample of every null answer (cached negative slot and
//     fresh scan alike) cross-checked against a full vanilla scan of AllTalesListForReading,
//     replicating the original GetLatestTale comparison (def reference ==, DominantPawn reference ==,
//     strict AgeTicks <, tie keeps the list-earlier tale).
//
// Assertions, each run as a full-scan comparison and each fatal for the option:
//
//   1. The first query after a load (ExposeData PostLoadInit) or after a TaleManager swap must equal
//      the vanilla answer - this is the case a cleared index hidden behind a matching fingerprint got
//      wrong.
//   2. The first query for a key whose slot owner was removed must equal the vanilla answer, i.e. the
//      next-newest tale of that key, not null.
//   3. Equal-date ties keep the list-earlier tale. The cross-check enforces it; the tie counter proves
//      the population was actually exercised.
//   4. A cached negative answer (date = int.MinValue, tale = null) must be replaced by the next Add of
//      a matching tale.
//
// Unverified assertions are counted, never assumed:
//
//   - loadUnchecked = loads seen - loads verified, dropUnchecked = drops seen - drops verified. Both
//     are cumulative for the session and printed on every ledger line, so a load whose first query
//     never arrives, or a dropped slot whose key is never queried again, shows up instead of
//     disappearing into a clean "0 bad" reading.
//   - Up to 8 outstanding drops are kept in a small ring and each is verified by the next query of its
//     own key; a drop evicted from the full ring is counted as evicted (and stays in dropUnchecked).
//
// A failed assertion folds the index: TaleLatestIndex.Folded is set, every later query returns false
// and the patch then runs the original method, so a probe build never keeps a wrong answer alive.
//
// Accounting rules:
//
//   - Two Stopwatch timestamp reads per call are the whole hot-path cost; no dictionary lookup,
//     closure or allocation is added on the query path.
//   - The window is TickManager.DoSingleTick, so time is accumulated only while the simulation
//     runs. Per-window counters reset after every 600-tick dump; the assertion ledgers and the fold
//     latch do not.
//
// Known limits:
//
//   - The sampled vanilla scan runs the same N-length loop the fast path replaced, so its elapsed
//     is not attributed to the index; the index cost is the Begin/End pair only.
//   - An in-place list element replacement that leaves count and both ends unchanged escapes the
//     source fingerprint; the probe can only compare whatever the vanilla scan returns.

using System;
using System.Diagnostics;
using System.Text;
using HarmonyLib;
using RimWorld;
using Verse;

namespace YaOpt.Helpers
{
	internal static class TaleLatestProbe
	{
		private const int WindowTicks = 600;
		private const int SampleMask = 0xFFF; // 1/4096 sampling of every query
		private const int NullMask = 0x3F; // 1/64 sampling of every null answer
		private const int KindSample = 0;
		private const int KindLoad = 1;
		private const int KindDrop = 2;
		private const int PendingDropRingSize = 8;

		private static readonly double PerMs = Stopwatch.Frequency / 1000.0;

		// Per-window measurement.
		private static long _calls;
		private static long _cachedAnswers;
		private static long _scannedAnswers;
		private static long _nullAnswers;
		private static long _nullSeen;
		private static long _totalTicks;
		private static long _maxTicks;
		private static long _samples;
		private static long _nullSamples;
		private static long _mismatches;
		private static int _windowTicks;

		// Assertion ledger. Cumulative for the session: a pending assertion must stay visible until it
		// is actually verified, which a per-window reset would hide.
		private static long _loadSeen;
		private static long _loadVerified;
		private static long _loadMismatches;
		private static long _dropSeen;
		private static long _dropVerified;
		private static long _dropMismatches;
		private static long _dropEvicted;
		private static long _rebuilds;
		private static long _tieChecks;
		private static long _negSlotChecks;
		private static long _negSlotFailures;

		// Outstanding assertion triggers: one pending load (a second load before any query leaves exactly
		// the same single unverified state), and a ring of drops so consecutive drops are not overwritten.
		private static bool _loadPending;
		private static readonly TaleDef[] _pendingDropDefs = new TaleDef[PendingDropRingSize];
		private static readonly Pawn[] _pendingDropPawns = new Pawn[PendingDropRingSize];
		private static int _pendingDropHead;
		private static int _pendingDropCount;

		private static bool _folded;

		/// <summary>Starts one query's timing frame. Called by the index on every lookup.</summary>
		internal static void Begin(out long startedAt)
		{
			startedAt = Stopwatch.GetTimestamp();
		}

		/// <summary>Assertion 1: the next query must be cross-checked, the index was just cleared.</summary>
		internal static void RecordLoad()
		{
			_loadSeen++;
			_loadPending = true;
		}

		/// <summary>Counts a rebuild, which is where assertion 1 and 2 answers are recomputed.</summary>
		internal static void RecordRebuild()
		{
			_rebuilds++;
		}

		/// <summary>Assertion 2: the next query for this key must be cross-checked.</summary>
		internal static void RecordSlotDrop(TaleDef def, Pawn pawn)
		{
			_dropSeen++;

			if (_pendingDropCount == PendingDropRingSize)
			{
				// The ring is full, so the oldest outstanding drop can no longer be verified. It stays in
				// dropUnchecked (seen - verified) instead of being silently forgotten.
				_dropEvicted++;
				_pendingDropHead = (_pendingDropHead + 1) % PendingDropRingSize;
				_pendingDropCount--;
			}

			var tail = (_pendingDropHead + _pendingDropCount) % PendingDropRingSize;
			_pendingDropDefs[tail] = def;
			_pendingDropPawns[tail] = pawn;
			_pendingDropCount++;
		}

		/// <summary>Assertion 4: a cached negative answer must lose to an Add of a matching tale.</summary>
		internal static void RecordNegativeSlotReplace(bool replaced)
		{
			_negSlotChecks++;
			if (replaced)
				return;

			_negSlotFailures++;
			Fold("a cached negative answer survived an Add of a matching tale");
		}

		/// <summary>Charges one finished lookup and runs the applicable cross-check.</summary>
		internal static void End(long startedAt, bool cached, TaleManager manager, TaleDef def, Pawn pawn,
			Tale indexed)
		{
			var elapsed = Stopwatch.GetTimestamp() - startedAt;
			if (elapsed < 0)
				elapsed = 0;

			_calls++;
			if (cached)
				_cachedAnswers++;
			else
				_scannedAnswers++;
			if (indexed == null)
			{
				_nullAnswers++;
				_nullSeen++;
			}
			_totalTicks += elapsed;
			if (elapsed > _maxTicks)
				_maxTicks = elapsed;

			// Assertion 1 fires on the first query after any clear, whatever the sampling rate.
			if (_loadPending)
			{
				_loadPending = false;
				_loadVerified++;
				Check(manager, def, pawn, indexed, KindLoad);
				return;
			}

			// Assertion 2 fires on the first query of each key that lost its slot owner.
			if (TryTakePendingDrop(def, pawn))
			{
				_dropVerified++;
				Check(manager, def, pawn, indexed, KindDrop);
				return;
			}

			if ((_calls & SampleMask) == 0)
			{
				Check(manager, def, pawn, indexed, KindSample);
				return;
			}

			// Every null answer gets a denser sample: the cached negative slot as well as the fresh scan.
			// The cached branch used to skip this and was covered only by the 1/4096 sample above.
			if (indexed == null && (_nullSeen & NullMask) == 0)
			{
				_nullSamples++;
				Check(manager, def, pawn, indexed, KindSample);
			}
		}

		/// <summary>
		/// Removes one pending drop with the same (def, pawn) key from the ring.
		/// </summary>
		/// <returns>True when such a drop was outstanding, i.e. this query is the one that has to verify
		/// the answer.</returns>
		private static bool TryTakePendingDrop(TaleDef def, Pawn pawn)
		{
			for (var i = 0; i < _pendingDropCount; i++)
			{
				var index = (_pendingDropHead + i) % PendingDropRingSize;
				if (_pendingDropDefs[index] != def || _pendingDropPawns[index] != pawn)
					continue;

				// Shift the younger entries down so the live range stays contiguous from the head.
				for (var j = i; j < _pendingDropCount - 1; j++)
				{
					var from = (_pendingDropHead + j + 1) % PendingDropRingSize;
					var to = (_pendingDropHead + j) % PendingDropRingSize;
					_pendingDropDefs[to] = _pendingDropDefs[from];
					_pendingDropPawns[to] = _pendingDropPawns[from];
				}

				_pendingDropCount--;
				var last = (_pendingDropHead + _pendingDropCount) % PendingDropRingSize;
				_pendingDropDefs[last] = null;
				_pendingDropPawns[last] = null;
				return true;
			}

			return false;
		}

		private static void Check(TaleManager manager, TaleDef def, Pawn pawn, Tale indexed, int kind)
		{
			var vanilla = VanillaScan(manager, def, pawn, out var ties);

			// Assertion 3 is enforced by the comparison itself; ties > 1 records that a tie population
			// was actually seen, so a passing run is not just a run that never met a tie.
			if (ties > 1)
				_tieChecks++;

			if (kind == KindSample)
				_samples++;

			if (ReferenceEquals(vanilla, indexed))
				return;

			_mismatches++;
			switch (kind)
			{
				case KindLoad:
					_loadMismatches++;
					break;
				case KindDrop:
					_dropMismatches++;
					break;
			}

			Fold((kind == KindLoad ? "first query after load"
					: kind == KindDrop ? "first query after the slot owner was removed"
					: "sampled query") +
				": index=" + Describe(indexed) + ", vanilla=" + Describe(vanilla));
		}

		/// <summary>
		/// Replicates the vanilla GetLatestTale scan verbatim for the cross-check, and reports how many
		/// entries tied at the winning age.
		/// </summary>
		private static Tale VanillaScan(TaleManager manager, TaleDef def, Pawn pawn, out int ties)
		{
			var list = manager.AllTalesListForReading;
			Tale best = null;
			var bestAge = 0;
			ties = 0;
			for (var i = 0; i < list.Count; i++)
			{
				var tale = list[i];
				if (tale?.def == null)
					continue;
				if (tale.def != def || tale.DominantPawn != pawn)
					continue;
				if (best == null)
				{
					best = tale;
					bestAge = tale.AgeTicks;
					ties = 1;
					continue;
				}

				if (tale.AgeTicks < bestAge)
				{
					best = tale;
					bestAge = tale.AgeTicks;
					ties = 1;
				}
				else if (tale.AgeTicks == bestAge)
				{
					ties++;
				}
			}
			return best;
		}

		/// <summary>Folds the index once: the option stops answering and vanilla takes over.</summary>
		private static void Fold(string detail)
		{
			if (_folded)
				return;
			_folded = true;
			TaleLatestIndex.Folded = true;
			YaOptMod.Warning("[YaOpt-TaleProbe] OptTaleIndex folded, answers now come from the vanilla scan: " +
				detail);
		}

		private static string Describe(Tale tale)
		{
			if (tale == null)
				return "<null>";
			return tale.def != null ? tale.def.defName + "@" + tale.date : "<no def>@" + tale.date;
		}

		/// <summary>Advances the 600-tick window and dumps the ledger when it closes.</summary>
		internal static void Tick(long frameTicks)
		{
			if (++_windowTicks < WindowTicks)
				return;
			_windowTicks = 0;
			Dump();
			Reset();
		}

		private static void Dump()
		{
			try
			{
				// A quiet window is skipped, but never one that still holds an unverified assertion: that
				// is exactly the case where "0 bad" would otherwise read as a pass.
				if (_calls == 0 && !_loadPending && _pendingDropCount == 0)
					return;

				var sb = new StringBuilder();
				sb.AppendLine("[YaOpt-TaleProbe] ===== window " + WindowTicks + " ticks =====");
				var ms = _totalTicks / PerMs;
				sb.AppendLine("[YaOpt-TaleProbe] QUERIES: " + _calls + ", cached=" + _cachedAnswers +
					", scanned=" + _scannedAnswers + ", null=" + _nullAnswers + ", " +
					Us(_totalTicks, _calls) + " us/call, max=" + Us(_maxTicks, 1) + " us, " +
					ms.ToString("F2") + " ms total");
				sb.AppendLine("[YaOpt-TaleProbe] SAMPLE: " + _samples + " sampled, " + _nullSamples +
					" null-answer sampled, mismatches=" + _mismatches);
				sb.AppendLine("[YaOpt-TaleProbe] ASSERT: load=" + _loadVerified + "/" + _loadSeen + " bad=" +
					_loadMismatches + ", loadUnchecked=" + (_loadSeen - _loadVerified) + " (pending=" +
					(_loadPending ? 1 : 0) + "), drop=" + _dropVerified + "/" + _dropSeen + " bad=" +
					_dropMismatches + ", dropUnchecked=" + (_dropSeen - _dropVerified) + " (pending=" +
					_pendingDropCount + ", evicted=" + _dropEvicted + "), ties=" + _tieChecks +
					", negSlot=" + _negSlotChecks + "/" + _negSlotFailures + " bad, rebuilds=" + _rebuilds +
					", folded=" + _folded);
				YaOptMod.Log(sb.ToString());
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("[YaOpt-TaleProbe] dump failed: " + ex);
			}
		}

		private static void Reset()
		{
			_calls = 0;
			_cachedAnswers = 0;
			_scannedAnswers = 0;
			_nullAnswers = 0;
			_nullSeen = 0;
			_totalTicks = 0;
			_maxTicks = 0;
			_samples = 0;
			_nullSamples = 0;
			_mismatches = 0;
			_windowTicks = 0;
		}

		private static string Us(long ticks, long calls)
		{
			return calls > 0 ? (ticks / PerMs * 1000.0 / calls).ToString("F2") : "0";
		}
	}

	/// <summary>Opens and closes the probe measurement window around the simulation tick.</summary>
	[HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
	internal static class Probe_TaleLatestWindow
	{
		static void Prefix(out long __state)
		{
			__state = Stopwatch.GetTimestamp();
		}

		static void Postfix(long __state)
		{
			if (__state == 0)
				return;
			TaleLatestProbe.Tick(Stopwatch.GetTimestamp() - __state);
		}
	}
}
#endif
