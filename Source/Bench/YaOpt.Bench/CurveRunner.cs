using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace YaOpt.Bench
{
	/// <summary>Empty comps of distinct types, so the vanilla call site stays megamorphic.</summary>
	public sealed class EmptyCompB : BenchComp
	{
	}

	/// <inheritdoc cref="EmptyCompB"/>
	public sealed class EmptyCompC : BenchComp
	{
	}

	/// <inheritdoc cref="EmptyCompB"/>
	public sealed class EmptyCompD : BenchComp
	{
	}

	/// <inheritdoc cref="EmptyCompB"/>
	public sealed class EmptyCompE : BenchComp
	{
	}

	/// <inheritdoc cref="EmptyCompB"/>
	public sealed class EmptyCompF : BenchComp
	{
	}

	/// <summary>Bare body: the floor of the sample loop itself.</summary>
	public sealed class BareHediff : BenchHediff
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTick()
		{
		}

		public override void PostTickInterval(int delta)
		{
		}
	}

	/// <summary>Pays the gate and nothing else, so the gate can be timed without a fallback body.</summary>
	public sealed class GateOnlyHediff : BenchHediff
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTick()
		{
			ModelCache.PostTick(this);
		}

		public override void PostTickInterval(int delta)
		{
		}
	}

	/// <summary>
	/// Walks a caller-supplied mask over the comp array with no gate and no fallback, so the mask
	/// loop can be compared against the vanilla <c>for</c> loop on the exact same calls.
	/// </summary>
	public sealed class MaskWalkHediff : BenchHediff
	{
		public ulong walkMask;

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTick()
		{
			var comps = this.comps;
			if (comps == null)
				return;

			var severityAdjustment = 0f;
			var mask = walkMask;
			while (mask != 0)
			{
				var index = System.Numerics.BitOperations.TrailingZeroCount(mask);
				if ((uint)index >= (uint)comps.Count)
					break;
				comps[index].CompPostTick(ref severityAdjustment);
				mask &= mask - 1;
			}
			if (severityAdjustment != 0f)
				severity += severityAdjustment;
		}

		public override void PostTickInterval(int delta)
		{
		}
	}

	/// <summary>
	/// Same call set as <see cref="MaskWalkHediff"/>, but addressed by an ascending index table. This is
	/// the shape that survives counts past 64 without holding references.
	/// </summary>
	public sealed class IndexWalkHediff : BenchHediff
	{
		public int[] walkIndex = System.Array.Empty<int>();
		public int walkCount;

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTick()
		{
			var comps = this.comps;
			if (comps == null)
				return;

			var severityAdjustment = 0f;
			var indices = walkIndex;
			var count = walkCount;
			for (var i = 0; i < count; i++)
			{
				var index = indices[i];
				if ((uint)index >= (uint)comps.Count)
					break;
				comps[index].CompPostTick(ref severityAdjustment);
			}
			if (severityAdjustment != 0f)
				severity += severityAdjustment;
		}

		public override void PostTickInterval(int delta)
		{
		}
	}

	/// <summary>Same call set again, addressed through a compacted reference array (today's precept shape).</summary>
	public sealed class RefWalkHediff : BenchHediff
	{
		public BenchComp[] walkRef = System.Array.Empty<BenchComp>();
		public int walkCount;

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTick()
		{
			var severityAdjustment = 0f;
			var refs = walkRef;
			var count = walkCount;
			for (var i = 0; i < count; i++)
				refs[i].CompPostTick(ref severityAdjustment);
			if (severityAdjustment != 0f)
				severity += severityAdjustment;
		}

		public override void PostTickInterval(int delta)
		{
		}
	}

	/// <summary>Distinct overriding type, so the mask loop stays megamorphic like Mono's call sites.</summary>
	public sealed class SeverityCompB : BenchComp
	{
		public override void CompPostTick(ref float severityAdjustment)
			=> severityAdjustment += 0.002f;

		public override void CompPostTickInterval(ref float severityAdjustment, int delta)
			=> severityAdjustment += 0.002f;
	}

	/// <inheritdoc cref="SeverityCompB"/>
	public sealed class SeverityCompC : BenchComp
	{
		public override void CompPostTick(ref float severityAdjustment)
			=> severityAdjustment += 0.003f;

		public override void CompPostTickInterval(ref float severityAdjustment, int delta)
			=> severityAdjustment += 0.003f;
	}

	/// <summary>
	/// Direct A/B sweep of the tick-cache gate, driven from <c>--curve</c>.
	/// </summary>
	/// <remarks>
	/// BenchmarkDotNet answers "how fast is this shape"; this answers "where does the shape flip",
	/// which needs dozens of (comp count, active count) pairs in one process. Samples interleave all
	/// four bodies round-robin so frequency drift hits them equally; each number is a median.
	/// Two comp-set styles are measured because it changes the answer: a set built from one empty type
	/// lets the JIT devirtualise the vanilla loop, which is the cheapest possible vanilla, while a set
	/// of distinct types keeps it megamorphic like the real game.
	/// </remarks>
	internal static class CurveRunner
	{
		private const int Samples = 15;
		private const int OpsPerSample = 1 << 20;

		private static readonly int[] CompCounts = { 1, 2, 3, 4, 6, 8, 12 };

		internal static void Run()
		{
			PatchOnce.Ensure();
			Warm();

			Table("homogeneous empties (vanilla at its cheapest)", polymorphic: false, distinctActive: false);
			Console.WriteLine();
			Table("distinct empty types (vanilla megamorphic, like the game)", polymorphic: true, distinctActive: false);
			Console.WriteLine();
			Table("all distinct, incl. the paid comps (Mono-like: neither loop devirtualises)",
				polymorphic: true, distinctActive: true);
			Console.WriteLine();
			Probes();
		}

		/// <summary>
		/// Separates the three things the curve table mixes together: the sample-loop floor, the gate,
		/// and the mask loop's own cost against the vanilla <c>for</c> loop on identical calls.
		/// </summary>
		private static void Probes()
		{
			Console.WriteLine("probes (8 distinct empty comps, nothing skippable)");
			Console.WriteLine("body                         ns");
			var full = BuildPlan(0);
			full.TickMask = 0xFFUL;
			full.TickCount = 8;

			var bodies = new (string Name, BenchHediff Body)[]
			{
				("bare (loop floor)", BenchSetup.Create<BareHediff>(full, BuildComps(8, 0, true, false))),
				("gate: 3 statics + call", BenchSetup.Create<GateOnlyHediff>(full, BuildComps(8, 0, true, false))),
				("gate: 1 static field", BenchSetup.Create<GateOneHediff>(full, BuildComps(8, 0, true, false))),
				("gate: folded constant", BenchSetup.Create<GateFoldedHediff>(full, BuildComps(8, 0, true, false))),
				("vanilla for-loop", BenchSetup.Create<VanillaHediff>(full, BuildComps(8, 0, true, false))),
				("free patch (declines)", BenchSetup.Create<FreePatchedHediff>(full, BuildComps(8, 0, true, false))),
				("free + decline byte", BenchSetup.Create<DeclineHediff>(full, BuildComps(8, 0, true, false))),
				("decline byte only", BenchSetup.Create<ByteOnlyHediff>(full, BuildComps(8, 0, true, false))),
				("bare mask walk", ProbeMaskWalk(full)),
			};

			var sink = 0f;
			foreach (var (name, body) in bodies)
			{
				var samples = new List<double>(Samples);
				for (var s = 0; s < Samples; s++)
					samples.Add(Sample(body, ref sink, OpsPerSample));
				Console.WriteLine($"{name,-28} {Median(samples),6:F2}");
			}

			LookupProbes();
			StructProbes();
		}

		/// <summary>
		/// Prices the two costs the ns column cannot show: the bytes the decline flags add to the injected
		/// state, and what a stale decline bit costs when it is wrong.
		/// </summary>
		private static void StructProbes()
		{
			var stamp = default(Stamp);
			Console.WriteLine();
			Console.WriteLine("injected state layout");
			Console.WriteLine($"stamp size {Unsafe.SizeOf<Stamp>()} B, " +
				$"source@{OffsetOf(ref stamp, ref stamp.Source)}, " +
				$"version@{OffsetOf(ref stamp, ref stamp.Version)}, " +
				$"declinePost@{OffsetOf(ref stamp, ref stamp.DeclinePost)}, " +
				$"declineInterval@{OffsetOf(ref stamp, ref stamp.DeclineInterval)}, " +
				$"plan@{OffsetOf(ref stamp, ref stamp.Plan)}");

			var plan = BuildPlan(2);
			var vanilla = BenchSetup.Create<VanillaHediff>(plan, BuildComps(12, 2, true, false));
			var fresh = BenchSetup.Create<DeclineHediff>(plan, BuildComps(12, 2, true, false));
			var stale = BenchSetup.Create<DeclineHediff>(plan, BuildComps(12, 2, true, false));
			stale.stamp.DeclinePost = 1;

			var sink = 0f;
			Console.WriteLine($"{"(12 comps, 2 tick) vanilla",-32} {MedianOnce(vanilla, ref sink),6:F2}");
			Console.WriteLine($"{"(12 comps, 2 tick) decline=0",-32} {MedianOnce(fresh, ref sink),6:F2}");
			Console.WriteLine($"{"(12 comps, 2 tick) stale decline=1",-32} {MedianOnce(stale, ref sink),6:F2}");
		}

		private static long OffsetOf<T>(ref Stamp stamp, ref T field)
			=> Unsafe.ByteOffset(ref Unsafe.As<Stamp, byte>(ref stamp), ref Unsafe.As<T, byte>(ref field));

		private static double MedianOnce(BenchHediff body, ref float sink)
		{
			var samples = new List<double>(Samples);
			for (var s = 0; s < Samples; s++)
				samples.Add(Sample(body, ref sink, OpsPerSample));
			return Median(samples);
		}

		private sealed class GateBox
		{
			internal bool Active;
			internal int Expiry;
		}

		private static GateBox _gateBox = new() { Active = true };

		/// <summary>
		/// Prices the three ways this repo stores a per-object cached answer: a field on the object, a
		/// dictionary hit, and a <see cref="ConditionalWeakTable{TKey,TValue}"/> hit.
		/// </summary>
		private static void LookupProbes()
		{
			Console.WriteLine();
			Console.WriteLine("per-object cached-answer lookup (1M ops, median of 15)");
			Console.WriteLine("shape                        ns");

			var key = new object();
			var table = new ConditionalWeakTable<object, GateBox>();
			table.Add(key, new GateBox { Active = true });
			var dict = new Dictionary<object, GateBox> { [key] = new GateBox { Active = true } };

			Console.WriteLine($"{"static field read",-28} {MeasureStatic(),6:F2}");
			Console.WriteLine($"{"dictionary hit",-28} {MeasureDict(dict, key),6:F2}");
			Console.WriteLine($"{"ConditionalWeakTable hit",-28} {MeasureTable(table, key),6:F2}");
		}

		private static double MeasureStatic()
		{
			var results = new List<double>(Samples);
			for (var s = 0; s < Samples; s++)
			{
				var sw = Stopwatch.StartNew();
				var acc = 0f;
				for (var i = 0; i < OpsPerSample; i++)
					acc += _gateBox.Active ? 1f : 0f;
				sw.Stop();
				results.Add(sw.Elapsed.TotalMilliseconds * 1_000_000.0 / OpsPerSample);
			}
			return Median(results);
		}

		private static double MeasureDict(Dictionary<object, GateBox> dict, object key)
		{
			var results = new List<double>(Samples);
			for (var s = 0; s < Samples; s++)
			{
				var sw = Stopwatch.StartNew();
				var acc = 0f;
				for (var i = 0; i < OpsPerSample; i++)
					acc += dict.TryGetValue(key, out var box) && box.Active ? 1f : 0f;
				sw.Stop();
				results.Add(sw.Elapsed.TotalMilliseconds * 1_000_000.0 / OpsPerSample);
			}
			return Median(results);
		}

		private static double MeasureTable(ConditionalWeakTable<object, GateBox> table, object key)
		{
			var results = new List<double>(Samples);
			for (var s = 0; s < Samples; s++)
			{
				var sw = Stopwatch.StartNew();
				var acc = 0f;
				for (var i = 0; i < OpsPerSample; i++)
					acc += table.TryGetValue(key, out var box) && box.Active ? 1f : 0f;
				sw.Stop();
				results.Add(sw.Elapsed.TotalMilliseconds * 1_000_000.0 / OpsPerSample);
			}
			return Median(results);
		}

		private static BenchHediff ProbeMaskWalk(Plan plan)
		{
			var body = BenchSetup.Create<MaskWalkHediff>(plan, BuildComps(8, 0, true, false));
			body.walkMask = 0xFFUL;
			return body;
		}

		/// <summary>
		/// Runs every body once before any measurement so tier-0 code and the first-call JIT of each
		/// comp layout never lands inside a sample.
		/// </summary>
		private static void Warm()
		{
			var plan = BuildPlan(2);
			var bodies = new BenchHediff[]
			{
				BenchSetup.Create<VanillaHediff>(plan, BuildComps(8, 2, polymorphic: true, distinctActive: false)),
				BenchSetup.Create<PatchedHediff>(plan, BuildComps(8, 2, polymorphic: true, distinctActive: false)),
				BenchSetup.Create<FreePatchedHediff>(plan, BuildComps(8, 2, polymorphic: true, distinctActive: false)),
				BenchSetup.Create<EarlyFreeHediff>(plan, BuildComps(8, 2, polymorphic: true, distinctActive: false)),
				BenchSetup.Create<CompactHediff>(plan, BuildComps(8, 2, polymorphic: true, distinctActive: false)),
				BenchSetup.Create<DeclineHediff>(plan, BuildComps(8, 2, polymorphic: true, distinctActive: false)),
			};

			var plan2 = BuildPlan(1);
			var bodies2 = new BenchHediff[]
			{
				BenchSetup.Create<VanillaHediff>(plan2, BuildComps(2, 1, polymorphic: false, distinctActive: false)),
				BenchSetup.Create<PatchedHediff>(plan2, BuildComps(2, 1, polymorphic: false, distinctActive: false)),
				BenchSetup.Create<FreePatchedHediff>(plan2, BuildComps(2, 1, polymorphic: false, distinctActive: false)),
				BenchSetup.Create<EarlyFreeHediff>(plan2, BuildComps(2, 1, polymorphic: false, distinctActive: false)),
				BenchSetup.Create<CompactHediff>(plan2, BuildComps(2, 1, polymorphic: false, distinctActive: false)),
				BenchSetup.Create<DeclineHediff>(plan2, BuildComps(2, 1, polymorphic: false, distinctActive: false)),
			};

			var sink = 0f;
			for (var round = 0; round < 6; round++)
			{
				for (var i = 0; i < bodies.Length; i++)
					Sample(bodies[i], ref sink, OpsPerSample / 4);
				for (var i = 0; i < bodies2.Length; i++)
					Sample(bodies2[i], ref sink, OpsPerSample / 4);
			}

			if (sink == 42f)
				Console.Write(string.Empty);
		}

		private static void Table(string title, bool polymorphic, bool distinctActive)
		{
			Console.WriteLine(title);
			Console.WriteLine("comps active skipped | vanilla   prefix        free          free+early    compact        free+decline");
			Console.WriteLine("                     | ns      ns     x      ns     x      ns     x      ns     x      ns     x");

			foreach (var comps in CompCounts)
			{
				for (var active = 0; active <= 2 && active <= comps; active++)
					Measure(comps, active, polymorphic, distinctActive);
			}
		}

		private static void Measure(int compCount, int activeCount, bool polymorphic, bool distinctActive)
		{
			var plan = BuildPlan(activeCount);

			var vanilla = BenchSetup.Create<VanillaHediff>(plan, BuildComps(compCount, activeCount, polymorphic, distinctActive));
			var prefix = BenchSetup.Create<PatchedHediff>(plan, BuildComps(compCount, activeCount, polymorphic, distinctActive));
			var free = BenchSetup.Create<FreePatchedHediff>(plan, BuildComps(compCount, activeCount, polymorphic, distinctActive));
			var early = BenchSetup.Create<EarlyFreeHediff>(plan, BuildComps(compCount, activeCount, polymorphic, distinctActive));
			var compact = BenchSetup.Create<CompactHediff>(plan, BuildComps(compCount, activeCount, polymorphic, distinctActive));
			var decline = BenchSetup.Create<DeclineHediff>(plan, BuildComps(compCount, activeCount, polymorphic, distinctActive));

			var results = new List<double>[6];
			for (var i = 0; i < results.Length; i++)
				results[i] = new List<double>(Samples);

			var sink = 0f;
			for (var s = 0; s < Samples; s++)
			{
				results[0].Add(Sample(vanilla, ref sink, OpsPerSample));
				results[1].Add(Sample(prefix, ref sink, OpsPerSample));
				results[2].Add(Sample(free, ref sink, OpsPerSample));
				results[3].Add(Sample(early, ref sink, OpsPerSample));
				results[4].Add(Sample(compact, ref sink, OpsPerSample));
				results[5].Add(Sample(decline, ref sink, OpsPerSample));
			}

			var v = Median(results[0]);
			var p = Median(results[1]);
			var f = Median(results[2]);
			var e = Median(results[3]);
			var c = Median(results[4]);
			var d = Median(results[5]);
			Console.WriteLine(
				$"{compCount,5} {activeCount,6} {compCount - activeCount,7} | " +
				$"{v,6:F2}  {p,5:F2} {p / v,5:F2}  {f,6:F2} {f / v,5:F2}  {e,6:F2} {e / v,5:F2}  {c,6:F2} {c / v,5:F2}  {d,6:F2} {d / v,5:F2}");
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static double Sample(BenchHediff hediff, ref float sink, int ops)
		{
			var sw = Stopwatch.StartNew();
			var acc = 0f;
			for (var i = 0; i < ops; i++)
			{
				hediff.severity = 0f;
				hediff.PostTick();
				acc += hediff.severity;
			}
			sw.Stop();
			sink += acc;
			return sw.Elapsed.TotalMilliseconds * 1_000_000.0 / ops;
		}

		private static BenchComp[] BuildComps(int compCount, int activeCount, bool polymorphic, bool distinctActive)
		{
			var comps = new BenchComp[compCount];
			for (var i = 0; i < compCount; i++)
			{
				if (i < activeCount)
				{
					comps[i] = distinctActive
						? (i % 3) switch
						{
							0 => new SeverityComp(),
							1 => new SeverityCompB(),
							_ => new SeverityCompC(),
						}
						: new SeverityComp();
					continue;
				}

				comps[i] = !polymorphic
					? new EmptyComp()
					: (i % 5) switch
					{
						0 => new EmptyCompB(),
						1 => new EmptyCompC(),
						2 => new EmptyCompD(),
						3 => new EmptyCompE(),
						_ => new EmptyCompF(),
					};
			}

			return comps;
		}

		private static Plan BuildPlan(int activeCount)
		{
			ulong mask = 0UL;
			for (var i = 0; i < activeCount; i++)
				mask |= 1UL << i;
			return new Plan
			{
				TickMask = mask,
				TickCount = activeCount,
				IntervalMask = mask,
				IntervalCount = activeCount,
			};
		}

		private static double Median(List<double> values)
		{
			values.Sort();
			return values[values.Count / 2];
		}
	}
}
