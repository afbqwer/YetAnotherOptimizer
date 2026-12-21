using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using HarmonyLib;

namespace YaOpt.Bench
{
	internal static class Program
	{
		private static void Main(string[] args)
		{
			// Direct A/B sweep, used to locate the comp-count where the cache's gate pays for itself.
			if (args.Length > 0 && args[0] == "--curve")
			{
				CurveRunner.Run();
				return;
			}

			// Precept-walk shapes, used to pick the plan form for Ideo.IdeoTick.
			if (args.Length > 0 && args[0] == "--precept")
			{
				PreceptWalkBench.Run();
				return;
			}

			// World-object comp walk shapes, used to pick a compact array over a 64-bit mask.
			if (args.Length > 0 && args[0] == "--worldcomp")
			{
				WorldObjectCompTickBench.Run();
				return;
			}

			// Allocation cost and working-set sensitivity of per-instance plans.
			if (args.Length > 0 && args[0] == "--locality")
			{
				LocalityBench.Run();
				return;
			}

			// Vanilla Thing.Spawned versus the load-time replacement and its inlined hot path.
			if (args.Length > 0 && args[0] == "--spawned")
			{
				SpawnedBench.Run();
				return;
			}

			// Vanilla VerbTracker.VerbsTick versus load-time replacement and the prepended guard.
			if (args.Length > 0 && args[0] == "--verbtick")
			{
				VerbTickBench.Run();
				return;
			}

			// Cost of one OptimizationOption.Enabled read, which stat prefixes pay two or three times per call.
			if (args.Length > 0 && args[0] == "--optgate")
			{
				OptionGateBench.Run();
				return;
			}

			// Marginal cost of the call-site shape `settings == null || !settings.OptX.Enabled`.
			if (args.Length > 0 && args[0] == "--optchain")
			{
				OptionChainBench.Run();
				return;
			}

			// HealthTick removal-safety overhead: vanilla snapshot copy vs version-gated cached snapshots.
			if (args.Length > 0 && args[0] == "--healthtick")
			{
				HealthTickBench.Run();
				return;
			}

			// Empty Tick skip and the combined HealthTick fast-path shape.
			if (args.Length > 0 && args[0] == "--healthtickfinal")
			{
				HealthTickFinalBench.Run();
				return;
			}

			BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
		}
	}

	// This benchmark reproduces the exact shape the real optimization runs in: a non-sealed
	// virtual base with empty default bodies, comp subclasses that override the phase or not, a
	// per-instance stamp struct (the field the game's Prepatcher injects at runtime, modelled
	// here as a plain field), and a real Harmony prefix. The real HediffCompTickCache cannot be
	// loaded outside the game because its stamp accessor is an extern rewritten by the game
	// runtime, so ModelCache mirrors its steady-state code path one to one.

	public abstract class BenchComp
	{
		public virtual void CompPostTick(ref float severityAdjustment)
		{
		}

		public virtual void CompPostTickInterval(ref float severityAdjustment, int delta)
		{
		}
	}

	/// <summary>Models HediffComp_GetsPermanent and similar comps that override nothing.</summary>
	public sealed class EmptyComp : BenchComp
	{
	}

	/// <summary>Models TendDuration / SeverityModifierBase, which change the severity.</summary>
	public sealed class SeverityComp : BenchComp
	{
		public override void CompPostTick(ref float severityAdjustment)
			=> severityAdjustment += 0.001f;

		public override void CompPostTickInterval(ref float severityAdjustment, int delta)
			=> severityAdjustment += 0.001f;
	}

	public struct Stamp
	{
		public List<BenchComp> Source;
		public int Version;
		public Plan Plan;

		// One byte per phase, written when the plan is built from the def's comp layout. Read before
		// anything else so the gate costs a single load with no dependency chain behind it.
		public byte DeclinePost;
		public byte DeclineInterval;
	}

	public sealed class Plan
	{
		public ulong TickMask;
		public ulong IntervalMask;
		public int TickCount;
		public int IntervalCount;
	}

	public abstract class BenchHediff
	{
		public List<BenchComp> comps = new List<BenchComp>();
		public Stamp stamp;
		public float severity;

		public abstract void PostTick();

		public abstract void PostTickInterval(int delta);
	}

