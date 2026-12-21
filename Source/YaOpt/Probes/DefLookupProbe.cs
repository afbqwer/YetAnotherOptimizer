#if YAOPT_DEF_LOOKUP_PROBE
// Diagnostic probe for OptDefLookupCache (Probes/DefLookupProbe.cs). Compiled only when the
// YAOPT_DEF_LOOKUP_PROBE symbol is set:
//
//   dotnet build Source/YaOpt.sln -c Release -p:YaOptDefLookupProbe=true
//
// A normal build leaves this file empty; keep the probe out of shipped assemblies.
//
// What is measured:
//
//   - ThingDef.AllRecipes during startup, split into three phases: before the index is built,
//     the [StaticConstructorOnStartup] constructor pass, and after the pass. For each phase:
//     total calls, vanilla cache hits vs full-database scans (cache miss on entry), foreign
//     answers that did not fill vanilla's cache, scan time and recipeUsers.Contains work.
//   - The callers that caused the vanilla scans, attributed by their first non-Verse/non-YaOpt
//     stack frame. A mod that warms AllRecipes for every ThingDef in a static constructor shows
//     up here by name, with its scan count and time.
//   - Index lifecycle: whether the option was enabled/applied, whether DefLookupIndex.Build
//     succeeded and how long it took, and how much PrefillAllRecipes actually had left to fill
//     when it finally ran after the constructor pass.
//
// The probe wraps ThingDef.AllRecipes with a [HarmonyPriority(Priority.First)] early patch so its
// timing brackets every other patch on the getter. It is diagnostic only and changes no results.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using HarmonyLib;
using Verse;

namespace YaOpt.Helpers
{
	internal static class DefLookupProbe
	{
		internal struct AllRecipesCall
		{
			public long Start;
			public bool CacheWasNull;
			public byte Phase;
			public string Caller;
			public long IndexServedAtStart;
		}

		private sealed class CallerStat
		{
			public int Scans;
			public long Ticks;
			public long RecipeChecks;
		}

		// 0 = before the index build, 1 = constructor pass, 2 = after the pass.
		private const int PhaseCount = 3;
		private const int MaxStackCaptures = 20000;
		private const int MaxCallerRows = 16;

		private static readonly double PerMs = Stopwatch.Frequency / 1000.0;
		private static readonly object Sync = new object();

		private static readonly long[] Calls = new long[PhaseCount];
		private static readonly long[] CacheHits = new long[PhaseCount];
		private static readonly long[] HitTicks = new long[PhaseCount];
		private static readonly long[] Scans = new long[PhaseCount];
		private static readonly long[] ScanTicks = new long[PhaseCount];
		private static readonly long[] MaxScanTicks = new long[PhaseCount];
		private static readonly long[] RecipeChecks = new long[PhaseCount];
		private static readonly long[] IndexServed = new long[PhaseCount];
		private static readonly long[] IndexServedTicks = new long[PhaseCount];
		private static readonly long[] ForeignAnswers = new long[PhaseCount];
		private static readonly Dictionary<string, CallerStat>[] Callers = CreateTables();
		private static readonly List<string>[] CallerOrder = CreateOrders();

		private static int _phase;
		private static bool _passStarted;
		private static bool _passEnded;
		private static long _passStartTimestamp;
		private static long _indexBuildMs = -1;
		private static int _stackCaptures;
		private static int _stackOverflow;
		private static long _indexServedTotal;

		private static int _prefillTotal;
		private static int _prefillCachedBefore;

		private static Dictionary<string, CallerStat>[] CreateTables()
		{
			var tables = new Dictionary<string, CallerStat>[PhaseCount];
			for (var i = 0; i < tables.Length; i++)
				tables[i] = new Dictionary<string, CallerStat>();
			return tables;
		}

		private static List<string>[] CreateOrders()
		{
			var orders = new List<string>[PhaseCount];
			for (var i = 0; i < orders.Length; i++)
				orders[i] = new List<string>();
			return orders;
		}

