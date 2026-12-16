using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace YaOpt.Bench
{
	/// <summary>
	/// One unit of comp work for a hediff: models HediffComp.CompPostTick / CompShouldRemove.
	/// </summary>
	public abstract class FastComp
	{
		public virtual void CompPostTick(ref float severityAdjustment)
		{
		}

		public virtual bool CompShouldRemove => false;
	}

	public sealed class FastEmptyComp : FastComp
	{
	}

	public sealed class FastActiveComp : FastComp
	{
		public int value;

		public override void CompPostTick(ref float severityAdjustment)
		{
			value++;
			severityAdjustment += 0.001f;
		}
	}

	/// <summary>
	/// Models the steady-state per-hediff classification the production design caches in its
	/// per-instance stamp: whether Tick is the empty base method, and which PostTick /
	/// ShouldRemove body applies. Plain fields stand in for the injected stamp.
	/// </summary>
	public abstract class FastHediff
	{
		public float severity = 1f;

		// 1 = Tick resolves to the empty base body, skip the virtual call.
		public byte skipTick = 1;

		// 0 = PostTick empty / skipped, 1 = virtual PostTick with body, 2 = comp mask walk.
		public byte postKind;

		// 0 = base severity check, 1 = virtual ShouldRemove, 2 = comp mask walk.
		public byte removeKind;

		public virtual void Tick()
		{
		}

		public virtual void PostTick()
		{
		}

		public virtual bool ShouldRemove => severity <= 0f;
	}

	/// <summary>No Tick, no PostTick, base ShouldRemove: the pure skip case.</summary>
	public sealed class FastQuietHediff : FastHediff
	{
		public FastQuietHediff()
		{
			skipTick = 1;
			postKind = 0;
			removeKind = 0;
		}
	}

	/// <summary>Empty Tick, real PostTick work.</summary>
	public sealed class FastPaidHediff : FastHediff
	{
		public int value;

		public FastPaidHediff()
		{
			skipTick = 1;
			postKind = 1;
			removeKind = 0;
		}

		public override void PostTick()
		{
			value++;
		}
	}

	/// <summary>Typical injury layout: one active comp + one empty comp, empty Tick.</summary>
	public sealed class FastCompHediff : FastHediff
	{
		public FastComp[] comps;
		public ulong postMask;
		public ulong removeMask;

		public FastCompHediff()
		{
			skipTick = 1;
			postKind = 2;
			removeKind = 2;
		}

		public override void PostTick()
		{
			var adjustment = 0f;
			var comps = this.comps;
			for (var i = 0; i < comps.Length; i++)
				comps[i].CompPostTick(ref adjustment);
			if (adjustment != 0f)
				severity += adjustment;
		}

		public override bool ShouldRemove
		{
			get
			{
				var comps = this.comps;
				for (var i = 0; i < comps.Length; i++)
				{
					if (comps[i].CompShouldRemove)
						return true;
				}
				return severity <= 0f;
			}
		}

		internal void PostTickMasked()
		{
			var adjustment = 0f;
			var comps = this.comps;
			var mask = postMask;
			while (mask != 0)
			{
				var index = BitOperations.TrailingZeroCount(mask);
				comps[index].CompPostTick(ref adjustment);
				mask &= mask - 1;
			}
			if (adjustment != 0f)
				severity += adjustment;
		}

		internal bool ShouldRemoveMasked()
		{
			var comps = this.comps;
			var mask = removeMask;
			while (mask != 0)
			{
				var index = BitOperations.TrailingZeroCount(mask);
				if (comps[index].CompShouldRemove)
					return true;
				mask &= mask - 1;
			}
			return severity <= 0f;
		}
	}

	public sealed class FastPawn
	{
		public List<FastHediff> hediffs = new List<FastHediff>();
		public bool dead;

		// Per-pawn snapshot state the production design injects into Pawn_HealthTracker.
		public List<FastHediff> snapSource;
		public int snapVersion;
		public FastHediff[] snapItems;
		public int snapCount;
	}

	internal static class FastTickSim
	{
		internal static readonly List<FastHediff> Tmp = new List<FastHediff>(100);
		internal static readonly HashSet<FastHediff> TmpRemoved = new HashSet<FastHediff>();
		internal static FastHediff[] Scratch = new FastHediff[256];

		// The one static gate read at pass entry in the final design.
		internal static bool Gate = true;

		internal static readonly Dictionary<Type, bool> TypeSkipTick = new Dictionary<Type, bool>
		{
			{ typeof(FastQuietHediff), true },
			{ typeof(FastPaidHediff), true },
			{ typeof(FastCompHediff), true },
		};

		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
		internal static extern ref int UVersion<T>(List<T> list);

		[MethodImpl(MethodImplOptions.NoInlining)]
		internal static void RemoveHediff(FastPawn p, FastHediff h)
		{
			p.hediffs.Remove(h);
			TmpRemoved.Add(h);
		}
	}

	internal abstract class FastTickVariant
	{
		public abstract string Name { get; }

		public abstract void Pass(FastPawn p);
	}

	/// <summary>Vanilla 1.7 HealthTick shape.</summary>
	internal sealed class FastVanilla : FastTickVariant
	{
		public override string Name => "vanilla";

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Pass(FastPawn p)
		{
			if (p.dead)
				return;
			var removed = FastTickSim.TmpRemoved;
			var tmp = FastTickSim.Tmp;
			removed.Clear();
			tmp.Clear();
			tmp.AddRange(p.hediffs);
			foreach (var h in tmp)
			{
				if (removed.Contains(h))
					continue;
				h.Tick();
				h.PostTick();
				if (p.dead)
					return;
			}
			var live = p.hediffs;
			for (var i = live.Count - 1; i >= 0; i--)
			{
				var h = live[i];
				if (h.ShouldRemove)
					FastTickSim.RemoveHediff(p, h);
			}
		}
	}

	/// <summary>Static array snapshot + conditional Contains; still calls Tick/PostTick/ShouldRemove virtually.</summary>
	internal sealed class FastGuard : FastTickVariant
	{
		public override string Name => "+guard";

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Pass(FastPawn p)
		{
			if (p.dead)
				return;
			var live = p.hediffs;
			var n = live.Count;
			if (n == 0)
				return;
			var scratch = FastTickSim.Scratch;
			if (scratch.Length < n)
			{
				scratch = new FastHediff[n * 2];
				FastTickSim.Scratch = scratch;
			}
			var removed = FastTickSim.TmpRemoved;
			removed.Clear();
			live.CopyTo(scratch);
			for (var i = 0; i < n; i++)
			{
				var h = scratch[i];
				if (removed.Count != 0 && removed.Contains(h))
					continue;
				h.Tick();
				h.PostTick();
				if (p.dead)
					return;
			}
			var after = p.hediffs;
			for (var i = after.Count - 1; i >= 0; i--)
			{
				var h = after[i];
				if (h.ShouldRemove)
					FastTickSim.RemoveHediff(p, h);
			}
		}
	}

	/// <summary>Guard + per-instance skip flag for the empty Hediff.Tick() virtual call.</summary>
	internal sealed class FastTickSkip : FastTickVariant
	{
		public override string Name => "+tick";

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Pass(FastPawn p)
		{
			if (p.dead)
				return;
			var live = p.hediffs;
			var n = live.Count;
			if (n == 0)
				return;
			var scratch = FastTickSim.Scratch;
			if (scratch.Length < n)
			{
				scratch = new FastHediff[n * 2];
				FastTickSim.Scratch = scratch;
			}
			var removed = FastTickSim.TmpRemoved;
			removed.Clear();
			live.CopyTo(scratch);
			for (var i = 0; i < n; i++)
			{
				var h = scratch[i];
				if (removed.Count != 0 && removed.Contains(h))
					continue;
				if (h.skipTick == 0)
					h.Tick();
				h.PostTick();
				if (p.dead)
					return;
			}
			var after = p.hediffs;
			for (var i = after.Count - 1; i >= 0; i--)
			{
				var h = after[i];
				if (h.ShouldRemove)
					FastTickSim.RemoveHediff(p, h);
			}
		}
	}

	/// <summary>Same shape but classifying by a Dictionary&lt;Type,bool&gt; lookup per hediff: the negative design.</summary>
	internal sealed class FastTickSkipDict : FastTickVariant
	{
		public override string Name => "tickDict";

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Pass(FastPawn p)
		{
			if (p.dead)
				return;
			var live = p.hediffs;
			var n = live.Count;
			if (n == 0)
				return;
			var scratch = FastTickSim.Scratch;
			if (scratch.Length < n)
			{
				scratch = new FastHediff[n * 2];
				FastTickSim.Scratch = scratch;
			}
			var removed = FastTickSim.TmpRemoved;
			removed.Clear();
			live.CopyTo(scratch);
			for (var i = 0; i < n; i++)
			{
				var h = scratch[i];
				if (removed.Count != 0 && removed.Contains(h))
					continue;
				if (!FastTickSim.TypeSkipTick[h.GetType()])
					h.Tick();
				h.PostTick();
				if (p.dead)
					return;
			}
			var after = p.hediffs;
			for (var i = after.Count - 1; i >= 0; i--)
			{
				var h = after[i];
				if (h.ShouldRemove)
					FastTickSim.RemoveHediff(p, h);
			}
		}
	}

	/// <summary>
	/// Final combined design: gate once per pass, per-pawn cached array snapshot with guarded
	/// Contains, skip empty Tick, dispatch PostTick/ShouldRemove from cached classification
	/// (comp masks included), all without re-reading the gate per hediff.
	/// </summary>
	internal sealed class FastFinal : FastTickVariant
	{
		public override string Name => "final";

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Pass(FastPawn p)
		{
			if (!FastTickSim.Gate || p.dead)
				return;
			var live = p.hediffs;
			var n = live.Count;
			if (n == 0)
				return;
			var v = FastTickSim.UVersion(live);
			var items = p.snapItems;
			if (items == null || !ReferenceEquals(p.snapSource, live) || p.snapVersion != v)
			{
				if (items == null || items.Length < n)
				{
					items = new FastHediff[n];
					p.snapItems = items;
				}
				live.CopyTo(items);
				p.snapCount = n;
				p.snapSource = live;
				p.snapVersion = v;
			}
			var removed = FastTickSim.TmpRemoved;
			removed.Clear();
			var count = p.snapCount;
			for (var i = 0; i < count; i++)
			{
				var h = items[i];
				if (removed.Count != 0 && removed.Contains(h))
					continue;
				if (h.skipTick == 0)
					h.Tick();
				switch (h.postKind)
				{
					case 0:
						break;
					case 1:
						h.PostTick();
						break;
					default:
						((FastCompHediff)h).PostTickMasked();
						break;
				}
				if (p.dead)
					return;
			}
			var after = p.hediffs;
			for (var i = after.Count - 1; i >= 0; i--)
			{
				var h = after[i];
				bool remove;
				switch (h.removeKind)
				{
					case 0:
						remove = h.severity <= 0f;
						break;
					case 1:
						remove = h.ShouldRemove;
						break;
					default:
						remove = ((FastCompHediff)h).ShouldRemoveMasked();
						break;
				}
				if (remove)
					FastTickSim.RemoveHediff(p, h);
			}
		}
	}

	/// <summary>Final design minus the empty-Tick skip, to isolate that stage inside the combined loop.</summary>
	internal sealed class FastFinalNoTick : FastTickVariant
	{
		public override string Name => "final-T";

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Pass(FastPawn p)
		{
			if (!FastTickSim.Gate || p.dead)
				return;
			var live = p.hediffs;
			var n = live.Count;
			if (n == 0)
				return;
			var v = FastTickSim.UVersion(live);
			var items = p.snapItems;
			if (items == null || !ReferenceEquals(p.snapSource, live) || p.snapVersion != v)
			{
				if (items == null || items.Length < n)
				{
					items = new FastHediff[n];
					p.snapItems = items;
				}
				live.CopyTo(items);
				p.snapCount = n;
				p.snapSource = live;
				p.snapVersion = v;
			}
			var removed = FastTickSim.TmpRemoved;
			removed.Clear();
			var count = p.snapCount;
			for (var i = 0; i < count; i++)
			{
				var h = items[i];
				if (removed.Count != 0 && removed.Contains(h))
					continue;
				h.Tick();
				switch (h.postKind)
				{
					case 0:
						break;
					case 1:
						h.PostTick();
						break;
					default:
						((FastCompHediff)h).PostTickMasked();
						break;
				}
				if (p.dead)
					return;
			}
			var after = p.hediffs;
			for (var i = after.Count - 1; i >= 0; i--)
			{
				var h = after[i];
				bool remove;
				switch (h.removeKind)
				{
					case 0:
						remove = h.severity <= 0f;
						break;
					case 1:
						remove = h.ShouldRemove;
						break;
					default:
						remove = ((FastCompHediff)h).ShouldRemoveMasked();
						break;
				}
				if (remove)
					FastTickSim.RemoveHediff(p, h);
			}
		}
	}

	/// <summary>
	/// Empty-Tick skip cost/benefit and the combined final HealthTick loop, ns per pawn pass.
	/// </summary>
	internal static class HealthTickFinalBench
	{
		private const int PawnCount = 128;
		private const int Samples = 7;
		private const int Warmup = 2;
		private static readonly int[] Counts = { 0, 1, 2, 3, 5, 10, 20, 50 };

		private enum Kind
		{
			Quiet,
			Paid,
			Comp,
		}

		internal static void Run()
		{
			Scenario("all empty Tick/PostTick (pure skip benefit)", Kind.Quiet);
			Console.WriteLine();
			Scenario("empty Tick + paid PostTick (realistic post-tick work)", Kind.Paid);
			Console.WriteLine();
			Scenario("injury shape: empty Tick + 1 active comp + 1 empty comp", Kind.Comp);
		}

		private static void Scenario(string title, Kind kind)
		{
			var variants = new FastTickVariant[]
			{
				new FastVanilla(),
				new FastGuard(),
				new FastTickSkip(),
				new FastTickSkipDict(),
				new FastFinalNoTick(),
				new FastFinal(),
			};
			var variantCount = variants.Length;
			var sets = new FastPawn[variantCount][][];
			var ops = new int[Counts.Length];
			for (var ci = 0; ci < Counts.Length; ci++)
			{
				var n = Counts[ci];
				ops[ci] = Math.Clamp((int)(4_000_000.0 / (PawnCount * (n + 1.0))), 60, 32_000);
				for (var vi = 0; vi < variantCount; vi++)
				{
					if (sets[vi] == null)
						sets[vi] = new FastPawn[Counts.Length][];
					sets[vi][ci] = Build(kind, n);
				}
			}

			var samples = new double[variantCount, Counts.Length, Samples];
			for (var rep = 0; rep < Samples + Warmup; rep++)
			{
				for (var ci = 0; ci < Counts.Length; ci++)
				{
					for (var vi = 0; vi < variantCount; vi++)
					{
						var ns = Sample(variants[vi], sets[vi][ci], ops[ci]);
						if (rep >= Warmup)
							samples[vi, ci, rep - Warmup] = ns;
					}
				}
			}

			Console.WriteLine(title + "  (ns per pawn pass, median of " + Samples + ")");
			Console.Write("   n |");
			foreach (var v in variants)
				Console.Write($"{v.Name,10}");
			Console.WriteLine();
			for (var ci = 0; ci < Counts.Length; ci++)
			{
				Console.Write($"{Counts[ci],4} |");
				for (var vi = 0; vi < variantCount; vi++)
				{
					var row = new double[Samples];
					for (var s = 0; s < Samples; s++)
						row[s] = samples[vi, ci, s];
					Array.Sort(row);
					Console.Write($"{row[Samples / 2],10:F2}");
				}
				Console.WriteLine();
			}
		}

		private static FastPawn[] Build(Kind kind, int n)
		{
			var pawns = new FastPawn[PawnCount];
			for (var i = 0; i < pawns.Length; i++)
			{
				var p = new FastPawn();
				for (var k = 0; k < n; k++)
				{
					FastHediff h;
					switch (kind)
					{
						case Kind.Quiet:
							h = new FastQuietHediff();
							break;
						case Kind.Paid:
							h = new FastPaidHediff();
							break;
						case Kind.Comp:
						{
							var c = new FastCompHediff
							{
								comps = new FastComp[] { new FastActiveComp(), new FastEmptyComp() },
								postMask = 0b01UL,
								removeMask = 0b01UL,
							};
							h = c;
							break;
						}
						default:
							throw new ArgumentOutOfRangeException(nameof(kind));
					}
					p.hediffs.Add(h);
				}
				pawns[i] = p;
			}
			return pawns;
		}

		private static double Sample(FastTickVariant v, FastPawn[] pawns, int ops)
		{
			var sw = Stopwatch.StartNew();
			for (var op = 0; op < ops; op++)
			{
				for (var i = 0; i < pawns.Length; i++)
					v.Pass(pawns[i]);
			}
			sw.Stop();
			return sw.Elapsed.TotalMilliseconds * 1_000_000.0 / ((double)ops * pawns.Length);
		}
	}
}