#if YAOPT_TALE_PROBE
// Diagnostic probe for OptTaleCullWatermark (Probes/TaleCullProbe.cs). Compiled only when the
// YAOPT_TALE_PROBE symbol is set:
//
//   dotnet build Source/YaOpt.sln -c Release -p:YaOptTaleProbe=true
//
// A normal build leaves this file empty; keep the probe out of shipped assemblies.
//
// What is measured:
//
//   - Add check count: one watermark comparison per Add, against the vanilla whole-list scan per Add.
//     Batch cull count is roughly checks / batch, showing the scan cadence drops to 1/batch.
//   - Per-batch traversal scale (list size walked by the single collect pass) and elapsed, worst case.
//   - Peak tales list length.
//   - Post-cull unused-volatile count cross-check: it must be exactly Low; mismatches must be 0.
//
// Accounting rules:
//
//   - The Add hot path records an integer count and updates the peak length; no allocation, closure or
//     Stopwatch read is added there. Timing wraps only the batch cull collect pass.
//   - The window is TickManager.DoSingleTick, so time accumulates only while the simulation runs.
//     Counters reset after every 600-tick dump.

using System;
using System.Diagnostics;
using System.Text;
using HarmonyLib;
using RimWorld;
using Verse;

namespace YaOpt.Helpers
{
	internal static class TaleCullProbe
	{
		private const int WindowTicks = 600;

		private static readonly double PerMs = Stopwatch.Frequency / 1000.0;

		private static long _addChecks;
		private static long _batchCulls;
		private static long _scanTotal;
		private static long _maxListCount;
		private static long _batchTicks;
		private static long _batchMax;
		private static long _postCullMismatches;
		private static int _windowTicks;

		/// <summary>Records one Add watermark check and updates the peak list length.</summary>
		internal static void RecordAddCheck(int listCount)
		{
			_addChecks++;
			if (listCount > _maxListCount)
				_maxListCount = listCount;
		}

		/// <summary>Starts one batch cull's timing frame.</summary>
		internal static void BeginBatch(out long startedAt)
		{
			startedAt = Stopwatch.GetTimestamp();
		}

		/// <summary>Charges one finished batch cull and runs the post-cull unused-volatile cross-check.</summary>
		internal static void EndBatch(long startedAt, int scanCount, TaleManager manager, int low)
		{
			var elapsed = Stopwatch.GetTimestamp() - startedAt;
			if (elapsed < 0)
				elapsed = 0;

			_batchCulls++;
			_scanTotal += scanCount;
			_batchTicks += elapsed;
			if (elapsed > _batchMax)
				_batchMax = elapsed;

			// Post-cull: unused volatile tales must be exactly Low (no more removed than the excess).
			var list = manager.AllTalesListForReading;
			var n = 0;
			for (var i = 0; i < list.Count; i++)
			{
				var tale = list[i];
				// Mirrors the batch loop's guard: def-less strays are outside vanilla's population.
				if (tale?.def == null)
					continue;
				if (tale.def.type == TaleType.Volatile && tale.Unused)
					n++;
			}
			if (n != low)
				_postCullMismatches++;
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
				if (_addChecks == 0 && _batchCulls == 0)
					return;

				var sb = new StringBuilder();
				sb.AppendLine("[YaOpt-TaleCullProbe] ===== window " + WindowTicks + " ticks =====");
				sb.AppendLine("[YaOpt-TaleCullProbe] ADD CHECKS: " + _addChecks + ", batch culls=" + _batchCulls +
					(_addChecks > 0 && _batchCulls > 0 ?
						", cadence=" + ((double)_addChecks / _batchCulls).ToString("F1") + " checks/cull" : ""));
				sb.AppendLine("[YaOpt-TaleCullProbe] BATCH: " + _batchCulls + " culls, walk " +
					Us(_scanTotal, _batchCulls) + " tales/cull, " + Us(_batchTicks, _batchCulls) +
					" us/cull, max=" + Us(_batchMax, 1) + " us");
				sb.AppendLine("[YaOpt-TaleCullProbe] LIST PEAK: " + _maxListCount + " tales");
				sb.AppendLine("[YaOpt-TaleCullProbe] POST-CULL CHECK: unused volatile must equal Low; mismatches=" + _postCullMismatches);
				YaOptMod.Log(sb.ToString());
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("[YaOpt-TaleCullProbe] dump failed: " + ex);
			}
		}

		private static void Reset()
		{
			_addChecks = 0;
			_batchCulls = 0;
			_scanTotal = 0;
			_maxListCount = 0;
			_batchTicks = 0;
			_batchMax = 0;
			_postCullMismatches = 0;
			_windowTicks = 0;
		}

		private static string Us(long ticks, long calls)
		{
			return calls > 0 ? (ticks / PerMs * 1000.0 / calls).ToString("F2") : "0";
		}
	}

	/// <summary>Opens and closes the probe measurement window around the simulation tick.</summary>
	[HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
	internal static class Probe_TaleCullWindow
	{
		static void Prefix(out long __state)
		{
			__state = Stopwatch.GetTimestamp();
		}

		static void Postfix(long __state)
		{
			if (__state == 0)
				return;
			TaleCullProbe.Tick(Stopwatch.GetTimestamp() - __state);
		}
	}
}
#endif