		/// <summary>
		/// Called from DefLookupCacheHelper.BuildAll once the startup build finished and the first
		/// constructor is about to run.
		/// </summary>
		internal static void OnBuildAll(string source)
		{
			lock (Sync)
			{
				// Only the startup build opens the constructor window; later builds (game load,
				// hot reload) happen after the pass and must not reset it.
				if (_passStarted)
					return;

				_passStarted = true;
				_passStartTimestamp = Stopwatch.GetTimestamp();
				_phase = 1;

				var options = YaOptGlobal.Settings.OptDefLookupCache;
				YaOptMod.Log("[YaOpt-DefLookupProbe] indexes built (" + source + "): option enabled=" +
					options.Enabled + ", applied=" + options.Applied + ", index built=" +
					DefLookupIndex.IsBuilt + ", build=" + _indexBuildMs + " ms, byDef=" +
					(DefLookupIndex.ByDef?.Count ?? 0) + ", usersByRecipe=" +
					(DefLookupIndex.UsersByRecipe?.Count ?? 0) + "; AllRecipes before build: " +
					FormatCounters(0));
			}
		}

		/// <summary>Called from DefLookupIndex.Build after a successful build.</summary>
		internal static void OnIndexBuilt(long milliseconds)
		{
			lock (Sync)
			{
				_indexBuildMs = milliseconds;
			}
		}

		/// <summary>
		/// Called from DefLookupCacheHelper.QueueRebuild right when the constructor pass reports its
		/// end, before the queued rebuild/prefill long event can run.
		/// </summary>
		internal static void OnConstructorPassEnd(string source)
		{
			string report = null;
			lock (Sync)
			{
				if (!_passStarted || _passEnded)
					return;

				_passEnded = true;
				_phase = 2;

				var wallTicks = Stopwatch.GetTimestamp() - _passStartTimestamp;
				var sb = new StringBuilder();
				sb.AppendLine("[YaOpt-DefLookupProbe] ===== constructor pass ended (" + source + ") =====");
				sb.AppendLine("[YaOpt-DefLookupProbe] index: built=" + DefLookupIndex.IsBuilt +
					", build=" + _indexBuildMs + " ms, byDef=" + (DefLookupIndex.ByDef?.Count ?? 0) +
					", usersByRecipe=" + (DefLookupIndex.UsersByRecipe?.Count ?? 0));
				sb.AppendLine("[YaOpt-DefLookupProbe] pass wall (index build end -> pass end): " +
					Ms(wallTicks) + " ms");
				sb.AppendLine("[YaOpt-DefLookupProbe] AllRecipes in constructor pass: " + FormatCounters(1));
				sb.AppendLine("[YaOpt-DefLookupProbe] AllRecipes before index build: " + FormatCounters(0));

				var defs = DefDatabase<ThingDef>.AllDefsListForReading;
				var cached = 0;
				for (var i = 0; i < defs.Count; i++)
				{
					if (defs[i].allRecipesCached != null)
						cached++;
				}
				sb.AppendLine("[YaOpt-DefLookupProbe] defs with allRecipesCached non-null at pass end: " +
					cached + "/" + defs.Count);

				if (DefLookupIndex.IsBuilt && Scans[1] > 0)
				{
					sb.AppendLine("[YaOpt-DefLookupProbe] NOTE: index is built, yet AllRecipes took " +
						Scans[1] + " vanilla full-database scan(s) during the constructor pass " +
						"(no fast path served them from the index).");
				}
				if (IndexServed[1] > 0)
				{
					sb.AppendLine("[YaOpt-DefLookupProbe] index served " + IndexServed[1] +
						" AllRecipes call(s) during the constructor pass.");
				}

				AppendCallers(sb, 1);
				if (_stackOverflow > 0)
					sb.AppendLine("[YaOpt-DefLookupProbe] stack capture limit hit, unattributed miss caller rows omitted: " +
						_stackOverflow);

				report = sb.ToString();
			}

			YaOptMod.Log(report);
		}

		/// <summary>Called from DefLookupIndex.PrefillAllRecipes before it starts.</summary>
		internal static long BeginPrefill()
		{
			lock (Sync)
			{
				var defs = DefDatabase<ThingDef>.AllDefsListForReading;
				_prefillTotal = defs.Count;
				_prefillCachedBefore = 0;
				for (var i = 0; i < defs.Count; i++)
				{
					if (defs[i].allRecipesCached != null)
						_prefillCachedBefore++;
				}

				return Stopwatch.GetTimestamp();
			}
		}

