using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace YaOpt.Bench
{
	/// <summary>
	/// Models one hediff: virtual Tick/PostTick (as in Hediff/HediffWithComps) and the virtual
	/// ShouldRemove the tail sweep walks. Derived types give the pass something real to call or not.
	/// </summary>
	public abstract class HealthHediff
	{
		public HealthPawn pawn;
		public float severity = 1f;

		public virtual void Tick()
		{
		}

		public virtual void PostTick()
		{
		}

		public virtual bool ShouldRemove => severity <= 0f;
	}

	/// <summary>Vanilla Hediff subclasses never override Tick, and the sweep's comp walk is cheap when nothing overrides CompPostTick.</summary>
	public sealed class QuietHediff : HealthHediff
	{
	}

	/// <summary>One unit of real PostTick work, so the protection overhead can be seen against a realistic pass.</summary>
	public sealed class PaidHediff : HealthHediff
	{
		public int value;

		public override void PostTick()
		{
			value++;
		}
	}

	/// <summary>Bumps the live list's <c>List._version</c> every time this hediff ticks: always-dirty pawn.</summary>
	public sealed class BumpHediff : HealthHediff
	{
		public int value;
		public bool bumper;

		public override void PostTick()
		{
			value++;
			var list = pawn.hediffs;
			// Indexer write always bumps List._version, which is the only structural signal the snapshot
			// cache checks. One bumper per pawn models a hediff that touches the list every tick while
			// the other hediffs still only pay for their own tick.
			if (bumper && list.Count > 0)
				list[list.Count - 1] = list[list.Count - 1];
		}
	}

	/// <summary>Removes itself through the RemoveHediff path once, as HediffComp_ReplaceHediff does.</summary>
	public sealed class SelfRemoveHediff : HealthHediff
	{
		public bool removed;

		public override void PostTick()
		{
			if (removed)
				return;
			removed = true;
			pawn.removedHediff = this;
			HealthTickSim.RemoveHediff(pawn, this);
		}
	}

	public sealed class HealthPawn
	{
		public List<HealthHediff> hediffs = new List<HealthHediff>();
		public bool dead;
		public int targetCount;

		// Fields the production design would inject into Pawn_HealthTracker.
		public List<HealthHediff> snapSource;
		public int snapVersion;
		public HealthHediff[] snapItems;
		public int snapCount;
		public List<HealthHediff> snapList;

		public SelfRemoveHediff removedHediff;
		public int sink;
	}

	internal static class HealthTickSim
	{
		internal static readonly List<HealthHediff> TmpHediffs = new List<HealthHediff>(100);

		internal static readonly HashSet<HealthHediff> TmpRemoved = new HashSet<HealthHediff>();

		internal static HealthHediff[] Scratch = new HealthHediff[256];

		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
		internal static extern ref int UVersion<T>(List<T> list);

		[MethodImpl(MethodImplOptions.NoInlining)]
		internal static void RemoveHediff(HealthPawn p, HealthHediff h)
		{
			p.hediffs.Remove(h);
			TmpRemoved.Add(h);
		}
	}

	internal abstract class HealthTickVariant
	{
		public abstract string Name { get; }

		public abstract void Pass(HealthPawn p);
	}

	/// <summary>Vanilla 1.7 <c>Pawn_HealthTracker.HealthTick</c> shape, including the foreach and unconditional Contains.</summary>
	internal sealed class VanillaHealthTick : HealthTickVariant
	{
		public override string Name => "+vanilla";

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Pass(HealthPawn p)
		{
			if (p.dead)
				return;
			var removed = HealthTickSim.TmpRemoved;
			var tmp = HealthTickSim.TmpHediffs;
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
					HealthTickSim.RemoveHediff(p, h);
			}
		}
	}

	/// <summary>Vanilla snapshot, but the Contains lookup is skipped while nothing was removed this pass.</summary>
	internal sealed class GuardedVanillaHealthTick : HealthTickVariant
	{
		public override string Name => "+guard";

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Pass(HealthPawn p)
		{
			if (p.dead)
				return;
			var removed = HealthTickSim.TmpRemoved;
			var tmp = HealthTickSim.TmpHediffs;
			removed.Clear();
			tmp.Clear();
			tmp.AddRange(p.hediffs);
			foreach (var h in tmp)
			{
				if (removed.Count != 0 && removed.Contains(h))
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
					HealthTickSim.RemoveHediff(p, h);
			}
		}
	}

	/// <summary>Static scratch array instead of the static List: same copy every pass, cheaper loop and no List.Clear.</summary>
	internal sealed class StaticArrayHealthTick : HealthTickVariant
	{
		public override string Name => "statArr";

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Pass(HealthPawn p)
		{
			if (p.dead)
				return;
			var live = p.hediffs;
			var n = live.Count;
			if (n == 0)
				return;
			var scratch = HealthTickSim.Scratch;
			if (scratch.Length < n)
			{
				scratch = new HealthHediff[n * 2];
				HealthTickSim.Scratch = scratch;
			}
			var removed = HealthTickSim.TmpRemoved;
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
					HealthTickSim.RemoveHediff(p, h);
			}
		}
	}

	/// <summary>Per-pawn cached <c>List&lt;Hediff&gt;</c> snapshot keyed by (source, List._version), rebuilt in place.</summary>
	internal sealed class CachedListHealthTick : HealthTickVariant
	{
		public override string Name => "cacheList";

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Pass(HealthPawn p)
		{
			if (p.dead)
				return;
			var live = p.hediffs;
			var n = live.Count;
			if (n == 0)
				return;
			var v = HealthTickSim.UVersion(live);
			var snap = p.snapList;
			if (snap == null || !ReferenceEquals(p.snapSource, live) || p.snapVersion != v)
			{
				if (snap == null)
				{
					snap = new List<HealthHediff>(n);
					p.snapList = snap;
				}
				snap.Clear();
				snap.AddRange(live);
				p.snapSource = live;
				p.snapVersion = v;
			}
			var removed = HealthTickSim.TmpRemoved;
			removed.Clear();
			var count = snap.Count;
			for (var i = 0; i < count; i++)
			{
				var h = snap[i];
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
					HealthTickSim.RemoveHediff(p, h);
			}
		}
	}

	/// <summary>Per-pawn cached <c>Hediff[]</c> snapshot keyed by (source, List._version), refilled in place.</summary>
	internal sealed class CachedArrayHealthTick : HealthTickVariant
	{
		public override string Name => "cacheArr";

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Pass(HealthPawn p)
		{
			if (p.dead)
				return;
			var live = p.hediffs;
			var n = live.Count;
			if (n == 0)
				return;
			var v = HealthTickSim.UVersion(live);
			var items = p.snapItems;
			if (items == null || !ReferenceEquals(p.snapSource, live) || p.snapVersion != v)
			{
				if (items == null || items.Length < n)
				{
					items = new HealthHediff[n];
					p.snapItems = items;
				}
				live.CopyTo(items);
				p.snapCount = n;
				p.snapSource = live;
				p.snapVersion = v;
			}
			var removed = HealthTickSim.TmpRemoved;
			removed.Clear();
			var count = p.snapCount;
			for (var i = 0; i < count; i++)
			{
				var h = items[i];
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
					HealthTickSim.RemoveHediff(p, h);
			}
		}
	}

	/// <summary>
	/// No snapshot at all: walk the live list and re-read <c>List._version</c> after each hediff.
	/// Steady-state cost only; the mutation branch is a rough stand-in, not the exact reconcile.
	/// </summary>
	internal sealed class InPlaceHealthTick : HealthTickVariant
	{
		public override string Name => "inplace";

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void Pass(HealthPawn p)
		{
			if (p.dead)
				return;
			var live = p.hediffs;
			var limit = live.Count;
			if (limit == 0)
				return;
			var v = HealthTickSim.UVersion(live);
			var i = 0;
			while (i < live.Count && i < limit)
			{
				var h = live[i];
				h.Tick();
				h.PostTick();
				if (p.dead)
					return;
				var now = HealthTickSim.UVersion(live);
				if (now == v)
				{
					i++;
					continue;
				}
				v = now;
				if (i < live.Count && ReferenceEquals(live[i], h))
					i++;
				if (live.Count < limit)
					limit = live.Count;
			}
			var after = p.hediffs;
			for (var i2 = after.Count - 1; i2 >= 0; i2--)
			{
				var h = after[i2];
				if (h.ShouldRemove)
					HealthTickSim.RemoveHediff(p, h);
			}
		}
	}

	/// <summary>
	/// Isolates the cost the snapshot guards pay on top of the pass: n hediffs, n = 0..50, 128 pawns
	/// round-robin so per-pawn state is not permanently hot in L1. Prints ns per pawn pass.
	/// </summary>
	internal static class HealthTickBench
	{
		private const int PawnCount = 128;
		private const int Samples = 7;
		private const int Warmup = 2;
		private static readonly int[] Counts = { 0, 1, 2, 3, 5, 10, 20, 50 };

		private enum Kind
		{
			Quiet,
			Paid,
			Bump,
			SelfRemove,
		}

		internal static void Run()
		{
			Scenario("steady, empty bodies (protection cost only)", Kind.Quiet, includeInPlace: true);
			Console.WriteLine();
			Scenario("steady, paid PostTick (realistic pass)", Kind.Paid, includeInPlace: true);
			Console.WriteLine();
			Scenario("version bumped every pass (always-dirty pawn)", Kind.Bump, includeInPlace: false);
			Console.WriteLine();
			Scenario("one self-remove per pass (version change + removed set non-empty)", Kind.SelfRemove,
				includeInPlace: false);
		}

		private static void Scenario(string title, Kind kind, bool includeInPlace)
		{
			var variants = new List<HealthTickVariant>
			{
				new VanillaHealthTick(),
				new GuardedVanillaHealthTick(),
				new StaticArrayHealthTick(),
				new CachedListHealthTick(),
				new CachedArrayHealthTick(),
			};
			if (includeInPlace)
				variants.Add(new InPlaceHealthTick());

			var variantCount = variants.Count;
			// One set of pawns per (variant, count) so no variant leaves state behind for another.
			var sets = new HealthPawn[variantCount][][];
			var ops = new int[Counts.Length];
			for (var ci = 0; ci < Counts.Length; ci++)
			{
				var n = Counts[ci];
				ops[ci] = Math.Clamp((int)(4_000_000.0 / (PawnCount * (n + 1.0))), 60, 32_000);
				for (var vi = 0; vi < variantCount; vi++)
				{
					if (sets[vi] == null)
						sets[vi] = new HealthPawn[Counts.Length][];
					sets[vi][ci] = Build(kind, n);
				}
			}

			var samples = new double[variantCount, Counts.Length, Samples];
			for (var rep = 0; rep < Samples + Warmup; rep++)
			{
				for (var ci = 0; ci < Counts.Length; ci++)
				{
					var n = Counts[ci];
					if (kind == Kind.SelfRemove && n == 0)
						continue;
					// Interleave variants so drift in clock speed or a stray GC pause hits all of them.
					for (var vi = 0; vi < variantCount; vi++)
					{
						var ns = Sample(variants[vi], sets[vi][ci], ops[ci], kind);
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
				var n = Counts[ci];
				if (kind == Kind.SelfRemove && n == 0)
					continue;
				Console.Write($"{n,4} |");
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
			if (kind == Kind.Paid)
			{
				var sum = 0L;
				foreach (var p in sets[0][Counts.Length - 2])
					foreach (var h in p.hediffs)
						sum += ((PaidHediff)h).value;
				Console.WriteLine("  [paid sink " + sum + "]");
			}
		}

		private static HealthPawn[] Build(Kind kind, int n)
		{
			var pawns = new HealthPawn[PawnCount];
			for (var i = 0; i < pawns.Length; i++)
			{
				var p = new HealthPawn { targetCount = n };
				for (var k = 0; k < n; k++)
				{
					HealthHediff h;
					switch (kind)
					{
						case Kind.Quiet:
							h = new QuietHediff();
							break;
						case Kind.Paid:
							h = new PaidHediff();
							break;
						case Kind.Bump:
							h = new BumpHediff { bumper = k == 0 };
							break;
						case Kind.SelfRemove:
							h = k == 0 ? new SelfRemoveHediff() : (HealthHediff)new PaidHediff();
							break;
						default:
							throw new ArgumentOutOfRangeException(nameof(kind));
					}
					h.pawn = p;
					p.hediffs.Add(h);
				}
				pawns[i] = p;
			}
			return pawns;
		}

		private static double Sample(HealthTickVariant v, HealthPawn[] pawns, int ops, Kind kind)
		{
			var sw = Stopwatch.StartNew();
			for (var op = 0; op < ops; op++)
			{
				for (var i = 0; i < pawns.Length; i++)
				{
					var p = pawns[i];
					if (kind == Kind.SelfRemove)
						RestoreRemoved(p);
					v.Pass(p);
				}
			}
			sw.Stop();
			if (pawns[0].sink == 42)
				Console.Write(string.Empty);
			return sw.Elapsed.TotalMilliseconds * 1_000_000.0 / ((double)ops * pawns.Length);
		}

		private static void RestoreRemoved(HealthPawn p)
		{
			var r = p.removedHediff;
			if (r == null)
				return;
			p.removedHediff = null;
			r.removed = false;
			p.hediffs.Insert(0, r);
		}
	}
}