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
//   - Call count, hit rate and per-call elapsed of TaleLatestIndex.TryGetLatest.
//   - A 1/4096 sample cross-checked against a full vanilla scan of AllTalesListForReading,
//     replicating the original GetLatestTale comparison (def reference ==, DominantPawn reference
//     ==, strict AgeTicks <, tie keeps the list-earlier tale). The mismatch count must be 0.
//
// Accounting rules:
//
//   - Two Stopwatch timestamp reads per call are the whole hot-path cost; no dictionary lookup,
//     closure or allocation is added on the query path.
//   - The window is TickManager.DoSingleTick, so time is accumulated only while the simulation
//     runs. Counters reset after every 600-tick dump.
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
		private const int SampleMask = 0xFFF; // 1/4096 sampling

		private static readonly double PerMs = Stopwatch.Frequency / 1000.0;

		private static long _calls;
		private static long _hits;
		private static long _totalTicks;
		private static long _maxTicks;
		private static long _samples;
		private static long _mismatches;
		private static int _windowTicks;

		/// <summary>Starts one query's timing frame. Called by the index on every lookup.</summary>
		internal static void Begin(out long startedAt)
		{
			startedAt = Stopwatch.GetTimestamp();
		}

		/// <summary>Charges one finished lookup and runs the sampled vanilla cross-check.</summary>
		internal static void End(long startedAt, bool hit, TaleManager manager, TaleDef def, Pawn pawn, Tale indexed)
		{
			var elapsed = Stopwatch.GetTimestamp() - startedAt;
			if (elapsed < 0)
				elapsed = 0;

			_calls++;
			if (hit)
				_hits++;
			_totalTicks += elapsed;
			if (elapsed > _maxTicks)
				_maxTicks = elapsed;

			if ((_calls & SampleMask) == 0)
			{
				_samples++;
				var vanilla = VanillaScan(manager, def, pawn);
				if (!ReferenceEquals(vanilla, indexed))
					_mismatches++;
			}
		}

		/// <summary>Replicates the vanilla GetLatestTale scan verbatim for the sampled cross-check.</summary>
		private static Tale VanillaScan(TaleManager manager, TaleDef def, Pawn pawn)
		{
			var list = manager.AllTalesListForReading;
			Tale best = null;
			var bestAge = 0;
			for (var i = 0; i < list.Count; i++)
			{
				var tale = list[i];
				if (tale.def == def && tale.DominantPawn == pawn && (best == null || tale.AgeTicks < bestAge))
				{
					best = tale;
					bestAge = tale.AgeTicks;
				}
			}
			return best;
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
				if (_calls == 0)
					return;

				var sb = new StringBuilder();
				sb.AppendLine("[YaOpt-TaleProbe] ===== window " + WindowTicks + " ticks =====");
				var ms = _totalTicks / PerMs;
				sb.AppendLine("[YaOpt-TaleProbe] QUERIES: " + _calls + ", hits=" + _hits +
					" (" + (_calls > 0 ? _hits * 100.0 / _calls : 0).ToString("F1") + "%), " +
					Us(_totalTicks, _calls) + " us/call, max=" + Us(_maxTicks, 1) + " us, " +
					ms.ToString("F2") + " ms total");
				sb.AppendLine("[YaOpt-TaleProbe] SAMPLE: " + _samples + " sampled, mismatches=" + _mismatches);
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
			_hits = 0;
			_totalTicks = 0;
			_maxTicks = 0;
			_samples = 0;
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
