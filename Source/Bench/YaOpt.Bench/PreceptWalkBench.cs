using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace YaOpt.Bench
{
	/// <summary>
	/// The live state one precept walk reads: the list, the precomputed plans, and the hit count.
	/// </summary>
	public sealed class PreceptSet
	{
		public List<BenchComp> precepts;
		public ulong singleMask;
		public ulong[] words;
		public int[] indices;
		public BenchComp[] compact;
		public int hits;
	}

	/// <summary>
	/// One walk shape. The whole op loop lives inside <see cref="Run"/> so the per-op virtual dispatch
	/// never lands in the measurement — only the walk itself does.
	/// </summary>
	public abstract class PreceptWalk
	{
		public PreceptSet set;
		public float sink;

		public abstract void Run(int ops);
	}

	/// <summary>Vanilla <c>for (i &lt; precepts.Count)</c>, re-reading Count every iteration.</summary>
	public sealed class VanillaPreceptWalk : PreceptWalk
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Run(int ops)
		{
			var precepts = set.precepts;
			var acc = 0f;
			for (var r = 0; r < ops; r++)
			{
				var adjustment = 0f;
				for (var i = 0; i < precepts.Count; i++)
					precepts[i].CompPostTick(ref adjustment);
				acc += adjustment;
			}
			sink = acc;
		}
	}

	/// <summary>Single <c>ulong</c> mask: the index comes out of a register.</summary>
	public sealed class SingleMaskPreceptWalk : PreceptWalk
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Run(int ops)
		{
			var precepts = set.precepts;
			var plan = set.singleMask;
			var acc = 0f;
			for (var r = 0; r < ops; r++)
			{
				var adjustment = 0f;
				var mask = plan;
				while (mask != 0)
				{
					var index = BitOperations.TrailingZeroCount(mask);
					if ((uint)index >= (uint)precepts.Count)
						break;
					precepts[index].CompPostTick(ref adjustment);
					mask &= mask - 1;
				}
				acc += adjustment;
			}
			sink = acc;
		}
	}

	/// <summary>Multi-word mask: same inner loop, one outer loop over the words.</summary>
	public sealed class MultiMaskPreceptWalk : PreceptWalk
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Run(int ops)
		{
			var precepts = set.precepts;
			var words = set.words;
			var acc = 0f;
			for (var r = 0; r < ops; r++)
			{
				var adjustment = 0f;
				for (var w = 0; w < words.Length; w++)
				{
					var mask = words[w];
					if (mask == 0)
						continue;
					var baseIndex = w << 6;
					while (mask != 0)
					{
						var index = baseIndex + BitOperations.TrailingZeroCount(mask);
						if ((uint)index >= (uint)precepts.Count)
							break;
						precepts[index].CompPostTick(ref adjustment);
						mask &= mask - 1;
					}
				}
				acc += adjustment;
			}
			sink = acc;
		}
	}

	/// <summary>Ascending <c>int[]</c> of indices: one extra dependent load per hit.</summary>
	public sealed class IndexPreceptWalk : PreceptWalk
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Run(int ops)
		{
			var precepts = set.precepts;
			var indices = set.indices;
			var count = indices.Length;
			var acc = 0f;
			for (var r = 0; r < ops; r++)
			{
				var adjustment = 0f;
				for (var i = 0; i < count; i++)
				{
					var index = indices[i];
					if ((uint)index >= (uint)precepts.Count)
						break;
					precepts[index].CompPostTick(ref adjustment);
				}
				acc += adjustment;
			}
			sink = acc;
		}
	}

	/// <summary>Compacted object array: what <c>PreceptTickCache</c> builds today.</summary>
	public sealed class CompactPreceptWalk : PreceptWalk
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Run(int ops)
		{
			var work = set.compact;
			var count = work.Length;
			var acc = 0f;
			for (var r = 0; r < ops; r++)
			{
				var adjustment = 0f;
				for (var i = 0; i < count; i++)
					work[i].CompPostTick(ref adjustment);
				acc += adjustment;
			}
			sink = acc;
		}
	}

	/// <summary>
	/// Prices the five shapes for <c>Ideo.IdeoTick</c> across the precept counts a modded ideoligion
	/// actually reaches. Only the walk is timed, so the differences are the addressing costs.
	/// </summary>
	internal static class PreceptWalkBench
	{
		private const int Samples = 9;
		private const long TargetCalls = 30_000_000;

		private static readonly int[] Counts = { 10, 20, 40, 64, 100, 200, 500 };

		internal static void Run()
		{
			Console.WriteLine("precept tick walk (empty base Tick, megamorphic call site)");
			foreach (var scattered in new[] { false, true })
			{
				Console.WriteLine();
				Console.WriteLine(scattered
					? "hits scattered across the list (real ideo layout)"
					: "hits contiguous at index 0 (the earlier, optimistic layout)");
				Console.WriteLine(" N    K  ratio | vanilla  single   multi    index  compact   (ns, per tick)");
				Console.WriteLine("              |          mask     mask");

				foreach (var n in Counts)
				{
					Measure(n, Math.Max(2, n / 10), "1/10", scattered);
					Measure(n, Math.Max(2, n / 2), "1/2", scattered);
				}

				Console.WriteLine("gate + walk, K=3 (a vanilla-sized ideo's tickable count)");
				Console.WriteLine(" N  | vanilla  single   multi    index  compact");
				foreach (var n in new[] { 10, 20, 40, 100 })
					Measure(n, 3, "k=3", scattered);
			}
		}

		private static void Measure(int n, int k, string label, bool scattered)
		{
			var set = Build(n, k, scattered);
			var ops = (int)Math.Clamp(TargetCalls / n, 20_000, 1_000_000);

			var bodies = new PreceptWalk[]
			{
				new VanillaPreceptWalk { set = set },
				new SingleMaskPreceptWalk { set = set },
				new MultiMaskPreceptWalk { set = set },
				new IndexPreceptWalk { set = set },
				new CompactPreceptWalk { set = set },
			};

			var results = new double[bodies.Length];
			for (var s = 0; s < Samples; s++)
			{
				for (var b = 0; b < bodies.Length; b++)
					results[b] += Sample(bodies[b], ops);
			}
			for (var b = 0; b < results.Length; b++)
				results[b] /= Samples;

			Console.WriteLine(
				$"{n,3} {k,4} {label,6} | {results[0],7:F2} {results[1],7:F2} {results[2],7:F2} " +
				$"{results[3],7:F2} {results[4],7:F2}");
		}

		private static double Sample(PreceptWalk body, int ops)
		{
			var sw = Stopwatch.StartNew();
			body.Run(ops);
			sw.Stop();
			if (body.sink == 42f)
				Console.Write(string.Empty);
			return sw.Elapsed.TotalMilliseconds * 1_000_000.0 / ops;
		}

		/// <summary>
		/// Builds one list plus the three plans over it. Non-ticking precepts are distinct empty types and
		/// ticking ones are a distinct paid type, so the call site stays megamorphic for every shape.
		/// </summary>
		private static PreceptSet Build(int n, int k, bool scattered)
		{
			var precepts = new List<BenchComp>(n);
			var words = new ulong[(n + 63) >> 6];
			var indices = new int[k];
			var compact = new BenchComp[k];
			var singleMask = 0UL;
			var hits = 0;

			// Scattered places the k hits evenly across the list; contiguous keeps them at the front,
			// which flatters every shape that walks an index list in order.
			for (var i = 0; i < n; i++)
			{
				var tickable = scattered
					? (long)i * k / n != (long)(i + 1) * k / n
					: i < k;
				var comp = tickable
					? new SeverityComp()
					: (i % 5) switch
					{
						0 => (BenchComp)new EmptyComp(),
						1 => new EmptyCompB(),
						2 => new EmptyCompC(),
						3 => new EmptyCompD(),
						_ => new EmptyCompE(),
					};
				precepts.Add(comp);

				if (!tickable)
					continue;

				if (i < 64)
					singleMask |= 1UL << i;
				words[i >> 6] |= 1UL << (i & 63);
				indices[hits] = i;
				compact[hits] = comp;
				hits++;
			}

			return new PreceptSet
			{
				precepts = precepts,
				singleMask = singleMask,
				words = words,
				indices = indices,
				compact = compact,
				hits = hits,
			};
		}
	}
}
