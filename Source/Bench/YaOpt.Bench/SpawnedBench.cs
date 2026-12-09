using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace YaOpt.Bench
{
	/// <summary>
	/// Prices the <c>Thing.Spawned</c> replacement against vanilla. Run with <c>--spawned</c>.
	/// </summary>
	/// <remarks>
	/// Vanilla's getter is 117 bytes of IL (the interpolated-string error branch dominates), so it
	/// never inlines. The replacement is a 7-byte stub calling an AggressiveInlining body whose cold
	/// paths are NoInlining. Unlike the tick-read rewrite, this removes a call instead of adding one.
	/// </remarks>
	internal static class SpawnedBench
	{
		private const int Samples = 9;
		private const int Rounds = 20_000_000;

		private static long _sink;
		private static readonly List<int> Maps = new List<int> { 1, 2, 3 };
		private static readonly bool GateActive = true;
		private static FakeThing _thing;

		private sealed class FakeThing
		{
			public sbyte mapIndexOrState;
		}

		internal static void Run()
		{
			_thing = new FakeThing { mapIndexOrState = 1 };

			Console.WriteLine("Thing.Spawned microbenchmark (ns per read, lower is better)");
			Console.WriteLine();
			Console.WriteLine("  vanilla (117 B IL, no inline)  " + Measure(ReadVanilla).ToString("0.000"));
			Console.WriteLine("  replacement (inlined hot path) " + Measure(ReadReplacement).ToString("0.000"));
			Console.WriteLine("  inlined vanilla body           " + Measure(ReadVanillaInline).ToString("0.000"));
			Console.WriteLine("  (sink " + _sink + ")");
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static void Mutate(int value)
		{
			_thing.mapIndexOrState = (sbyte)(value & 3);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static List<int> FindMaps()
		{
			return Maps;
		}

		/// <summary>Stand-in for the vanilla getter: too big to inline.</summary>
		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool VanillaSpawned(FakeThing thing)
		{
			if (thing.mapIndexOrState < 0 || FindMaps() == null)
				return false;
			if (thing.mapIndexOrState < FindMaps().Count)
				return true;
			return InvalidMapIndex(thing);
		}

		/// <summary>The same vanilla body forced inline: isolates the call as the cost.</summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static bool VanillaSpawnedInline(FakeThing thing)
		{
			if (thing.mapIndexOrState < 0 || FindMaps() == null)
				return false;
			if (thing.mapIndexOrState < FindMaps().Count)
				return true;
			return InvalidMapIndex(thing);
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool InvalidMapIndex(FakeThing thing)
		{
			return thing.mapIndexOrState == sbyte.MaxValue;
		}

		/// <summary>The 7-byte stub that Replace() emits.</summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static bool ReplacementStub(FakeThing thing)
		{
			return ThingSpawned(thing);
		}

		/// <summary>The replacement body with a readonly gate and cold fallback.</summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static bool ThingSpawned(FakeThing thing)
		{
			if (!GateActive)
				return VanillaSpawned(thing);

			if (thing.mapIndexOrState < 0)
				return false;

			var maps = FindMaps();
			if (maps == null)
				return false;

			if (thing.mapIndexOrState < maps.Count)
				return true;

			return InvalidMapIndex(thing);
		}

		private static void ReadVanilla(int rounds)
		{
			var hits = 0;
			for (var i = 0; i < rounds; i++)
			{
				Mutate(i);
				if (VanillaSpawned(_thing))
					hits++;
			}
			_sink = hits;
		}

		private static void ReadVanillaInline(int rounds)
		{
			var hits = 0;
			for (var i = 0; i < rounds; i++)
			{
				Mutate(i);
				if (VanillaSpawnedInline(_thing))
					hits++;
			}
			_sink = hits;
		}

		private static void ReadReplacement(int rounds)
		{
			var hits = 0;
			for (var i = 0; i < rounds; i++)
			{
				Mutate(i);
				if (ReplacementStub(_thing))
					hits++;
			}
			_sink = hits;
		}

		private static double Measure(Action<int> body)
		{
			body(100_000);
			var results = new double[Samples];
			for (var sample = 0; sample < Samples; sample++)
			{
				var start = Stopwatch.GetTimestamp();
				body(Rounds);
				var end = Stopwatch.GetTimestamp();
				results[sample] = (end - start) * 1e9 / Stopwatch.Frequency / Rounds;
			}
			Array.Sort(results);
			return results[Samples / 2];
		}
	}
}