	/// <summary>The vanilla body, never patched: this is the "option off" baseline.</summary>
	public sealed class VanillaHediff : BenchHediff
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTick()
		{
			var comps = this.comps;
			if (comps == null)
				return;

			var severityAdjustment = 0f;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompPostTick(ref severityAdjustment);
			if (severityAdjustment != 0f)
				severity += severityAdjustment;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTickInterval(int delta)
		{
			var comps = this.comps;
			if (comps == null)
				return;

			var severityAdjustment = 0f;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompPostTickInterval(ref severityAdjustment, delta);
			if (severityAdjustment != 0f)
				severity += severityAdjustment;
		}
	}

	/// <summary>The same body, patched with the cache prefix: the "option on" path.</summary>
	public sealed class PatchedHediff : BenchHediff
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTick()
		{
			var comps = this.comps;
			if (comps == null)
				return;

			var severityAdjustment = 0f;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompPostTick(ref severityAdjustment);
			if (severityAdjustment != 0f)
				severity += severityAdjustment;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTickInterval(int delta)
		{
			var comps = this.comps;
			if (comps == null)
				return;

			var severityAdjustment = 0f;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompPostTickInterval(ref severityAdjustment, delta);
			if (severityAdjustment != 0f)
				severity += severityAdjustment;
		}
	}

	[HarmonyPatch(typeof(PatchedHediff), nameof(PatchedHediff.PostTick))]
	internal static class PatchedHediff_PostTick_Patch
	{
		private static bool Prefix(PatchedHediff __instance, bool __runOriginal)
		{
			if (!__runOriginal)
				return false;
			return !ModelCache.PostTick(__instance);
		}
	}

	[HarmonyPatch(typeof(PatchedHediff), nameof(PatchedHediff.PostTickInterval))]
	internal static class PatchedHediff_PostTickInterval_Patch
	{
		private static bool Prefix(PatchedHediff __instance, int delta, bool __runOriginal)
		{
			if (!__runOriginal)
				return false;
			return !ModelCache.PostTickInterval(__instance, delta);
		}
	}

	/// <summary>Vanilla body with a Harmony prefix that does no cache work, to isolate wrapper cost.</summary>
	public sealed class NoopHediff : BenchHediff
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTick()
		{
			var comps = this.comps;
			if (comps == null)
				return;

			var severityAdjustment = 0f;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompPostTick(ref severityAdjustment);
			if (severityAdjustment != 0f)
				severity += severityAdjustment;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTickInterval(int delta)
		{
			var comps = this.comps;
			if (comps == null)
				return;

			var severityAdjustment = 0f;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompPostTickInterval(ref severityAdjustment, delta);
			if (severityAdjustment != 0f)
				severity += severityAdjustment;
		}
	}

	[HarmonyPatch(typeof(NoopHediff), nameof(NoopHediff.PostTick))]
	internal static class NoopHediff_PostTick_Patch
	{
		private static bool Prefix(bool __runOriginal) => true;
	}

	/// <summary>
	/// Same load-time replacement, with the "nothing to skip" test hoisted ahead of the identity and
	/// version validation. This is the shape proposed for <c>HediffCompTickCache</c>.
	/// </summary>
	public sealed class EarlyFreeHediff : BenchHediff
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTick()
		{
			if (ModelCache.PostTickEarly(this))
				return;

			var comps = this.comps;
			if (comps == null)
				return;

			var severityAdjustment = 0f;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompPostTick(ref severityAdjustment);
			if (severityAdjustment != 0f)
				severity += severityAdjustment;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTickInterval(int delta)
		{
			var comps = this.comps;
			if (comps == null)
				return;

			var severityAdjustment = 0f;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompPostTickInterval(ref severityAdjustment, delta);
			if (severityAdjustment != 0f)
				severity += severityAdjustment;
		}
	}

	/// <summary>
	/// Production gate shape: one static field the JIT can load but cannot see through. Body stops at
	/// the gate so the flag read can be priced on its own.
	/// </summary>
	public sealed class GateOneHediff : BenchHediff
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTick()
		{
			ModelCache.PostTickGateOne(this);
		}