		/// <summary>Called from DefLookupIndex.PrefillAllRecipes after its loop (or early return).</summary>
		internal static void EndPrefill(long startedAt)
		{
			var elapsed = Stopwatch.GetTimestamp() - startedAt;
			string report;
			lock (Sync)
			{
				var defs = DefDatabase<ThingDef>.AllDefsListForReading;
				var cachedAfter = 0;
				for (var i = 0; i < defs.Count; i++)
				{
					if (defs[i].allRecipesCached != null)
						cachedAfter++;
				}

				var filled = cachedAfter - _prefillCachedBefore;
				report = "[YaOpt-DefLookupProbe] PrefillAllRecipes: indexBuilt=" + DefLookupIndex.IsBuilt +
					", defs=" + defs.Count + ", alreadyCachedBefore=" + _prefillCachedBefore +
					", filledByPrefill=" + filled + ", cachedAfter=" + cachedAfter +
					", elapsed=" + Ms(elapsed) + " ms";
			}

			YaOptMod.Log(report);
		}

		/// <summary>Called from DefLookupCacheHelper.RebuildAfterConstructors after the prefill.</summary>
		internal static void OnAfterConstructors()
		{
			string report = null;
			lock (Sync)
			{
				if (!_passStarted)
					return;

				var sb = new StringBuilder();
				sb.AppendLine("[YaOpt-DefLookupProbe] ===== after constructor pass =====");
				sb.AppendLine("[YaOpt-DefLookupProbe] AllRecipes after pass: " + FormatCounters(2));
				sb.AppendLine("[YaOpt-DefLookupProbe] AllRecipes total: calls=" +
					(Calls[0] + Calls[1] + Calls[2]) + ", hits=" +
					(CacheHits[0] + CacheHits[1] + CacheHits[2]) + ", index served=" +
					(IndexServed[0] + IndexServed[1] + IndexServed[2]) + ", vanilla scans=" +
					(Scans[0] + Scans[1] + Scans[2]) + ", foreign answers=" +
					(ForeignAnswers[0] + ForeignAnswers[1] + ForeignAnswers[2]));
				report = sb.ToString();
			}

			YaOptMod.Log(report);
		}

		internal static void NoteIndexServed()
		{
			lock (Sync)
			{
				_indexServedTotal++;
			}
		}

		/// <summary>Records one ThingDef.AllRecipes call at getter entry.</summary>
		internal static void BeginAllRecipes(bool cacheWasNull, out AllRecipesCall state)
		{
			long indexServedAtStart;
			lock (Sync)
			{
				indexServedAtStart = _indexServedTotal;
			}

			var phase = _phase;
			var start = Stopwatch.GetTimestamp();
			string caller = null;
			if (cacheWasNull)
			{
				bool capture;
				lock (Sync)
				{
					capture = _stackCaptures < MaxStackCaptures;
					if (capture)
						_stackCaptures++;
					else
						_stackOverflow++;
				}

				caller = capture ? CaptureCaller() : "(stack capture limit)";
			}

			state = new AllRecipesCall
			{
				Start = start,
				CacheWasNull = cacheWasNull,
				Phase = (byte)phase,
				Caller = caller,
				IndexServedAtStart = indexServedAtStart
			};
		}

		/// <summary>Records one ThingDef.AllRecipes result at getter exit.</summary>
		internal static void EndAllRecipes(ThingDef def, AllRecipesCall state)
		{
			var elapsed = Stopwatch.GetTimestamp() - state.Start;
			var phase = state.Phase;
			lock (Sync)
			{
				Calls[phase]++;
				if (!state.CacheWasNull)
				{
					CacheHits[phase]++;
					HitTicks[phase] += elapsed;
					return;
				}

				// Vanilla fills allRecipesCached when its own body ran. A cache miss that leaves it
				// null means a foreign patch (or no body) answered instead, not a vanilla scan.
				if (def.allRecipesCached == null)
				{
					ForeignAnswers[phase]++;
					return;
				}

				// Index served this call through the startup prefix: the cache was null at entry and
				// became non-null without a vanilla scan doing the work.
				if (_indexServedTotal != state.IndexServedAtStart)
				{
					IndexServed[phase]++;
					IndexServedTicks[phase] += elapsed;
					return;
				}

				Scans[phase]++;
				ScanTicks[phase] += elapsed;
				if (elapsed > MaxScanTicks[phase])
					MaxScanTicks[phase] = elapsed;

				var recipeCount = DefDatabase<RecipeDef>.DefCount;
				RecipeChecks[phase] += recipeCount;
				AddCaller(phase, state.Caller ?? "(unknown)", elapsed, recipeCount);
			}
		}

