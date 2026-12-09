using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace YaOpt.Bench
{
	/// <summary>
	/// One cached instance: what a hediff or a thing would hold under each plan shape.
	/// <see cref="comps"/> stands in for <c>List&lt;T&gt;._items</c> so the walk pays the same indirection.
	/// </summary>
	public sealed class WalkInstance
	{
		public BenchComp[] comps;
		public BenchComp[] compact;
		public ulong mask;
	}

	/// <summary>
	/// Answers two questions the single-instance tables cannot: what one small array actually costs to
	/// allocate, and whether an inline mask or a per-instance array survives a large working set.
	/// </summary>
	internal static class LocalityBench
	{
		private const int Samples = 9;
		private const int CompCount = 12;
		private const int Hits = 3;

		internal static void Run()
		{
			AllocationProbe();

			Console.WriteLine();
			Console.WriteLine("walk cost vs working set (12 comps, 3 tickable, per-instance plan)");
			Console.WriteLine("   set |  mask   array   delta   (ns per instance tick)");
			foreach (var count in new[] { 1, 64, 1024, 4096, 16384 })
				Measure(count);
		}

		/// <summary>
		/// Prices the one-time allocation the per-instance array shape needs. Each array is stored into a
		/// ring so it cannot be stack-allocated away, which is what made the first version of this probe
		/// report 0.2 ns.
		/// </summary>
		private static void AllocationProbe()
		{
			const int N = 1_000_000;
			var ring = new BenchComp[1024][];
			var sink = 0L;

			for (var i = 0; i < 4096; i++)
			{
				ring[i & 1023] = new BenchComp[3];
				sink += ring[i & 1023].Length;
			}

			var results = new double[Samples];
			for (var s = 0; s < Samples; s++)
			{
				var sw = Stopwatch.StartNew();
				for (var i = 0; i < N; i++)
				{
					ring[i & 1023] = new BenchComp[3];
					sink += ring[i & 1023].Length;
				}
				sw.Stop();
				results[s] = sw.Elapsed.TotalMilliseconds * 1_000_000.0 / N;
			}
			Array.Sort(results);

			Console.WriteLine("per-instance array allocation (escaped into a ring)");
			Console.WriteLine($"new BenchComp[3]: {results[Samples / 2],6:F1} ns, " +
				$"{24 + 8 * 3} B (sink {sink & 1})");
		}

		private static void Measure(int setSize)
		{
			var set = Build(setSize);
			// Keep the number of instance visits constant so the samples stay comparable.
			var ops = Math.Clamp(30_000_000 / setSize, 2_000, 1_000_000);

			var maskBody = new MaskSetWalk { set = set };
			var arrayBody = new ArraySetWalk { set = set };

			var mask = 0.0;
			var array = 0.0;
			for (var s = 0; s < Samples; s++)
			{
				mask += Sample(maskBody, ops, setSize);
				array += Sample(arrayBody, ops, setSize);
			}
			mask /= Samples;
			array /= Samples;

			Console.WriteLine($"{setSize,6} |{mask,6:F2} {array,6:F2} {array - mask,7:F2}");
		}

		private static double Sample(SetWalk body, int ops, int setSize)
		{
			var sw = Stopwatch.StartNew();
			body.Run(ops);
			sw.Stop();
			if (body.sink == 42f)
				Console.Write(string.Empty);
			return sw.Elapsed.TotalMilliseconds * 1_000_000.0 / ops / setSize;
		}

		public abstract class SetWalk
		{
			public WalkInstance[] set;
			public float sink;
			public abstract void Run(int ops);
		}

		/// <summary>Mask lives inline in the instance; the walk indexes that instance's own comp array.</summary>
		public sealed class MaskSetWalk : SetWalk
		{
			[MethodImpl(MethodImplOptions.NoInlining)]
			public override void Run(int ops)
			{
				var set = this.set;
				var count = set.Length;
				var acc = 0f;
				for (var r = 0; r < ops; r++)
				{
					for (var i = 0; i < count; i++)
					{
						var instance = set[i];
						var comps = instance.comps;
						var mask = instance.mask;
						var adjustment = 0f;
						while (mask != 0)
						{
							var index = BitOperations.TrailingZeroCount(mask);
							if ((uint)index >= (uint)comps.Length)
								break;
							comps[index].CompPostTick(ref adjustment);
							mask &= mask - 1;
						}
						acc += adjustment;
					}
				}
				sink = acc;
			}
		}

		/// <summary>Per-instance array of the hit comps: one extra heap object per instance.</summary>
		public sealed class ArraySetWalk : SetWalk
		{
			[MethodImpl(MethodImplOptions.NoInlining)]
			public override void Run(int ops)
			{
				var set = this.set;
				var count = set.Length;
				var acc = 0f;
				for (var r = 0; r < ops; r++)
				{
					for (var i = 0; i < count; i++)
					{
						var work = set[i].compact;
						var adjustment = 0f;
						for (var j = 0; j < work.Length; j++)
							work[j].CompPostTick(ref adjustment);
						acc += adjustment;
					}
				}
				sink = acc;
			}
		}

		private static WalkInstance[] Build(int setSize)
		{
			var set = new WalkInstance[setSize];
			for (var i = 0; i < setSize; i++)
			{
				var comps = new BenchComp[CompCount];
				var compact = new BenchComp[Hits];
				var mask = 0UL;
				for (var j = 0; j < CompCount; j++)
				{
					comps[j] = (j % 5) switch
					{
						0 => (BenchComp)new EmptyComp(),
						1 => new EmptyCompB(),
						2 => new EmptyCompC(),
						3 => new EmptyCompD(),
						_ => new EmptyCompE(),
					};
				}
				for (var j = 0; j < Hits; j++)
				{
					var paid = new SeverityComp();
					comps[j] = paid;
					compact[j] = paid;
					mask |= 1UL << j;
				}

				set[i] = new WalkInstance { comps = comps, compact = compact, mask = mask };
			}
			return set;
		}
	}
}
