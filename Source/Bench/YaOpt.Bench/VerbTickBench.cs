using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace YaOpt.Bench
{
	/// <summary>
	/// Prices the three <c>VerbTracker.VerbsTick</c> shapes: the vanilla loop, the former load-time
	/// body replacement (<c>ldarg.0; call PrepatcherMethods.TryVerbsTickFastPath; ret</c>), and the
	/// current prepended guard (<c>ldsfld Active; brfalse original; ldarg.0; call
	/// TryVerbsTickFastPath; brfalse original; ret</c> before the untouched vanilla body). Run with
	/// <c>--verbtick</c>.
	/// </summary>
	/// <remarks>
	/// The variants are emitted with Reflection.Emit so the IL matches what Cecil writes into
	/// Assembly-CSharp: the replacement is one direct call, the guard is two extra instructions ahead
	/// of the real loop, and the no-gate variant models a Harmony transpiler installed only when the
	/// option is active. <c>FakeVerb.VerbTick</c> is NoInlining to match vanilla's ~150-byte method,
	/// which the JIT does not inline either. Plans are pre-audited so every sample measures the steady
	/// state; only the per-call check is timed.
	/// </remarks>
	internal static class VerbTickBench
	{
		private const int TrackerCount = 256;
		private const int Samples = 9;
		private const int TicksPerSample = 10_000;
		private const int WarmupTicks = 5_000;
		private const int PrewarmTicks = 60_000;

		private const byte ModeScan = 1;
		private const byte ModeWalk = 2;
		private const byte ModeAllMelee = 3;

		private static readonly FieldInfo TrackerVerbsField =
			typeof(FakeTracker).GetField(nameof(FakeTracker.verbs));
		private static readonly MethodInfo ListGetItem =
			typeof(List<FakeVerb>).GetProperty("Item").GetGetMethod();
		private static readonly MethodInfo ListGetCount =
			typeof(List<FakeVerb>).GetProperty(nameof(List<FakeVerb>.Count)).GetGetMethod();
		private static readonly MethodInfo VerbTickMethod =
			typeof(FakeVerb).GetMethod(nameof(FakeVerb.VerbTick));
		private static readonly MethodInfo OldOnMethod =
			typeof(VerbTickBench).GetMethod(nameof(OldHelperOn), BindingFlags.NonPublic | BindingFlags.Static);
		private static readonly MethodInfo OldOffMethod =
			typeof(VerbTickBench).GetMethod(nameof(OldHelperOff), BindingFlags.NonPublic | BindingFlags.Static);
		private static readonly MethodInfo SkipMethod =
			typeof(VerbTickBench).GetMethod(nameof(SkipVerbsTick), BindingFlags.NonPublic | BindingFlags.Static);
		private static readonly FieldInfo GateOnField =
			typeof(GateOn).GetField(nameof(GateOn.Active), BindingFlags.NonPublic | BindingFlags.Static);
		private static readonly FieldInfo GateOffField =
			typeof(GateOff).GetField(nameof(GateOff.Active), BindingFlags.NonPublic | BindingFlags.Static);

		private static long _sink;

		private enum Variant
		{
			Vanilla,
			OldOn,
			OldOff,
			NewOn,
			NewOff,
			NewNoGate
		}

		private enum VState
		{
			Idle,
			Bursting
		}

		private struct Plan
		{
			public List<FakeVerb> Source;
			public int Version;
			public byte Mode;
		}

		private sealed class FakeVerb
		{
			public VState state;
			public List<int> maintainedEffecters = new List<int>(0);
			public int touch;

			[MethodImpl(MethodImplOptions.NoInlining)]
			public void VerbTick()
			{
				if (state == VState.Bursting)
					touch++;
				var effecters = maintainedEffecters;
				for (var i = effecters.Count - 1; i >= 0; i--)
					touch++;
			}
		}

		private sealed class FakeTracker
		{
			public List<FakeVerb> verbs;
			public Plan plan;
		}

		/// <summary>Gate whose readonly latch is resolved once, like VerbTickGate.Active.</summary>
		private static class GateOn
		{
			internal static readonly bool Active = Resolve(true);
		}

		private static class GateOff
		{
			internal static readonly bool Active = Resolve(false);
		}

		private static bool Resolve(bool value)
		{
			return value;
		}

		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
		private static extern ref int UVersion<T>(List<T> list);

		/// <summary>Steady-state copy of PrepatcherMethods.TryVerbsTickFastPath, referencing a readonly gate.</summary>
		[MethodImpl(MethodImplOptions.NoInlining)]
		private static void OldHelperOn(FakeTracker tracker)
		{
			OldCore(tracker, GateOn.Active);
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static void OldHelperOff(FakeTracker tracker)
		{
			OldCore(tracker, GateOff.Active);
		}

		private static void OldCore(FakeTracker tracker, bool active)
		{
			var verbs = tracker.verbs;
			if (verbs == null)
				return;

			if (active)
			{
				ref var plan = ref tracker.plan;
				if (!ReferenceEquals(plan.Source, verbs) || plan.Version != UVersion(verbs))
				{
					plan.Source = verbs;
					plan.Version = UVersion(verbs);
					plan.Mode = ModeScan;
				}

				if (plan.Mode == ModeAllMelee)
					return;

				if (plan.Mode == ModeScan)
				{
					for (var i = 0; i < verbs.Count; i++)
					{
						var verb = verbs[i];
						if (verb.state == VState.Bursting || verb.maintainedEffecters.Count > 0)
							verb.VerbTick();
					}
					return;
				}
			}

			for (var i = 0; i < verbs.Count; i++)
				verbs[i].VerbTick();
		}

		/// <summary>
		/// Proposed helper: returns true when the whole tick was handled (including the null-list
		/// no-op), false when the untouched vanilla body must run (ModeWalk).
		/// </summary>
		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool SkipVerbsTick(FakeTracker tracker)
		{
			var verbs = tracker.verbs;
			if (verbs == null)
				return true;

			ref var plan = ref tracker.plan;
			if (!ReferenceEquals(plan.Source, verbs) || plan.Version != UVersion(verbs))
			{
				plan.Source = verbs;
				plan.Version = UVersion(verbs);
				plan.Mode = ModeScan;
			}

			if (plan.Mode == ModeAllMelee)
				return true;

			if (plan.Mode == ModeScan)
			{
				for (var i = 0; i < verbs.Count; i++)
				{
					var verb = verbs[i];
					if (verb.state == VState.Bursting || verb.maintainedEffecters.Count > 0)
						verb.VerbTick();
				}
				return true;
			}

			return false;
		}

		internal static void Run()
		{
			var variants = new Dictionary<Variant, Action<FakeTracker[]>>
			{
				[Variant.Vanilla] = BuildTickAll("TickAll_Vanilla", Variant.Vanilla, null),
				[Variant.OldOn] = BuildTickAll("TickAll_OldOn", Variant.OldOn, null),
				[Variant.OldOff] = BuildTickAll("TickAll_OldOff", Variant.OldOff, null),
				[Variant.NewOn] = BuildTickAll("TickAll_NewOn", Variant.NewOn, GateOnField),
				[Variant.NewOff] = BuildTickAll("TickAll_NewOff", Variant.NewOff, GateOffField),
				[Variant.NewNoGate] = BuildTickAll("TickAll_NewNoGate", Variant.NewNoGate, null)
			};

			// Prewarm every variant before the first sample so tiered compilation settles once,
			// rather than letting whichever variant runs first measure its tier-0 body.
			var prewarm = CreateTrackers(verbs: 2, mode: ModeScan, bursting: false, nullList: false);
			foreach (var tickAll in variants.Values)
			{
				for (var i = 0; i < PrewarmTicks; i++)
					tickAll(prewarm);
			}
			System.Threading.Thread.Sleep(200);

			Console.WriteLine("VerbTracker.VerbsTick microbenchmark (ns per tracker call, lower is better)");
			Console.WriteLine("256 trackers per tick, median of 9 samples, plans pre-audited");
			Console.WriteLine();

			RunScenario("Scan / 2 idle verbs", CreateTrackers(verbs: 2, mode: ModeScan, bursting: false, nullList: false),
				variants, Variant.Vanilla, Variant.OldOn, Variant.NewOn, Variant.NewNoGate);
			RunScenario("Scan / 4 idle verbs", CreateTrackers(verbs: 4, mode: ModeScan, bursting: false, nullList: false),
				variants, Variant.Vanilla, Variant.OldOn, Variant.NewOn, Variant.NewNoGate);
			RunScenario("Scan / 1 bursting + 1 idle", CreateTrackers(verbs: 2, mode: ModeScan, bursting: true, nullList: false),
				variants, Variant.Vanilla, Variant.OldOn, Variant.NewOn, Variant.NewNoGate);
			RunScenario("AllMelee / 1 melee verb", CreateTrackers(verbs: 1, mode: ModeAllMelee, bursting: false, nullList: false),
				variants, Variant.Vanilla, Variant.OldOn, Variant.NewOn, Variant.NewNoGate);
			RunScenario("Null list / empty trackers", CreateTrackers(verbs: 0, mode: ModeScan, bursting: false, nullList: true),
				variants, Variant.Vanilla, Variant.OldOn, Variant.NewOn, Variant.NewNoGate);
			RunScenario("Gate off (conflict ban) / 2 idle verbs", CreateTrackers(verbs: 2, mode: ModeScan, bursting: false, nullList: false),
				variants, Variant.Vanilla, Variant.OldOff, Variant.NewOff);
			RunScenario("ModeWalk fallback / 2 idle verbs", CreateTrackers(verbs: 2, mode: ModeWalk, bursting: false, nullList: false),
				variants, Variant.Vanilla, Variant.OldOn, Variant.NewOn);

			Console.WriteLine("(sink " + _sink + ")");
		}

		private static FakeTracker[] CreateTrackers(int verbs, byte mode, bool bursting, bool nullList)
		{
			var result = new FakeTracker[TrackerCount];
			for (var t = 0; t < result.Length; t++)
			{
				var tracker = new FakeTracker();
				if (nullList)
				{
					tracker.verbs = null;
					result[t] = tracker;
					continue;
				}

				var list = new List<FakeVerb>(verbs);
				for (var v = 0; v < verbs; v++)
				{
					var verb = new FakeVerb
					{
						state = bursting && v == 0 ? VState.Bursting : VState.Idle
					};
					list.Add(verb);
				}
				tracker.verbs = list;
				tracker.plan = new Plan
				{
					Source = list,
					Version = UVersion(list),
					Mode = mode
				};
				result[t] = tracker;
			}
			return result;
		}

		private static void RunScenario(string name, FakeTracker[] trackers,
			Dictionary<Variant, Action<FakeTracker[]>> variants, params Variant[] order)
		{
			Console.WriteLine(name);
			var vanilla = 0.0;
			foreach (var variant in order)
			{
				var ns = Measure(variants[variant], trackers);
				if (variant == Variant.Vanilla)
					vanilla = ns;
				var ratio = vanilla > 0 ? ns / vanilla : 0;
				Console.WriteLine("  " + variant.ToString().PadRight(11) + ns.ToString("0.000").PadLeft(9) +
					" ns   " + ratio.ToString("0.00").PadLeft(6) + "x");
			}
			Console.WriteLine();
		}

		private static double Measure(Action<FakeTracker[]> tickAll, FakeTracker[] trackers)
		{
			for (var i = 0; i < WarmupTicks; i++)
				tickAll(trackers);

			var results = new double[Samples];
			var callsPerSample = (double)TicksPerSample * TrackerCount;
			for (var sample = 0; sample < Samples; sample++)
			{
				var start = Stopwatch.GetTimestamp();
				for (var i = 0; i < TicksPerSample; i++)
					tickAll(trackers);
				var end = Stopwatch.GetTimestamp();
				results[sample] = (end - start) * 1e9 / Stopwatch.Frequency / callsPerSample;
			}
			Array.Sort(results);
			_sink = (long)(results[Samples / 2] * 1000);
			return results[Samples / 2];
		}

		private static Action<FakeTracker[]> BuildTickAll(string name, Variant variant, FieldInfo gateField)
		{
			var dm = new DynamicMethod(name, typeof(void), new[] { typeof(FakeTracker[]) },
				typeof(VerbTickBench).Module, true);
			var il = dm.GetILGenerator();
			var lT = il.DeclareLocal(typeof(int));
			var lTracker = il.DeclareLocal(typeof(FakeTracker));
			var lVerbs = il.DeclareLocal(typeof(List<FakeVerb>));
			var lI = il.DeclareLocal(typeof(int));
			var lBodyEnd = il.DefineLabel();

			// for (int t = 0; t < trackers.Length; t++)
			il.Emit(OpCodes.Ldc_I4_0);
			il.Emit(OpCodes.Stloc, lT);
			var lCond = il.DefineLabel();
			var lLoop = il.DefineLabel();
			il.Emit(OpCodes.Br, lCond);
			il.MarkLabel(lLoop);
			il.Emit(OpCodes.Ldarg_0);
			il.Emit(OpCodes.Ldloc, lT);
			il.Emit(OpCodes.Ldelem_Ref);
			il.Emit(OpCodes.Stloc, lTracker);

			switch (variant)
			{
				case Variant.Vanilla:
					EmitVanillaBody(il, lTracker, lVerbs, lI);
					break;
				case Variant.OldOn:
					il.Emit(OpCodes.Ldloc, lTracker);
					il.Emit(OpCodes.Call, OldOnMethod);
					break;
				case Variant.OldOff:
					il.Emit(OpCodes.Ldloc, lTracker);
					il.Emit(OpCodes.Call, OldOffMethod);
					break;
				case Variant.NewOn:
				case Variant.NewOff:
				case Variant.NewNoGate:
				{
					var lOriginal = il.DefineLabel();
					if (gateField != null)
					{
						il.Emit(OpCodes.Ldsfld, gateField);
						il.Emit(OpCodes.Brfalse, lOriginal);
					}
					il.Emit(OpCodes.Ldloc, lTracker);
					il.Emit(OpCodes.Call, SkipMethod);
					il.Emit(OpCodes.Brfalse, lOriginal);
					il.Emit(OpCodes.Br, lBodyEnd);
					il.MarkLabel(lOriginal);
					EmitVanillaBody(il, lTracker, lVerbs, lI);
					break;
				}
			}

			il.MarkLabel(lBodyEnd);
			il.Emit(OpCodes.Ldloc, lT);
			il.Emit(OpCodes.Ldc_I4_1);
			il.Emit(OpCodes.Add);
			il.Emit(OpCodes.Stloc, lT);
			il.MarkLabel(lCond);
			il.Emit(OpCodes.Ldloc, lT);
			il.Emit(OpCodes.Ldarg_0);
			il.Emit(OpCodes.Ldlen);
			il.Emit(OpCodes.Conv_I4);
			il.Emit(OpCodes.Blt, lLoop);
			il.Emit(OpCodes.Ret);

			return (Action<FakeTracker[]>)dm.CreateDelegate(typeof(Action<FakeTracker[]>));
		}

		/// <summary>Emits the exact vanilla loop over tracker.verbs.</summary>
		private static void EmitVanillaBody(ILGenerator il, LocalBuilder tracker, LocalBuilder verbs, LocalBuilder i)
		{
			var lSkip = il.DefineLabel();
			var lCond = il.DefineLabel();
			var lLoop = il.DefineLabel();

			il.Emit(OpCodes.Ldloc, tracker);
			il.Emit(OpCodes.Ldfld, TrackerVerbsField);
			il.Emit(OpCodes.Stloc, verbs);
			il.Emit(OpCodes.Ldloc, verbs);
			il.Emit(OpCodes.Brfalse, lSkip);
			il.Emit(OpCodes.Ldc_I4_0);
			il.Emit(OpCodes.Stloc, i);
			il.Emit(OpCodes.Br, lCond);

			il.MarkLabel(lLoop);
			il.Emit(OpCodes.Ldloc, verbs);
			il.Emit(OpCodes.Ldloc, i);
			il.Emit(OpCodes.Callvirt, ListGetItem);
			il.Emit(OpCodes.Callvirt, VerbTickMethod);
			il.Emit(OpCodes.Ldloc, i);
			il.Emit(OpCodes.Ldc_I4_1);
			il.Emit(OpCodes.Add);
			il.Emit(OpCodes.Stloc, i);

			il.MarkLabel(lCond);
			il.Emit(OpCodes.Ldloc, i);
			il.Emit(OpCodes.Ldloc, verbs);
			il.Emit(OpCodes.Callvirt, ListGetCount);
			il.Emit(OpCodes.Blt, lLoop);
			il.MarkLabel(lSkip);
		}
	}
}