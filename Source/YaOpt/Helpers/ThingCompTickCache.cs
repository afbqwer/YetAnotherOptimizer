using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;
using YaOpt.Prepatch;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Decides, once per thing, which of its comps actually implement each tick phase.
	/// </summary>
	/// <remarks>
	/// The four <c>ThingWithComps.Tick*</c> methods walk every comp and call a virtual that most comp
	/// classes never override, so each empty comp costs a dispatch per tick for nothing. A thing's comp
	/// list is built from <c>ThingDef.comps</c> in <c>InitializeComps</c> and vanilla never adds or
	/// removes entries after that, so which phases a comp implements is fixed for the object's lifetime
	/// and the answer can be cached as one 64-bit mask per phase.
	///
	/// A mask is only usable while the list it was derived from is still the live one, and
	/// <c>(list reference, List._version)</c> is a complete signature of that: replacing the field
	/// changes the reference, and <c>Add</c>, <c>Remove</c>, <c>Insert</c>, <c>Clear</c> or an indexer
	/// write bumps <c>_version</c>. Both are read once before the first callback, so no check is needed
	/// between callbacks; a mutation made inside a callback is caught on the next tick, and the
	/// per-index <c>Count</c> clamp keeps the current walk from throwing meanwhile.
	///
	/// The stamp is an injected field on <see cref="ThingWithComps"/>, so an object with no plan yet is
	/// simply a zero-valued stamp. After a save load every thing is a new instance and its list is
	/// rebuilt from the def, which means the stamps start empty while the per-def plans survive, because
	/// <see cref="ThingDef"/> instances are not recreated by loading.
	/// </remarks>
	/// <seealso cref="Patches.Verse_ThingWithComps_CompTick"/>
	/// <seealso cref="EmptyCompTickCompatibility"/>
	public static class ThingCompTickCache
	{
		private const int TickPhase = 0;
		private const int IntervalPhase = 1;
		private const int RarePhase = 2;
		private const int LongPhase = 3;
		private const int AllPhases = 15;

		/// <summary>A mask describes one bit per comp, so longer lists cannot be represented.</summary>
		private const int MaxComps = 64;

		/// <summary>
		/// One skippable call is enough to use the walk. Both answers pay the entry validation, because the
		/// prefix is attached either way, so declining only adds the vanilla walk on top of it. Measured on
		/// .NET 10 with two empty comps: 1.03x with the skip, 0.87x while declining it.
		/// </summary>
		private const int MinSkipped = 1;

		/// <summary>Value written through the injected stamp during <see cref="Resolve"/>.</summary>
		private const int ProbeVersion = 0x5A17;

		/// <summary>Per-object proof that a plan still describes the live comp list.</summary>
		public struct Stamp
		{
			/// <summary>The list the plan was derived from, null until the first tick builds one.</summary>
			public List<ThingComp> Source;

			/// <summary><c>List._version</c> of that list when the plan was derived.</summary>
			public int Version;

			/// <summary>The plan to apply, either shared by its def or private to this thing.</summary>
			public Plan Plan;
		}

		/// <summary>Which comp indices implement each tick phase, as one bit per index.</summary>
		public sealed class Plan
		{
			/// <summary>The exact runtime comp types this plan describes.</summary>
			public Type[] Types;

			public ulong TickMask;
			public ulong IntervalMask;
			public ulong RareMask;
			public ulong LongMask;

			public int TickCount;
			public int IntervalCount;
			public int RareCount;
			public int LongCount;

			public int Count;
		}

		private static readonly Type[] IntervalParameters = { typeof(int) };

		private static readonly Dictionary<Type, byte> TypePhases = new Dictionary<Type, byte>(128);

		private static readonly Dictionary<ThingDef, Plan> DefPlans = new Dictionary<ThingDef, Plan>(128);

		private static readonly string[] PhaseMethodNames =
		{
			nameof(ThingComp.CompTick),
			nameof(ThingComp.CompTickInterval),
			nameof(ThingComp.CompTickRare),
			nameof(ThingComp.CompTickLong),
		};

		/// <summary>
		/// The four vanilla walks. <c>Tick</c> and <c>TickInterval</c> are protected overrides, so the names
		/// cannot come from <c>nameof</c>; they are matched against <c>ThingWithComps</c> only.
		/// </summary>
		internal static readonly string[] TargetNames = { "Tick", "TickInterval", "TickRare", "TickLong" };

		private static bool _probed;

		private static bool _probePassed;

		private static bool _runtimeChecked;

		/// <summary>Set when a conflict appeared after the patch was installed.</summary>
		internal static bool Blocked;

		/// <summary>Set when patching itself failed, which must not be retried every tick.</summary>
		internal static bool BlockedByFailure;

		internal static readonly MethodBase[] Targets =
		{
			AccessTools.Method(typeof(ThingWithComps), TargetNames[0]),
			AccessTools.Method(typeof(ThingWithComps), TargetNames[1], IntervalParameters),
			AccessTools.Method(typeof(ThingWithComps), TargetNames[2]),
			AccessTools.Method(typeof(ThingWithComps), TargetNames[3]),
		};

		private static readonly MethodBase[] PhaseTargets =
		{
			AccessTools.Method(typeof(ThingComp), nameof(ThingComp.CompTick)),
			AccessTools.Method(typeof(ThingComp), nameof(ThingComp.CompTickInterval)),
			AccessTools.Method(typeof(ThingComp), nameof(ThingComp.CompTickRare)),
			AccessTools.Method(typeof(ThingComp), nameof(ThingComp.CompTickLong)),
		};

		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "comps")]
		private static extern ref List<ThingComp> UComps(ThingWithComps thing);

		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
		private static extern ref int UVersion<T>(List<T> list);

		/// <summary>
		/// Proves the three field paths the walk depends on really work: the injected stamp, the private
		/// vanilla list field, and <c>List._version</c>. An unusable <see cref="UnsafeAccessor"/> or a
		/// missing injected field fails per call rather than at patch time, so it has to be settled first.
		/// </summary>
		internal static bool Resolve()
		{
			if (_probed)
				return _probePassed;
			_probed = true;

			try
			{
				var thing = (ThingWithComps)RuntimeHelpers.GetUninitializedObject(typeof(ThingWithComps));
				var list = new List<ThingComp>();
				UComps(thing) = list;
				if (!ReferenceEquals(UComps(thing), list))
					return false;

				var before = UVersion(list);
				list.Add(null);
				if (UVersion(list) == before)
					return false;

				ref var stamp = ref PrepatcherFields.CompTickCache(thing);
				stamp.Source = list;
				stamp.Version = ProbeVersion;
				_probePassed = ReferenceEquals(stamp.Source, list) && stamp.Version == ProbeVersion &&
					BasePhasesAreEmpty();
			}
			catch (Exception)
			{
				_probePassed = false;
			}
			return _probePassed;
		}

		/// <summary>
		/// Confirms the premise the masks rest on instead of assuming it: a comp that inherits a phase
		/// method unchanged has nothing to run, which is only true while those methods on
		/// <see cref="ThingComp"/> are still empty. If the base ever grows behavior the inherited call has to
		/// go through, and no accessibility test would reveal that, so the body is read once. Harmony
		/// patches on the same methods are covered by <see cref="FindConflict"/>; this covers the base body
		/// itself.
		/// </summary>
		private static bool BasePhasesAreEmpty()
		{
			for (var i = 0; i < PhaseTargets.Length; i++)
			{
				var body = (PhaseTargets[i] as MethodInfo)?.GetMethodBody();
				var il = body?.GetILAsByteArray();
				if (il == null || il.Length == 0)
					return false;

				// Single-byte opcodes only, so a real instruction anywhere in the body fails the test.
				var sawRet = false;
				for (var b = 0; b < il.Length; b++)
				{
					if (il[b] == OpCodes.Ret.Value)
					{
						sawRet = true;
						continue;
					}
					if (il[b] != OpCodes.Nop.Value)
						return false;
				}
				if (!sawRet)
					return false;
			}
			return true;
		}

		/// <summary>Drops every plan, used before reinstalling the patches.</summary>
		internal static void Reset()
		{
			DefPlans.Clear();
			Blocked = false;
			BlockedByFailure = false;
			_runtimeChecked = false;
		}

		/// <summary>True when the walk may run, after one late-conflict recheck.</summary>
		private static bool CanRun()
		{
			if (!YaOptGlobal.IsInMainThread || !PrepatcherState.ThingCompTickActive || Blocked ||
				BlockedByFailure)
				return false;

			if (!_runtimeChecked)
			{
				_runtimeChecked = true;
				var conflict = FindConflict();
				if (conflict != null)
				{
					Blocked = true;
					YaOptMod.Warning("Empty comp tick skipping stopped after patching: " + conflict);
					return false;
				}
			}
			return true;
		}

		/// <summary>
		/// Returns the plan for the live list, or null when nothing can be applied. A stamp is reused only
		/// while the list is the same object at the same version.
		/// </summary>
		private static Plan Acquire(ThingWithComps thing, List<ThingComp> comps, int count)
		{
			ref var stamp = ref PrepatcherFields.CompTickCache(thing);
			var plan = stamp.Plan;
			if (plan != null && ReferenceEquals(stamp.Source, comps) && stamp.Version == UVersion(comps))
				return plan;

			plan = Build(thing, comps, count);
			if (plan == null)
				return null;

			stamp.Plan = plan;
			stamp.Source = comps;
			stamp.Version = UVersion(comps);
			return plan;
		}

		private static Plan Build(ThingWithComps thing, List<ThingComp> comps, int count)
		{
			var def = thing.def;
			if (def != null)
			{
				Plan shared;
				if (!DefPlans.TryGetValue(def, out shared))
					shared = Publish(def, count);

				if (shared != null && Matches(shared, comps, count))
					return shared;
			}
			return Compute(comps, count);
		}

		/// <summary>
		/// Derives a plan from the def's declared comp classes so instances that match it share one object.
		/// A def whose declaration cannot describe the list simply gets no cached plan.
		/// </summary>
		private static Plan Publish(ThingDef def, int count)
		{
			var props = def.comps;
			if (props == null || props.Count != count || count > MaxComps)
				return null;

			var plan = new Plan { Count = count, Types = new Type[count] };
			for (var i = 0; i < count; i++)
			{
				var prop = props[i];
				var type = prop?.compClass;
				if (type == null)
					return null;

				plan.Types[i] = type;
				AddPhase(plan, i, TypePhasesOf(type));
			}

			DefPlans[def] = plan;
			return plan;
		}

		/// <summary>Checks a shared plan against a live list, element by element and type by type.</summary>
		private static bool Matches(Plan plan, List<ThingComp> comps, int count)
		{
			var types = plan.Types;
			if (types == null || types.Length != count)
				return false;

			for (var i = 0; i < count; i++)
			{
				var comp = comps[i];
				if (comp == null || comp.GetType() != types[i])
					return false;
			}
			return true;
		}

		private static Plan Compute(List<ThingComp> comps, int count)
		{
			var plan = new Plan { Count = count, Types = new Type[count] };
			for (var i = 0; i < count; i++)
			{
				var comp = comps[i];
				if (comp == null)
				{
					AddPhase(plan, i, AllPhases);
					continue;
				}

				var type = comp.GetType();
				plan.Types[i] = type;
				AddPhase(plan, i, TypePhasesOf(type));
			}
			return plan;
		}

		private static void AddPhase(Plan plan, int index, byte phases)
		{
			var bit = 1UL << index;
			if ((phases & (1 << TickPhase)) != 0)
			{
				plan.TickMask |= bit;
				plan.TickCount++;
			}
			if ((phases & (1 << IntervalPhase)) != 0)
			{
				plan.IntervalMask |= bit;
				plan.IntervalCount++;
			}
			if ((phases & (1 << RarePhase)) != 0)
			{
				plan.RareMask |= bit;
				plan.RareCount++;
			}
			if ((phases & (1 << LongPhase)) != 0)
			{
				plan.LongMask |= bit;
				plan.LongCount++;
			}
		}

		/// <summary>
		/// Which phases a comp class implements. Vanilla's four base methods are empty, so a class that
		/// inherits one of them unchanged has nothing to run. An unreadable type is treated as implementing
		/// everything, which leaves the vanilla walk intact.
		/// </summary>
		private static byte TypePhasesOf(Type type)
		{
			byte phases;
			if (TypePhases.TryGetValue(type, out phases))
				return phases;

			try
			{
				phases = 0;
				for (var i = 0; i < PhaseMethodNames.Length; i++)
				{
					if (!OverridesPhase(type, PhaseMethodNames[i],
							i == IntervalPhase ? IntervalParameters : null))
						continue;
					phases |= (byte)(1 << i);
				}
			}
			catch (Exception)
			{
				phases = AllPhases;
			}

			TypePhases[type] = phases;
			return phases;
		}

		/// <summary>
		/// True when the type declares its own implementation of a phase method. A type whose method
		/// cannot be inspected is treated as implementing it, which keeps the vanilla call.
		/// </summary>
		private static bool OverridesPhase(Type type, string name, Type[] parameters)
		{
			var method = type.GetMethod(name,
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
				parameters ?? Type.EmptyTypes, null);
			return method == null || method.DeclaringType != typeof(ThingComp);
		}

		/// <summary>
		/// Walks the comps that override <c>CompTick</c>. The count is re-read per index so a list that
		/// shrank inside a callback stops the walk instead of throwing, which is what the vanilla loop
		/// does in that situation.
		/// </summary>
		internal static bool Tick(ThingWithComps thing)
		{
			if (!CanRun())
				return false;

			var comps = UComps(thing);
			if (comps == null)
				return false;

			var count = comps.Count;
			if (count > MaxComps)
				return false;

			var plan = Acquire(thing, comps, count);
			if (plan == null || count - plan.TickCount < MinSkipped)
				return false;

			var mask = plan.TickMask;
			while (mask != 0)
			{
				var index = BitOperations.TrailingZeroCount(mask);
				if ((uint)index >= (uint)comps.Count)
					break;
				comps[index].CompTick();
				mask &= mask - 1;
			}
			return true;
		}

		internal static bool TickInterval(ThingWithComps thing, int delta)
		{
			if (!CanRun())
				return false;

			var comps = UComps(thing);
			if (comps == null)
				return false;

			var count = comps.Count;
			if (count > MaxComps)
				return false;

			var plan = Acquire(thing, comps, count);
			if (plan == null || count - plan.IntervalCount < MinSkipped)
				return false;

			var mask = plan.IntervalMask;
			while (mask != 0)
			{
				var index = BitOperations.TrailingZeroCount(mask);
				if ((uint)index >= (uint)comps.Count)
					break;
				comps[index].CompTickInterval(delta);
				mask &= mask - 1;
			}
			return true;
		}

		internal static bool TickRare(ThingWithComps thing)
		{
			if (!CanRun())
				return false;

			var comps = UComps(thing);
			if (comps == null)
				return false;

			var count = comps.Count;
			if (count > MaxComps)
				return false;

			var plan = Acquire(thing, comps, count);
			if (plan == null || count - plan.RareCount < MinSkipped)
				return false;

			var mask = plan.RareMask;
			while (mask != 0)
			{
				var index = BitOperations.TrailingZeroCount(mask);
				if ((uint)index >= (uint)comps.Count)
					break;
				comps[index].CompTickRare();
				mask &= mask - 1;
			}
			return true;
		}

		internal static bool TickLong(ThingWithComps thing)
		{
			if (!CanRun())
				return false;

			var comps = UComps(thing);
			if (comps == null)
				return false;

			var count = comps.Count;
			if (count > MaxComps)
				return false;

			var plan = Acquire(thing, comps, count);
			if (plan == null || count - plan.LongCount < MinSkipped)
				return false;

			var mask = plan.LongMask;
			while (mask != 0)
			{
				var index = BitOperations.TrailingZeroCount(mask);
				if ((uint)index >= (uint)comps.Count)
					break;
				comps[index].CompTickLong();
				mask &= mask - 1;
			}
			return true;
		}

		/// <summary>
		/// Explains why the walk must not run, or null when it may. Skipping the original loop means any
		/// patch that expected to run inside it would be lost, so every overlapping owner disables us.
		/// </summary>
		/// <remarks>
		/// Skipping also means a worker thread must never reach the stamp: <see cref="Stamp"/> is written
		/// without synchronization, so a mod that ticks pawns off the main thread disables the option even
		/// when its own patches are attached elsewhere.
		/// </remarks>
		internal static string FindConflict()
		{
			try
			{
				for (var i = 0; i < Targets.Length; i++)
				{
					// The original body is skipped, so a transpiler's rewritten instructions would never
					// run. A bool-returning prefix could already have skipped the original for us; its side
					// effects would then depend on whether ours ran first. Postfixes and finalizers still
					// run when a prefix skips the original, so they are not a conflict here.
					var reason = DescribeShortCircuitingPatches(Targets[i], i);
					if (reason != null)
						return reason;

					// These calls are skipped per comp, so every patch kind on them would be lost.
					reason = DescribeForeignPatches(PhaseTargets[i], PhaseMethodNames[i]);
					if (reason != null)
						return reason;
				}

				var parallel = GppCompatibility.DescribeParallelPawnTick();
				if (parallel != null)
					return parallel;

				var overclock = OverclockCompatibility.DescribeParallelPawnTick();
				if (overclock != null)
					return overclock;
			}
			catch (Exception ex)
			{
				return "the patch check itself failed (" + ex.GetType().Name + ")";
			}
			return null;
		}

		/// <summary>
		/// Foreign patches that would be lost because the original loop body is skipped: transpilers, and
		/// prefixes able to skip the original themselves.
		/// </summary>
		private static string DescribeShortCircuitingPatches(MethodBase target, int phase)
		{
			var info = target == null ? null : Harmony.GetPatchInfo(target);
			if (info == null)
				return null;

			var names = new List<string>(4);
			CollectForeign(info.Transpilers, "Transpiler", names);
			var prefixes = info.Prefixes;
			if (prefixes != null)
			{
				foreach (var patch in prefixes)
				{
					if (patch?.PatchMethod?.ReturnType != typeof(bool) || !IsForeign(patch.owner))
						continue;
					names.Add(patch.owner + " (Prefix)");
				}
			}

			if (names.Count == 0)
				return null;

			return "a foreign patch on ThingWithComps." + TargetNames[phase] + " could be bypassed: " +
				string.Join(", ", names);
		}

		/// <summary>
		/// Any foreign patch on a comp phase method, because empty comps are never called at all and every
		/// patch kind on those methods would then be lost.
		/// </summary>
		private static string DescribeForeignPatches(MethodBase target, string name)
		{
			var info = target == null ? null : Harmony.GetPatchInfo(target);
			if (info == null)
				return null;

			var names = new List<string>(4);
			CollectForeign(info.Prefixes, "Prefix", names);
			CollectForeign(info.Postfixes, "Postfix", names);
			CollectForeign(info.Transpilers, "Transpiler", names);
			CollectForeign(info.Finalizers, "Finalizer", names);
			if (names.Count == 0)
				return null;

			return "a foreign patch on " + name + " would be skipped for empty comps: " +
				string.Join(", ", names);
		}

		private static void CollectForeign(IEnumerable<Patch> patches, string kind, List<string> names)
		{
			if (patches == null)
				return;

			foreach (var patch in patches)
			{
				if (!IsForeign(patch?.owner))
					continue;
				names.Add(patch.owner + " (" + kind + ")");
			}
		}

		private static bool IsForeign(string owner)
		{
			// Our own prefix for the same target is not a conflict: one prefix per method, and a re-patch
			// uninstalls the previous set before installing a new one.
			return !string.IsNullOrEmpty(owner) && !IsOurs(owner);
		}

		private static bool IsOurs(string owner)
		{
			return owner.Equals("YetAnotherOptimizer", StringComparison.Ordinal) ||
				owner.StartsWith("YetAnotherOptimizer.", StringComparison.Ordinal);
		}
	}
}