		private static void AddCaller(int phase, string caller, long elapsed, int recipeChecks)
		{
			var table = Callers[phase];
			if (!table.TryGetValue(caller, out var stat))
			{
				stat = new CallerStat();
				table[caller] = stat;
				CallerOrder[phase].Add(caller);
			}

			stat.Scans++;
			stat.Ticks += elapsed;
			stat.RecipeChecks += recipeChecks;
		}

		private static void AppendCallers(StringBuilder sb, int phase)
		{
			var order = CallerOrder[phase];
			if (order.Count == 0)
				return;

			var table = Callers[phase];
			order.Sort((a, b) => table[b].Ticks.CompareTo(table[a].Ticks));
			sb.AppendLine("[YaOpt-DefLookupProbe] constructor-pass scan callers:");
			var shown = Math.Min(order.Count, MaxCallerRows);
			for (var i = 0; i < shown; i++)
			{
				var stat = table[order[i]];
				var share = Scans[phase] > 0 ? stat.Scans * 100.0 / Scans[phase] : 0.0;
				sb.AppendLine("  " + order[i] + ": " + stat.Scans + " scan(s), " +
					Ms(stat.Ticks) + " ms, " + stat.RecipeChecks + " recipe check(s), " +
					share.ToString("F1") + "%");
			}

			if (order.Count > shown)
				sb.AppendLine("  ... and " + (order.Count - shown) + " more caller(s)");
		}

		private static string FormatCounters(int phase)
		{
			return "calls=" + Calls[phase] + ", cache hits=" + CacheHits[phase] +
				" (" + Ms(HitTicks[phase]) + " ms), index served=" + IndexServed[phase] +
				" (" + Ms(IndexServedTicks[phase]) + " ms), vanilla scans=" + Scans[phase] +
				" (" + Ms(ScanTicks[phase]) + " ms, max=" + Ms(MaxScanTicks[phase]) +
				" ms), foreign answers=" + ForeignAnswers[phase] +
				", recipeUsers checks=" + RecipeChecks[phase];
		}

		private static string CaptureCaller()
		{
			try
			{
				var trace = new StackTrace(0, false);
				for (var i = 0; i < trace.FrameCount; i++)
				{
					var method = trace.GetFrame(i)?.GetMethod();
					var type = method?.DeclaringType;
					if (type == null)
						continue;

					var fullName = type.FullName ?? type.Name;
					if (type == typeof(ThingDef))
						continue;
					if (fullName.StartsWith("YaOpt.", StringComparison.Ordinal) ||
						fullName.StartsWith("HarmonyLib.", StringComparison.Ordinal) ||
						fullName.StartsWith("System.", StringComparison.Ordinal))
						continue;

					var name = method.Name == ".cctor" ? "static ctor" : method.Name;
					return fullName + "." + name;
				}

				return "(unknown)";
			}
			catch (Exception ex)
			{
				return "(stack trace failed: " + ex.GetType().Name + ")";
			}
		}

		private static string Ms(long ticks)
		{
			return (ticks / PerMs).ToString("F2");
		}
	}

	/// <summary>
	/// Wraps ThingDef.AllRecipes so the probe sees every call, whether it came from the vanilla
	/// cache, the vanilla full-database scan, or a foreign patch.
	/// </summary>
	[EarlyPatch]
	[HarmonyPriority(Priority.First)]
	[HarmonyPatch(typeof(ThingDef), nameof(ThingDef.AllRecipes), MethodType.Getter)]
	internal static class Probe_ThingDefAllRecipes
	{
		private static bool Prepare()
		{
			YaOptMod.Log("[YaOpt-DefLookupProbe] ThingDef.AllRecipes probe installed");
			return true;
		}

		private static void Prefix(ThingDef __instance, out DefLookupProbe.AllRecipesCall __state)
		{
			DefLookupProbe.BeginAllRecipes(__instance.allRecipesCached == null, out __state);
		}

		private static void Postfix(ThingDef __instance, DefLookupProbe.AllRecipesCall __state)
		{
			DefLookupProbe.EndAllRecipes(__instance, __state);
		}
	}
}
#endif