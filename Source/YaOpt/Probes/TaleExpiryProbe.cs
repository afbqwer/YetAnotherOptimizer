#if YAOPT_TALE_PROBE
// Diagnostic probe for OptTaleExpiryGate (Probes/TaleExpiryProbe.cs). Compiled only when the
// YAOPT_TALE_PROBE symbol is set:
//
//   dotnet build Source/YaOpt.sln -c Release -p:YaOptTaleProbe=true
//
// A normal build leaves this file empty; keep the probe out of shipped assemblies.
//
// What is measured:
//
//   - Decisions split into passed rounds (vanilla scan ran) and skipped rounds (gate held).
//   - Recompute count, per-recompute elapsed and worst-case elapsed.
//   - Actual tales removed this window, derived from the tales.Count difference around vanilla.
//   - A 1/64 sample of skipped rounds, cross-checked against a full vanilla Expired scan: if the vanilla
//     scan would have removed anything, the round is a mismatch. The mismatch count must be 0.
//
// Accounting rules:
//
//   - The gate hot path reads TicksAbs and does two integer comparisons; only the decision counters
//     and the sampled scan are added here.
//   - The window is TickManager.DoSingleTick, so time is accumulated only while the simulation runs.
//     Counters reset after every 600-tick dump.
//
// Known limits:
//
//   - The sampled vanilla scan runs the same N-length loop the gate skipped, so its elapsed is not
//     attributed to the gate; the gate cost is the Begin/End recompute pair only.
//   - The count-diff deletion accounting cannot tell a removal from a same-count in-place replacement;
//     vanilla only ever removes entries, so the gap is theoretical.

using System;
using System.Diagnostics;
using System.Text;
using HarmonyLib;
using RimWorld;
using Verse;

namespace YaOpt.Helpers
{
	internal static class TaleExpiryProbe
	{
		private const int WindowTicks = 600;
		private const long SampleMask = 0x3F; // 1/64 sampling on skipped rounds.

		private static readonly double PerMs = Stopwatch.Frequency / 1000.0;

		private static long _decisions;
		private static long _passed;
		private static long _skipped;
		private static long _recomputes;
		private static long _recomputeTicks;
		private static long _recomputeMax;
		private static long _deleted;
		private static long _samples;
		private static long _mismatches;
		private static int _windowTicks;

		/// <summary>Starts one recompute's timing frame. Called by the gate on every rebuild.</summary>
		internal static void BeginRecompute(out long startedAt)
		{
			startedAt = Stopwatch.GetTimestamp();
		}

		/// <summary>Charges one finished recompute.</summary>
		internal static void EndRecompute(long startedAt)
		{
			var elapsed = Stopwatch.GetTimestamp() - startedAt;
			if (elapsed < 0)
				elapsed = 0;
			_recomputes++;
			_recomputeTicks += elapsed;
			if (elapsed > _recomputeMax)
				_recomputeMax = elapsed;
		}

		/// <summary>Charges one gate decision; samples skipped rounds against the vanilla scan.</summary>
		internal static void RecordDecision(bool passed, TaleManager manager)
		{
			_decisions++;
			if (passed)
			{
				_passed++;
				return;
			}

			_skipped++;
			if ((_skipped & SampleMask) == 0)
			{
				_samples++;
				if (VanillaExpiredCount(manager) != 0)
					_mismatches++;
			}
		}

		/// <summary>Records tales removed around a vanilla round, from the pre/post count difference.</summary>
		/// <remarks>
		/// The patch hands over its own static flag instead of an encoded <c>__state</c>, because GPP's
		/// timing pair on the same method shares that local (see the patch's remarks).
		/// </remarks>
		internal static void RecordDeletions(bool passed, int before, int after)
		{
			if (!passed)
				return;

			var removed = before - after;
			if (removed > 0)
				_deleted += removed;
		}

		/// <summary>Replicates the vanilla Expired check verbatim for the sampled cross-check.</summary>
		private static int VanillaExpiredCount(TaleManager manager)
		{
			var list = manager.AllTalesListForReading;
			var n = 0;
			for (var i = 0; i < list.Count; i++)
			{
				var tale = list[i];
				// Def-less entries are pruned by vanilla PostLoadInit (TaleManager.cs 22-29); the gate
				// skips them too, so the reference count must skip them or the cross-check would drift.
				if (tale?.def == null)
					continue;
				if (!tale.Unused)
					continue;
				if (tale.def.type != TaleType.Expirable)
					continue;
				if ((float)tale.AgeTicks > tale.def.expireDays * 60000f)
					n++;
			}
			return n;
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
				if (_decisions == 0)
					return;

				var sb = new StringBuilder();
				sb.AppendLine("[YaOpt-TaleExpiryProbe] ===== window " + WindowTicks + " ticks =====");
				sb.AppendLine("[YaOpt-TaleExpiryProbe] TICKS: decisions=" + _decisions +
					", passed=" + _passed + ", skipped=" + _skipped +
					" (" + (_decisions > 0 ? _skipped * 100.0 / _decisions : 0).ToString("F1") + "%)");
				sb.AppendLine("[YaOpt-TaleExpiryProbe] RECALC: " + _recomputes + " recomputes, " +
					Us(_recomputeTicks, _recomputes) + " us/recalc, max=" + Us(_recomputeMax, 1) + " us");
				sb.AppendLine("[YaOpt-TaleExpiryProbe] DELETED: " + _deleted + " tales removed this window");
				sb.AppendLine("[YaOpt-TaleExpiryProbe] SAMPLE: " + _samples + " skipped rounds sampled, mismatches=" + _mismatches);
				YaOptMod.Log(sb.ToString());
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("[YaOpt-TaleExpiryProbe] dump failed: " + ex);
			}
		}

		private static void Reset()
		{
			_decisions = 0;
			_passed = 0;
			_skipped = 0;
			_recomputes = 0;
			_recomputeTicks = 0;
			_recomputeMax = 0;
			_deleted = 0;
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
	internal static class Probe_TaleExpiryWindow
	{
		static void Prefix(out long __state)
		{
			__state = Stopwatch.GetTimestamp();
		}

		static void Postfix(long __state)
		{
			if (__state == 0)
				return;
			TaleExpiryProbe.Tick(Stopwatch.GetTimestamp() - __state);
		}
	}
}
#endif
