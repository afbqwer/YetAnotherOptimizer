using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace YaOpt.Bench
{
	/// <summary>
	/// One world object: its comp list, the plans a cache could build for it, and the stamp the
	/// production shape validates. One instance per object keeps every field read inside the timed loop
	/// dependent on the object, so nothing can be hoisted out.
	/// </summary>
	public sealed class WorldObjectSet
	{
		public List<BenchComp> comps;
		public ulong mask;
		public int[] indices;
		public BenchComp[] compact;
		public List<BenchComp> stampSource;
		public int stampVersion;
		public float sink;
	}

	/// <summary>
	/// A live comp: the override writes a field on itself, so the call has a side effect and neither the
	/// walk nor a whole per-object iteration can be hoisted or dropped by the JIT.
	/// </summary>
	public sealed class PaidComp : BenchComp
	{
		public int Value;

		public override void CompPostTick(ref float severityAdjustment)
		{
			Value++;
		}
	}

	/// <summary>One walk shape over a world of objects.</summary>
	public abstract class WorldObjectWalk
	{
		public WorldObjectSet[] world;

		public abstract void Run(int opsPerObject);
	}

	/// <summary>Vanilla <c>WorldObject.Tick</c>: re-reads <c>comps.Count</c> every iteration.</summary>
	public sealed class VanillaWorldObjectWalk : WorldObjectWalk
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Run(int opsPerObject)
		{
			var world = this.world;
			var acc = 0f;
			for (var r = 0; r < opsPerObject; r++)
			{
				for (var o = 0; o < world.Length; o++)
				{
					var comps = world[o].comps;
					var adjustment = 0f;
					for (var i = 0; i < comps.Count; i++)
						comps[i].CompPostTick(ref adjustment);
					acc += adjustment;
				}
			}
			world[0].sink = acc;
		}
	}

	/// <summary><c>ulong</c> mask: the index comes out of a register.</summary>
	public sealed class MaskWorldObjectWalk : WorldObjectWalk
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Run(int opsPerObject)
		{
			var world = this.world;
			var acc = 0f;
			for (var r = 0; r < opsPerObject; r++)
			{
				for (var o = 0; o < world.Length; o++)
				{
					var set = world[o];
					var comps = set.comps;
					var adjustment = 0f;
					var mask = set.mask;
					while (mask != 0)
					{
						var index = BitOperations.TrailingZeroCount(mask);
						if ((uint)index >= (uint)comps.Count)
							break;
						comps[index].CompPostTick(ref adjustment);
						mask &= mask - 1;
					}
					acc += adjustment;
				}
			}
			world[0].sink = acc;
		}
	}

	/// <summary>Ascending <c>int[]</c> of indices: one extra dependent load per hit.</summary>
	public sealed class IndexWorldObjectWalk : WorldObjectWalk
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Run(int opsPerObject)
		{
			var world = this.world;
			var acc = 0f;
			for (var r = 0; r < opsPerObject; r++)
			{
				for (var o = 0; o < world.Length; o++)
				{
					var set = world[o];
					var comps = set.comps;
					var indices = set.indices;
					var adjustment = 0f;
					for (var i = 0; i < indices.Length; i++)
					{
						var index = indices[i];
						if ((uint)index >= (uint)comps.Count)
							break;
						comps[index].CompPostTick(ref adjustment);
					}
					acc += adjustment;
				}
			}
			world[0].sink = acc;
		}
	}

	/// <summary>Compacted object array, without the stamp check: the walk cost on its own.</summary>
	public sealed class CompactWorldObjectWalk : WorldObjectWalk
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Run(int opsPerObject)
		{
			var world = this.world;
			var acc = 0f;
			for (var r = 0; r < opsPerObject; r++)
			{
				for (var o = 0; o < world.Length; o++)
				{
					var work = world[o].compact;
					var adjustment = 0f;
					for (var i = 0; i < work.Length; i++)
						work[i].CompPostTick(ref adjustment);
					acc += adjustment;
				}
			}
			world[0].sink = acc;
		}
	}

	/// <summary>
	/// The production shape: identity and version validation, then the compact walk. Both stamp fields
	/// are read off the object, which is what the injected field costs in the real body.
	/// </summary>
	public sealed class ProductionWorldObjectWalk : WorldObjectWalk
	{
		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
		private static extern ref int UVersion<T>(List<T> list);

		internal static int VersionOf(List<BenchComp> list) => UVersion(list);

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Run(int opsPerObject)
		{
			var world = this.world;
			var acc = 0f;
			for (var r = 0; r < opsPerObject; r++)
			{
				for (var o = 0; o < world.Length; o++)
				{
					var set = world[o];
					var comps = set.comps;
					if (!ReferenceEquals(set.stampSource, comps) ||
						set.stampVersion != UVersion(comps))
					{
						// Stand-in for the plan rebuild; never taken while the list is unchanged.
						acc += 0.5f;
						continue;
					}

					var work = set.compact;
					var adjustment = 0f;
					for (var i = 0; i < work.Length; i++)
						work[i].CompPostTick(ref adjustment);
					acc += adjustment;
				}
			}
			world[0].sink = acc;
		}
	}

	/// <summary>
	/// Prices the five shapes on the comp layouts vanilla world objects actually have: a settlement
	/// (5 comps, none overriding), a site (9 comps, 2 overriding through ImportantPawnComp), a fully
	/// live object, and the degenerate empty and single-comp cases. Only the walk is timed, so the
	/// differences are the addressing and dispatch costs.
	/// </summary>
	internal static class WorldObjectCompTickBench
	{
		private const int Samples = 9;
		private const long TargetObjectTicks = 30_000_000;
		private const int ObjectsPerWorld = 8;

		internal static void Run()
		{
			Console.WriteLine("world object tick walk (empty base CompTick, 8 objects, megamorphic call site)");
			Console.WriteLine(" comps live | vanilla   mask  index compact production   (ns per object-tick)");

			Measure(0, 0);
			Measure(1, 1);
			Measure(5, 0);
			Measure(5, 5);
			Measure(9, 2);
			Measure(9, 9);
		}

		private static void Measure(int n, int k)
		{
			var world = new WorldObjectSet[ObjectsPerWorld];
			for (var o = 0; o < world.Length; o++)
				world[o] = Build(n, k);

			var ops = (int)Math.Clamp(TargetObjectTicks / (n == 0 ? 1 : n), 20_000, 1_000_000);

			var walks = new WorldObjectWalk[]
			{
				new VanillaWorldObjectWalk { world = world },
				new MaskWorldObjectWalk { world = world },
				new IndexWorldObjectWalk { world = world },
				new CompactWorldObjectWalk { world = world },
				new ProductionWorldObjectWalk { world = world },
			};

			var results = new double[walks.Length];
			for (var s = 0; s < Samples; s++)
			{
				for (var w = 0; w < walks.Length; w++)
					results[w] += Sample(walks[w], ops) / world.Length;
			}
			for (var w = 0; w < results.Length; w++)
				results[w] /= Samples;

			Console.WriteLine(
				$"{n,6} {k,4} | {results[0],7:F2} {results[1],6:F2} {results[2],6:F2} " +
				$"{results[3],7:F2} {results[4],10:F2}");
		}

		/// <summary>Nanoseconds per object-tick over the whole world.</summary>
		private static double Sample(WorldObjectWalk walk, int opsPerObject)
		{
			var watch = Stopwatch.StartNew();
			walk.Run(opsPerObject);
			watch.Stop();
			return watch.Elapsed.TotalMilliseconds * 1_000_000.0 / opsPerObject;
		}

		/// <summary>
		/// Builds one comp list plus the three plans over it. Live comps are a distinct paid type and the
		/// rest rotate through five empty types, so the call site stays megamorphic for every shape.
		/// </summary>
		private static WorldObjectSet Build(int n, int k)
		{
			var comps = new List<BenchComp>(n);
			var indices = new int[k];
			var compact = new BenchComp[k];
			var mask = 0UL;
			var live = 0;

			for (var i = 0; i < n; i++)
			{
				var active = i < k;
				var comp = active
					? (BenchComp)new PaidComp()
					: (i % 5) switch
					{
						0 => (BenchComp)new EmptyComp(),
						1 => new EmptyCompB(),
						2 => new EmptyCompC(),
						3 => new EmptyCompD(),
						_ => new EmptyCompE(),
					};
				comps.Add(comp);

				if (!active)
					continue;

				mask |= 1UL << i;
				indices[live] = i;
				compact[live] = comp;
				live++;
			}

			return new WorldObjectSet
			{
				comps = comps,
				mask = mask,
				indices = indices,
				compact = compact,
				stampSource = comps,
				stampVersion = ProductionWorldObjectWalk.VersionOf(comps),
			};
		}
	}
}