		public override void PostTickInterval(int delta)
		{
		}
	}

	/// <summary>
	/// Upper bound: the gate value is a constant, so the whole check disappears.
	/// </summary>
	public sealed class GateFoldedHediff : BenchHediff
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTick()
		{
			ModelCache.PostTickGateFolded(this);
		}

		public override void PostTickInterval(int delta)
		{
		}
	}

	public sealed class FreePatchedHediff : BenchHediff
	{		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTick()
		{
			if (ModelCache.PostTick(this))
				return;

			var comps = this.comps;
			if (comps == null)
				return;

			var severityAdjustment = 0f;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompPostTick(ref severityAdjustment);
			if (severityAdjustment != 0f)
				severity += severityAdjustment;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTickInterval(int delta)
		{
			if (ModelCache.PostTickInterval(this, delta))
				return;

			var comps = this.comps;
			if (comps == null)
				return;

			var severityAdjustment = 0f;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompPostTickInterval(ref severityAdjustment, delta);
			if (severityAdjustment != 0f)
				severity += severityAdjustment;
		}
	}

	/// <summary>
	/// Floor for the decline byte: one load at a constant offset, no gate, no loop.
	/// </summary>
	public sealed class ByteOnlyHediff : BenchHediff
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTick()
		{
			if (stamp.DeclinePost != 0)
				return;
		}

		public override void PostTickInterval(int delta)
		{
		}
	}

	/// <summary>
	/// The settled shape: a per-phase "nothing to skip" byte at a constant offset in front of the whole
	/// gate. A stale bit can only decline, which is always safe; the price is that it never refreshes.
	/// </summary>
	public sealed class DeclineHediff : BenchHediff
	{
		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTick()
		{
			// The byte only short-circuits the gate. A set byte means "the cache cannot help", so the
			// vanilla loop still has to run; returning here would skip ticking comps.
			if (stamp.DeclinePost == 0 && ModelCache.PostTick(this))
				return;

			var comps = this.comps;
			if (comps == null)
				return;

			var severityAdjustment = 0f;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompPostTick(ref severityAdjustment);
			if (severityAdjustment != 0f)
				severity += severityAdjustment;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTickInterval(int delta)
		{
			if (stamp.DeclineInterval == 0 && ModelCache.PostTickInterval(this, delta))
				return;

			var comps = this.comps;
			if (comps == null)
				return;

			var severityAdjustment = 0f;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompPostTickInterval(ref severityAdjustment, delta);
			if (severityAdjustment != 0f)
				severity += severityAdjustment;
		}
	}

	/// <summary>
	/// Upper bound for the free-patch approach: one cached array of only the comps that implement
	/// the phase, so the tick walks the array instead of testing a mask. It keeps a single list
	/// identity check; a production version would also need the <c>List._version</c> check to catch
	/// in-place mutations.
	/// </summary>
	public sealed class CompactHediff : BenchHediff
	{
		public BenchComp[] activeTickComps;
		public BenchComp[] activeIntervalComps;

		public void BuildActiveList()
		{
			var tick = new List<BenchComp>(comps.Count);
			var interval = new List<BenchComp>(comps.Count);
			for (var i = 0; i < comps.Count; i++)
			{
				// The benchmark has exactly one overriding comp type, so this stands in for the
				// per-type override test the real cache does while building a plan.
				if (comps[i].GetType() == typeof(SeverityComp))
				{
					tick.Add(comps[i]);
					interval.Add(comps[i]);
				}
			}
			activeTickComps = tick.ToArray();
			activeIntervalComps = interval.ToArray();
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTick()
		{
			var comps = this.comps;
			if (comps == null)
				return;

			var work = activeTickComps;
			if (ModelCache.CanRun() && ReferenceEquals(stamp.Source, comps) && work != null &&
				work.Length != comps.Count)
			{
				var severityAdjustment = 0f;
				for (var i = 0; i < work.Length; i++)
					work[i].CompPostTick(ref severityAdjustment);
				if (severityAdjustment != 0f)
					severity += severityAdjustment;
				return;
			}

			var adjustment = 0f;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompPostTick(ref adjustment);
			if (adjustment != 0f)
				severity += adjustment;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		public override void PostTickInterval(int delta)
		{
			var comps = this.comps;
			if (comps == null)
				return;

			var work = activeIntervalComps;
			if (ModelCache.CanRun() && ReferenceEquals(stamp.Source, comps) && work != null &&
				work.Length != comps.Count)
			{
				var severityAdjustment = 0f;
				for (var i = 0; i < work.Length; i++)
					work[i].CompPostTickInterval(ref severityAdjustment, delta);
				if (severityAdjustment != 0f)
					severity += severityAdjustment;
				return;
			}

			var adjustment = 0f;
			for (var i = 0; i < comps.Count; i++)
				comps[i].CompPostTickInterval(ref adjustment, delta);
			if (adjustment != 0f)
				severity += adjustment;
		}
	}

	/// <summary>
	/// Steady-state mirror of HediffCompTickCache: same gates, same stamp validation, same mask
	/// walk and the same accumulated-severity write-back.
	/// </summary>
	internal static class ModelCache
	{
		private const int MaxComps = 64;
		private const int MinSkipped = 1;

		internal static bool Active = true;
		// Present to keep the same gate sequence as the real cache; the benchmark never sets them.
#pragma warning disable CS0649
		internal static bool Blocked;
		internal static bool BlockedByFailure;
#pragma warning restore CS0649

		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
		private static extern ref int UVersion<T>(List<T> list);

		internal static int VersionOf(List<BenchComp> list) => UVersion(list);

		// The production cache no longer checks the main thread per call; parallel pawn tick mods are
		// handled by the startup conflict detection instead.
		internal static bool CanRun() => Active && !Blocked && !BlockedByFailure;

		/// <summary>Production shape: one static field whose initializer the JIT cannot see.</summary>
		internal static bool ActiveOne = true;

		/// <summary>Upper bound: a value the JIT can fold away entirely.</summary>
		internal const bool FoldedOn = true;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		internal static bool CanRunOne() => ActiveOne;

		/// <summary>
		/// Gate-mode switch, folded by the JIT because every caller passes a literal:
		/// 0 = three mutable statics through a call (the model's old shape),
		/// 1 = one static field, 2 = a folded constant.
		/// </summary>
		internal static bool GateOk(int mode)
		{
			if (mode == 2)
				return FoldedOn;
			if (mode == 1)
				return CanRunOne();
			return CanRun();
		}

		internal static bool PostTick(BenchHediff hediff) => PostTickCore(hediff, earlyNothingToSkip: false, gateMode: 0);

		internal static bool PostTickGateOne(BenchHediff hediff) => PostTickCore(hediff, earlyNothingToSkip: false, gateMode: 1);

		internal static bool PostTickGateFolded(BenchHediff hediff) => PostTickCore(hediff, earlyNothingToSkip: false, gateMode: 2);

		/// <summary>
		/// Same gate with the "this plan skips nothing" test hoisted ahead of the identity and version
		/// validation. A stale plan can only cause a decline here, which is always safe.
		/// </summary>
		internal static bool PostTickEarly(BenchHediff hediff) => PostTickCore(hediff, earlyNothingToSkip: true, gateMode: 0);

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static bool PostTickCore(BenchHediff hediff, bool earlyNothingToSkip, int gateMode)
		{
			if (!GateOk(gateMode))
				return false;

			var comps = hediff.comps;
			if (comps == null)
				return false;

			var count = comps.Count;
			if (count == 0)
				return false;
			if (count > MaxComps)
				return false;

			ref var stamp = ref hediff.stamp;
			var plan = stamp.Plan;
			if (earlyNothingToSkip && plan != null && plan.TickCount >= count)
				return false;
			if (plan == null || !ReferenceEquals(stamp.Source, comps) ||
				stamp.Version != UVersion(comps))
				return false;
			if (count - plan.TickCount < MinSkipped)
				return false;

			var severityAdjustment = 0f;
			var mask = plan.TickMask;
			while (mask != 0)
			{
				var index = BitOperations.TrailingZeroCount(mask);
				if ((uint)index >= (uint)comps.Count)
					break;
				comps[index].CompPostTick(ref severityAdjustment);
				mask &= mask - 1;
			}
			if (severityAdjustment != 0f)
				hediff.severity += severityAdjustment;
			return true;
		}

		internal static bool PostTickInterval(BenchHediff hediff, int delta)
		{
			if (!CanRun())
				return false;

			var comps = hediff.comps;
			if (comps == null)
				return false;

			var count = comps.Count;
			if (count == 0)
				return false;
			if (count > MaxComps)
				return false;

			ref var stamp = ref hediff.stamp;
			var plan = stamp.Plan;
			if (plan == null || !ReferenceEquals(stamp.Source, comps) ||
				stamp.Version != UVersion(comps))
				return false;
			if (count - plan.IntervalCount < MinSkipped)
				return false;

			var severityAdjustment = 0f;
			var mask = plan.IntervalMask;
			while (mask != 0)
			{
				var index = BitOperations.TrailingZeroCount(mask);
				if ((uint)index >= (uint)comps.Count)
					break;
				comps[index].CompPostTickInterval(ref severityAdjustment, delta);
				mask &= mask - 1;
			}
			if (severityAdjustment != 0f)
				hediff.severity += severityAdjustment;
			return true;
		}
	}

	internal static class PatchOnce
	{
		private static Harmony _harmony;

		internal static void Ensure()
		{
			if (_harmony != null)
				return;
			_harmony = new Harmony("YetAnotherOptimizer.Bench.HediffCompTick");
			_harmony.PatchAll(typeof(PatchOnce).Assembly);
		}
	}

	public abstract class HediffBenchBase
	{
		protected BenchHediff Vanilla;
		protected BenchHediff Patched;

		protected abstract BenchComp[] CreateComps();

		protected abstract Plan CreatePlan();

		[GlobalSetup]
		public void Setup()
		{
			PatchOnce.Ensure();
			Vanilla = BenchSetup.Create<VanillaHediff>(CreatePlan(), CreateComps());
			Patched = BenchSetup.Create<PatchedHediff>(CreatePlan(), CreateComps());
			ExtraSetup();
		}

		protected virtual void ExtraSetup()
		{
		}
	}

	internal static class BenchSetup
	{
		internal static T Create<T>(Plan plan, BenchComp[] comps) where T : BenchHediff, new()
		{
			var hediff = new T();
			for (var i = 0; i < comps.Length; i++)
				hediff.comps.Add(comps[i]);

			if (hediff is CompactHediff compact)
				compact.BuildActiveList();

			hediff.stamp = new Stamp
			{
				Source = hediff.comps,
				Version = ModelCache.VersionOf(hediff.comps),
				Plan = plan,
				DeclinePost = (byte)(plan.TickCount >= hediff.comps.Count ? 1 : 0),
				DeclineInterval = (byte)(plan.IntervalCount >= hediff.comps.Count ? 1 : 0),
			};
			return hediff;
		}
	}

	[MemoryDiagnoser]
	[SimpleJob(warmupCount: 3, iterationCount: 5)]
	public class InjuryBench : HediffBenchBase
	{
		// Typical injury: TendDuration (active) + GetsPermanent (empty).
		protected override BenchComp[] CreateComps()
			=> new BenchComp[] { new SeverityComp(), new EmptyComp() };

		protected override Plan CreatePlan()
			=> new Plan { TickMask = 0b01UL, TickCount = 1, IntervalMask = 0b01UL, IntervalCount = 1 };

		[Benchmark(Baseline = true)]
		public float Vanilla_PostTick()
		{
			Vanilla.severity = 0f;
			Vanilla.PostTick();
			return Vanilla.severity;
		}

		[Benchmark]
		public float Optimized_PostTick()
		{
			Patched.severity = 0f;
			Patched.PostTick();
			return Patched.severity;
		}
	}

	/// <summary>
	/// Sweeps the two variables the MinSkipped gate actually keys on: how many comps the hediff has,
	/// and how many of them override the phase. Fixed-shape benchmarks cannot answer "how many skipped
	/// calls does the cache need before it pays", because a comparable vanilla body also grows with the
	/// comp count. Every method here runs on the same comp layout and the same plan, so the ratio is
	/// the cache's own cost against the exact loop it replaces.
	/// </summary>
	[MemoryDiagnoser]
	[SimpleJob(warmupCount: 3, iterationCount: 5)]
	public class SkipCurveBench : HediffBenchBase
	{
		/// <summary>Total comps on the hediff.</summary>
		[Params(1, 2, 3, 4, 8)]
		public int CompCount;

		/// <summary>How many of them override the phase; the rest are what the mask would skip.</summary>
		[Params(0, 1)]
		public int ActiveCount;

		private BenchHediff _free;
		private BenchHediff _compact;

		public override string ToString() => $"comps={CompCount},active={ActiveCount}";

		protected override BenchComp[] CreateComps()
		{
			var comps = new BenchComp[CompCount];
			for (var i = 0; i < CompCount; i++)
				comps[i] = i < ActiveCount ? (BenchComp)new SeverityComp() : new EmptyComp();
			return comps;
		}

		protected override Plan CreatePlan()
		{
			ulong mask = 0UL;
			for (var i = 0; i < ActiveCount; i++)
				mask |= 1UL << i;
			return new Plan
			{
				TickMask = mask,
				TickCount = ActiveCount,
				IntervalMask = mask,
				IntervalCount = ActiveCount,
			};
		}

		protected override void ExtraSetup()
		{
			_free = BenchSetup.Create<FreePatchedHediff>(CreatePlan(), CreateComps());
			_compact = BenchSetup.Create<CompactHediff>(CreatePlan(), CreateComps());
		}

		[Benchmark(Baseline = true)]
		public float Vanilla_PostTick()
		{
			Vanilla.severity = 0f;
			Vanilla.PostTick();
			return Vanilla.severity;
		}

		[Benchmark]
		public float HarmonyPrefix_PostTick()
		{
			Patched.severity = 0f;
			Patched.PostTick();
			return Patched.severity;
		}

		[Benchmark]
		public float FreePatch_PostTick()
		{
			_free.severity = 0f;
			_free.PostTick();
			return _free.severity;
		}

		[Benchmark]
		public float Compact_PostTick()
		{
			_compact.severity = 0f;
			_compact.PostTick();
			return _compact.severity;
		}
	}

	[MemoryDiagnoser]
	[SimpleJob(warmupCount: 3, iterationCount: 5)]
	public class TwoOfThreeBench : HediffBenchBase
	{
		// One active comp among three, the case the skip is aimed at.
		protected override BenchComp[] CreateComps()
			=> new BenchComp[] { new SeverityComp(), new EmptyComp(), new EmptyComp() };

		protected override Plan CreatePlan()
			=> new Plan { TickMask = 0b001UL, TickCount = 1, IntervalMask = 0b001UL, IntervalCount = 1 };

		[Benchmark(Baseline = true)]
		public float Vanilla_PostTick()
		{
			Vanilla.severity = 0f;
			Vanilla.PostTick();
			return Vanilla.severity;
		}

		[Benchmark]
		public float Optimized_PostTick()
		{
			Patched.severity = 0f;
			Patched.PostTick();
			return Patched.severity;
		}
	}

	[MemoryDiagnoser]
	[SimpleJob(warmupCount: 3, iterationCount: 5)]
	public class AllActiveBench : HediffBenchBase
	{
		// Nothing can be skipped: this measures the cost of the option for hediffs where it declines.
		protected override BenchComp[] CreateComps()
			=> new BenchComp[] { new SeverityComp(), new SeverityComp() };

		protected override Plan CreatePlan()
			=> new Plan { TickMask = 0b11UL, TickCount = 2, IntervalMask = 0b11UL, IntervalCount = 2 };

		[Benchmark(Baseline = true)]
		public float Vanilla_PostTick()
		{
			Vanilla.severity = 0f;
			Vanilla.PostTick();
			return Vanilla.severity;
		}

		[Benchmark]
		public float Optimized_PostTick()
		{
			Patched.severity = 0f;
			Patched.PostTick();
			return Patched.severity;
		}
	}

	[MemoryDiagnoser]
	[SimpleJob(warmupCount: 3, iterationCount: 5)]
	public class IntervalBench : HediffBenchBase
	{
		// The less frequent interval phase, same one-active-of-three layout.
		protected override BenchComp[] CreateComps()
			=> new BenchComp[] { new SeverityComp(), new EmptyComp(), new EmptyComp() };

		protected override Plan CreatePlan()
			=> new Plan { TickMask = 0b001UL, TickCount = 1, IntervalMask = 0b001UL, IntervalCount = 1 };

		[Benchmark(Baseline = true)]
		public float Vanilla_PostTickInterval()
		{
			Vanilla.severity = 0f;
			Vanilla.PostTickInterval(15);
			return Vanilla.severity;
		}

		[Benchmark]
		public float Optimized_PostTickInterval()
		{
			Patched.severity = 0f;
			Patched.PostTickInterval(15);
			return Patched.severity;
		}
	}

	[MemoryDiagnoser]
	[SimpleJob(warmupCount: 3, iterationCount: 5)]
	public class ManyEmptyBench : HediffBenchBase
	{
		// One active comp among eight: the skip has to pay for the prefix overhead first.
		protected override BenchComp[] CreateComps()
		{
			var comps = new BenchComp[8];
			comps[0] = new SeverityComp();
			for (var i = 1; i < comps.Length; i++)
				comps[i] = new EmptyComp();
			return comps;
		}

		protected override Plan CreatePlan()
			=> new Plan { TickMask = 0b00000001UL, TickCount = 1, IntervalMask = 0b00000001UL, IntervalCount = 1 };

		[Benchmark(Baseline = true)]
		public float Vanilla_PostTick()
		{
			Vanilla.severity = 0f;
			Vanilla.PostTick();
			return Vanilla.severity;
		}

		[Benchmark]
		public float Optimized_PostTick()
		{
			Patched.severity = 0f;
			Patched.PostTick();
			return Patched.severity;
		}
	}

	[MemoryDiagnoser]
	[SimpleJob(warmupCount: 3, iterationCount: 5)]
	public class VeryManyEmptyBench : HediffBenchBase
	{
		// One active comp among sixteen, to locate the point where skipping clearly wins.
		protected override BenchComp[] CreateComps()
		{
			var comps = new BenchComp[16];
			comps[0] = new SeverityComp();
			for (var i = 1; i < comps.Length; i++)
				comps[i] = new EmptyComp();
			return comps;
		}

		protected override Plan CreatePlan()
			=> new Plan { TickMask = 0b0000000000000001UL, TickCount = 1, IntervalMask = 0b0000000000000001UL, IntervalCount = 1 };

		[Benchmark(Baseline = true)]
		public float Vanilla_PostTick()
		{
			Vanilla.severity = 0f;
			Vanilla.PostTick();
			return Vanilla.severity;
		}

		[Benchmark]
		public float Optimized_PostTick()
		{
			Patched.severity = 0f;
			Patched.PostTick();
			return Patched.severity;
		}
	}

	[MemoryDiagnoser]
	[SimpleJob(warmupCount: 3, iterationCount: 5)]
	public class OneEmptyBench : HediffBenchBase
	{
		// Exactly one comp and it does not implement the phase: everything is skipped.
		private BenchHediff _free;
		private BenchHediff _compact;

		protected override BenchComp[] CreateComps()
			=> new BenchComp[] { new EmptyComp() };

		protected override Plan CreatePlan()
			=> new Plan { TickMask = 0UL, TickCount = 0, IntervalMask = 0UL, IntervalCount = 0 };

		protected override void ExtraSetup()
		{
			_free = BenchSetup.Create<FreePatchedHediff>(CreatePlan(), CreateComps());
			_compact = BenchSetup.Create<CompactHediff>(CreatePlan(), CreateComps());
		}

		[Benchmark(Baseline = true)]
		public float Vanilla_PostTick()
		{
			Vanilla.severity = 0f;
			Vanilla.PostTick();
			return Vanilla.severity;
		}

		[Benchmark]
		public float HarmonyPrefix_PostTick()
		{
			Patched.severity = 0f;
			Patched.PostTick();
			return Patched.severity;
		}

		[Benchmark]
		public float FreePatch_PostTick()
		{
			_free.severity = 0f;
			_free.PostTick();
			return _free.severity;
		}

		[Benchmark]
		public float CompactList_PostTick()
		{
			_compact.severity = 0f;
			_compact.PostTick();
			return _compact.severity;
		}
	}

	[MemoryDiagnoser]
	[SimpleJob(warmupCount: 3, iterationCount: 5)]
	public class HarmonyOverheadBench : HediffBenchBase
	{
		private BenchHediff _noop;

		protected override BenchComp[] CreateComps()
			=> new BenchComp[] { new SeverityComp(), new EmptyComp() };

		protected override Plan CreatePlan()
			=> new Plan { TickMask = 0b01UL, TickCount = 1, IntervalMask = 0b01UL, IntervalCount = 1 };

		protected override void ExtraSetup()
			=> _noop = BenchSetup.Create<NoopHediff>(CreatePlan(), CreateComps());

		[Benchmark(Baseline = true)]
		public float Vanilla_PostTick()
		{
			Vanilla.severity = 0f;
			Vanilla.PostTick();
			return Vanilla.severity;
		}

		[Benchmark]
		public float HarmonyPrefixOnly_PostTick()
		{
			_noop.severity = 0f;
			_noop.PostTick();
			return _noop.severity;
		}
	}

	[MemoryDiagnoser]
	[SimpleJob(warmupCount: 3, iterationCount: 5)]
	public class FreePatchOneOfTwoBench : HediffBenchBase
	{
		// The classic injury layout: one implementing comp + one empty comp.
		private BenchHediff _free;
		private BenchHediff _compact;

		protected override BenchComp[] CreateComps()
			=> new BenchComp[] { new SeverityComp(), new EmptyComp() };

		protected override Plan CreatePlan()
			=> new Plan { TickMask = 0b01UL, TickCount = 1, IntervalMask = 0b01UL, IntervalCount = 1 };

		protected override void ExtraSetup()
		{
			_free = BenchSetup.Create<FreePatchedHediff>(CreatePlan(), CreateComps());
			_compact = BenchSetup.Create<CompactHediff>(CreatePlan(), CreateComps());
		}

		[Benchmark(Baseline = true)]
		public float Vanilla_PostTick()
		{
			Vanilla.severity = 0f;
			Vanilla.PostTick();
			return Vanilla.severity;
		}

		[Benchmark]
		public float HarmonyPrefix_PostTick()
		{
			Patched.severity = 0f;
			Patched.PostTick();
			return Patched.severity;
		}

		[Benchmark]
		public float FreePatch_PostTick()
		{
			_free.severity = 0f;
			_free.PostTick();
			return _free.severity;
		}

		[Benchmark]
		public float CompactList_PostTick()
		{
			_compact.severity = 0f;
			_compact.PostTick();
			return _compact.severity;
		}
	}

	[MemoryDiagnoser]
	[SimpleJob(warmupCount: 3, iterationCount: 5)]
	public class FreePatchTwoOfThreeBench : HediffBenchBase
	{
		private BenchHediff _free;
		private BenchHediff _compact;

		protected override BenchComp[] CreateComps()
			=> new BenchComp[] { new SeverityComp(), new EmptyComp(), new EmptyComp() };

		protected override Plan CreatePlan()
			=> new Plan { TickMask = 0b001UL, TickCount = 1, IntervalMask = 0b001UL, IntervalCount = 1 };

		protected override void ExtraSetup()
		{
			_free = BenchSetup.Create<FreePatchedHediff>(CreatePlan(), CreateComps());
			_compact = BenchSetup.Create<CompactHediff>(CreatePlan(), CreateComps());
		}

		[Benchmark(Baseline = true)]
		public float Vanilla_PostTick()
		{
			Vanilla.severity = 0f;
			Vanilla.PostTick();
			return Vanilla.severity;
		}

		[Benchmark]
		public float HarmonyPrefix_PostTick()
		{
			Patched.severity = 0f;
			Patched.PostTick();
			return Patched.severity;
		}

		[Benchmark]
		public float FreePatch_PostTick()
		{
			_free.severity = 0f;
			_free.PostTick();
			return _free.severity;
		}

		[Benchmark]
		public float CompactList_PostTick()
		{
			_compact.severity = 0f;
			_compact.PostTick();
			return _compact.severity;
		}
	}

	[MemoryDiagnoser]
	[SimpleJob(warmupCount: 3, iterationCount: 5)]
	public class FreePatchManyEmptyBench : HediffBenchBase
	{
		private BenchHediff _free;
		private BenchHediff _compact;

		protected override BenchComp[] CreateComps()
		{
			var comps = new BenchComp[8];
			comps[0] = new SeverityComp();
			for (var i = 1; i < comps.Length; i++)
				comps[i] = new EmptyComp();
			return comps;
		}

		protected override Plan CreatePlan()
			=> new Plan { TickMask = 0b00000001UL, TickCount = 1, IntervalMask = 0b00000001UL, IntervalCount = 1 };

		protected override void ExtraSetup()
		{
			_free = BenchSetup.Create<FreePatchedHediff>(CreatePlan(), CreateComps());
			_compact = BenchSetup.Create<CompactHediff>(CreatePlan(), CreateComps());
		}

		[Benchmark(Baseline = true)]
		public float Vanilla_PostTick()
		{
			Vanilla.severity = 0f;
			Vanilla.PostTick();
			return Vanilla.severity;
		}

		[Benchmark]
		public float HarmonyPrefix_PostTick()
		{
			Patched.severity = 0f;
			Patched.PostTick();
			return Patched.severity;
		}

		[Benchmark]
		public float FreePatch_PostTick()
		{
			_free.severity = 0f;
			_free.PostTick();
			return _free.severity;
		}

		[Benchmark]
		public float CompactList_PostTick()
		{
			_compact.severity = 0f;
			_compact.PostTick();
			return _compact.severity;
		}
	}
}
