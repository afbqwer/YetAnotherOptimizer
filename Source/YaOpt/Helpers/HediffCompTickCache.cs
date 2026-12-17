using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Verse;
using YaOpt.Prepatch;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Decides, once per hediff, which of its comps actually implement each post-tick phase, and how
	/// the hediff's own virtuals should be dispatched.
	/// </summary>
	/// <remarks>
	/// <c>HediffWithComps.PostTick</c> and <c>PostTickInterval</c> walk every comp and call a virtual that
	/// most comp classes never override, so each empty comp costs a dispatch per tick for nothing. A
	/// hediff's comp list is built from <c>HediffDef.comps</c> in <c>InitializeComps</c> and vanilla never
	/// adds or removes entries after that, so which phases a comp implements is fixed for the object's
	/// lifetime and the answer can be cached as one 64-bit mask per phase.
	///
	/// A mask is only usable while the list it was derived from is still the live one, and
	/// <c>(list reference, List._version)</c> is a complete signature of that: replacing the field changes
	/// the reference, and <c>Add</c>, <c>Remove</c>, <c>Insert</c>, <c>Clear</c> or an indexer write bumps
	/// <c>_version</c>. Both are read once before the first callback, so no check is needed between
	/// callbacks; a mutation made inside a callback is caught on the next tick, and the per-index
	/// <c>Count</c> clamp keeps the current walk from throwing meanwhile.
	/// </remarks>
	/// <seealso cref="Prepatch.PrepatcherMethods.HediffPostTick"/>
	/// <seealso cref="EmptyHediffCompTickCompatibility"/>
	public static class HediffCompTickCache
	{
		private const int PostTickPhase = 0;
		private const int IntervalPhase = 1;
		private const int ShouldRemovePhase = 2;
		private const int AllPhases = 7;

		/// <summary>A mask describes one bit per comp, so longer lists cannot be represented.</summary>
		private const int MaxComps = 64;

		/// <summary>
		/// One skippable call is enough to use the walk. Both answers pay the gate and stamp validation,
		/// because the replacement body always checks the cache first, so declining only adds the vanilla
		/// walk on top of it.
		/// </summary>
		private const int MinSkipped = 1;

		/// <summary>Value written through the injected stamp during <see cref="Resolve"/>.</summary>
		private const int ProbeVersion = 0x5A17;

		/// <summary>Per-object proof that a plan still describes the live comp list.</summary>
		public struct Stamp
		{
			/// <summary>The list the plan was derived from, null until the first tick builds one.</summary>
			public List<HediffComp> Source;

			/// <summary><c>List._version</c> of that list when the plan was derived.</summary>
			public int Version;

			/// <summary>The plan to apply, either shared by its def or private to this hediff.</summary>
			public Plan Plan;

			/// <summary>
			/// Hediff virtual classification, bits of <see cref="KindTickOverride"/> etc. Zero means
			/// "not classified yet"; the classification is computed once and then read as a field.
			/// </summary>
			public byte KindFlags;
		}

		/// <summary>The runtime type overrides <see cref="Hediff.Tick"/>.</summary>
		internal const byte KindTickOverride = 1;

		/// <summary>The runtime type overrides <see cref="HediffWithComps.PostTick"/>.</summary>
		internal const byte KindPostTickOverride = 2;

		/// <summary>The runtime type overrides <see cref="HediffWithComps.PostTickInterval"/>.</summary>
		internal const byte KindPostTickIntervalOverride = 4;

		/// <summary>The runtime type overrides <see cref="Hediff.ShouldRemove"/>.</summary>
		internal const byte KindShouldRemoveOverride = 8;

		/// <summary>The runtime type derives from <see cref="HediffWithComps"/>.</summary>
		internal const byte KindIsComps = 16;

		/// <summary>Conservative answer when reflection cannot inspect the type: take every virtual.</summary>
		private const byte KindConservative = 0xFF;

		/// <summary>Which comp indices implement each post-tick phase, as one bit per index.</summary>
		public sealed class Plan
		{
			/// <summary>The exact runtime comp types this plan describes.</summary>
			public Type[] Types;

			public ulong PostTickMask;
			public ulong IntervalMask;
			public ulong ShouldRemoveMask;

			public int PostTickCount;
			public int IntervalCount;

			public int Count;
		}

		private static readonly Type[] PostTickParameters = { typeof(float).MakeByRefType() };

		private static readonly Type[] IntervalParameters =
			{ typeof(float).MakeByRefType(), typeof(int) };

		private static readonly Dictionary<Type, byte> TypePhases = new Dictionary<Type, byte>(128);

		private static readonly Dictionary<HediffDef, Plan> DefPlans =
			new Dictionary<HediffDef, Plan>(128);

		/// <summary>Type-level memo for the hediff virtual classification.</summary>
		private static readonly Dictionary<Type, byte> TypeKinds = new Dictionary<Type, byte>(128);

		private static readonly string[] PhaseMethodNames =
		{
			nameof(HediffComp.CompPostTick),
			nameof(HediffComp.CompPostTickInterval),
		};

		/// <summary>
		/// The two vanilla walks. <c>PostTick</c> and <c>PostTickInterval</c> are overrides of
		/// <see cref="Hediff"/>'s virtuals; they are matched against <see cref="HediffWithComps"/> only.
		/// </summary>
		internal static readonly string[] TargetNames = { "PostTick", "PostTickInterval" };

		private static bool _probed;

		private static bool _probePassed;

		internal static readonly MethodBase[] Targets =
		{
			AccessTools.Method(typeof(HediffWithComps), nameof(HediffWithComps.PostTick)),
			AccessTools.Method(typeof(HediffWithComps), nameof(HediffWithComps.PostTickInterval),
				new[] { typeof(int) }),
		};

		/// <summary>The health-tracker loops the fast path replaces or branches around.</summary>
		private static readonly MethodBase[] LoopTargets =
		{
			AccessTools.Method(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.HealthTick)),
			AccessTools.Method(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.HealthTickInterval),
				new[] { typeof(int) }),
		};

		private static readonly string[] LoopTargetNames = { "HealthTick", "HealthTickInterval" };

		/// <summary>
		/// Hediff-level virtuals the loop may skip on a base-empty body. <c>Hediff.TickInterval</c> is
		/// deliberately absent: it has real vanilla logic and the fast path always calls it, so a
		/// foreign patch there still runs and is not a conflict. <c>ShouldRemove</c> is also handled
		/// separately: when it is patched, the sweep falls back to the virtual call instead of
		/// disabling the whole option.
		/// </summary>
		private static readonly MethodBase[] HediffTargets =
		{
			AccessTools.Method(typeof(Hediff), nameof(Hediff.Tick)),
		};

		private static readonly string[] HediffTargetNames =
		{
			"Hediff.Tick",
		};

		private static readonly MethodBase[] ShouldRemoveTargets =
		{
			AccessTools.Method(typeof(Hediff), "get_ShouldRemove"),
			AccessTools.Method(typeof(HediffWithComps), "get_ShouldRemove"),
			AccessTools.Method(typeof(HediffComp), "get_CompShouldRemove"),
		};

		/// <summary>
		/// False when a foreign patch exists on a ShouldRemove path. The sweep then uses the virtual
		/// <c>ShouldRemove</c> (which still runs comps and <c>base.ShouldRemove</c> with its patches),
		/// while the snapshot, empty-tick skip and post-tick masks stay active.
		/// </summary>
		private static volatile bool _shouldRemoveInline = true;

		internal static bool ShouldRemoveInline => _shouldRemoveInline;

		private static void RefreshShouldRemoveInline()
		{
			var allowed = true;
			for (var i = 0; i < ShouldRemoveTargets.Length; i++)
			{
				var info = ShouldRemoveTargets[i] == null ? null : Harmony.GetPatchInfo(ShouldRemoveTargets[i]);
				if (info == null)
					continue;
				if (HasForeign(info.Prefixes) || HasForeign(info.Postfixes) ||
					HasForeign(info.Transpilers) || HasForeign(info.Finalizers))
				{
					allowed = false;
					break;
				}
			}
			_shouldRemoveInline = allowed;
		}

		private static bool HasForeign(IEnumerable<Patch> patches)
		{
			if (patches == null)
				return false;
			foreach (var patch in patches)
			{
				if (IsForeign(patch?.owner))
					return true;
			}
			return false;
		}

		private static readonly MethodBase[] PhaseTargets =
		{
			AccessTools.Method(typeof(HediffComp), nameof(HediffComp.CompPostTick), PostTickParameters),
			AccessTools.Method(typeof(HediffComp), nameof(HediffComp.CompPostTickInterval),
				IntervalParameters),
			AccessTools.Method(typeof(HediffComp), "get_CompShouldRemove"),
		};

		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
		private static extern ref int UVersion<T>(List<T> list);

		/// <summary>
		/// Proves the two field paths the walk depends on really work: the injected stamp and
		/// <c>List._version</c>. The comp list itself is a public vanilla field. An unusable
		/// <see cref="UnsafeAccessor"/> or a missing injected field fails per call rather than at patch
		/// time, so it has to be settled first.
		/// </summary>
		internal static bool Resolve()
		{
			if (_probed)
				return _probePassed;
			_probed = true;

			try
			{
				var hediff = (HediffWithComps)RuntimeHelpers.GetUninitializedObject(
					typeof(HediffWithComps));
				var list = new List<HediffComp>();
				hediff.comps = list;
				if (!ReferenceEquals(hediff.comps, list))
					return false;

				var before = UVersion(list);
				list.Add(null);
				if (UVersion(list) == before)
					return false;

				ref var stamp = ref PrepatcherFields.HediffCompTick(hediff);
				stamp.Source = list;
				stamp.Version = ProbeVersion;
				_probePassed = ReferenceEquals(stamp.Source, list) && stamp.Version == ProbeVersion &&
					BaseBodiesAreSafe();
			}
			catch (Exception)
			{
				_probePassed = false;
			}
			return _probePassed;
		}

		/// <summary>
		/// Confirms every base premise the masks and the loop fast path rest on. A comp that inherits a
		/// phase method unchanged has nothing to run, which is only true while those methods on
		/// <see cref="HediffComp"/> are still empty; the base <c>CompShouldRemove</c> must still return
		/// false, <see cref="Hediff.Tick"/> must still be an empty body, and the base
		/// <see cref="Hediff.ShouldRemove"/> must still be the severity test. If any of these grew
		/// behavior the inherited call has to go through, and no accessibility test would reveal that,
		/// so the bodies are read once. Harmony patches on the same methods are covered by
		/// <see cref="FindConflict"/>.
		/// </summary>
		private static bool BaseBodiesAreSafe()
		{
			for (var i = 0; i < PhaseTargets.Length; i++)
			{
				var body = (PhaseTargets[i] as MethodInfo)?.GetMethodBody();
				var il = body?.GetILAsByteArray();
				if (il == null || il.Length == 0)
					return false;

				// The two tick phases are empty bodies; the ShouldRemove getter returns the constant
				// false. Single-byte opcodes only, so a real instruction anywhere in the body fails it.
				if (i == ShouldRemovePhase)
				{
					if (il.Length != 2 || il[0] != OpCodes.Ldc_I4_0.Value || il[1] != OpCodes.Ret.Value)
						return false;
					continue;
				}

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

			// Hediff.Tick is the base empty body the loop skips. TickInterval keeps real logic and
			// must never be skipped; it is only checked for existence here.
			var tickBody = (AccessTools.Method(typeof(Hediff), nameof(Hediff.Tick)) as MethodInfo)
				?.GetMethodBody();
			var tickIl = tickBody?.GetILAsByteArray();
			if (tickIl == null || tickIl.Length != 1 || tickIl[0] != OpCodes.Ret.Value)
				return false;

			// The base ShouldRemove getter is `Severity <= 0f`: it has to read the severity property.
			// The exact comparison is left to the base method; a body that no longer touches Severity
			// fails the check and falls back to the virtual call.
			var removeMethod = AccessTools.Method(typeof(Hediff), "get_ShouldRemove") as MethodInfo;
			if (removeMethod == null || !ReferencesSeverityGetter(removeMethod))
				return false;
			return true;
		}

		private static bool ReferencesSeverityGetter(MethodInfo method)
		{
			try
			{
				var il = method.GetMethodBody()?.GetILAsByteArray();
				if (il == null)
					return false;

				// Resolve every call/callvirt token in the body; the base getter has exactly one, the
				// Severity property read. Other operand widths are skipped conservatively: a match on
				// the Severity getter is enough to keep the direct severity test.
				for (var i = 0; i + 4 < il.Length; i++)
				{
					if (il[i] != 0x28 && il[i] != 0x6F)
						continue;
					var token = BitConverter.ToInt32(il, i + 1);
					var called = method.Module.ResolveMethod(token);
					if (called != null && called.Name == "get_Severity")
						return true;
					i += 4;
				}
			}
			catch (Exception)
			{
				return false;
			}
			return false;
		}

		/// <summary>
		/// Classification flags for a <see cref="HediffWithComps"/>, computed once and cached on its
		/// stamp. The hot path reads the stamp field only; the type-level memo below is hit once per
		/// instance until its first classification. A type that cannot be inspected keeps every virtual
		/// call on the vanilla path.
		/// </summary>
		internal static byte GetKindFlags(HediffWithComps hediff)
		{
			ref var stamp = ref PrepatcherFields.HediffCompTick(hediff);
			if (stamp.KindFlags != 0)
				return stamp.KindFlags;

			var type = hediff.GetType();
			if (!TypeKinds.TryGetValue(type, out var flags))
			{
				flags = ClassifyTypeFlags(type);
				TypeKinds[type] = flags;
			}

			if (flags == 0)
				flags = KindConservative;
			stamp.KindFlags = flags;
			return flags;
		}

		private static byte ClassifyTypeFlags(Type type)
		{
			byte flags = KindIsComps;
			try
			{
				if (IsOverride(type, nameof(Hediff.Tick), Type.EmptyTypes, typeof(Hediff)))
					flags |= KindTickOverride;
				if (IsOverride(type, nameof(HediffWithComps.PostTick),
						Type.EmptyTypes, typeof(HediffWithComps)))
					flags |= KindPostTickOverride;
				if (IsOverride(type, nameof(HediffWithComps.PostTickInterval),
						IntervalParameters, typeof(HediffWithComps)))
					flags |= KindPostTickIntervalOverride;
				if (IsShouldRemoveOverride(type))
					flags |= KindShouldRemoveOverride;
			}
			catch (Exception)
			{
				return KindConservative;
			}
			return flags;
		}

		private static bool IsOverride(Type type, string name, Type[] parameters, Type baseType)
		{
			var method = type.GetMethod(name,
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
				parameters, null);
			return method == null || method.DeclaringType != baseType;
		}

		/// <summary>
		/// <see cref="HediffWithComps"/> itself overrides <see cref="Hediff.ShouldRemove"/> with the
		/// comps-first-then-severity logic the fast path can inline. Only a declaration outside those
		/// two base types counts as an override.
		/// </summary>
		private static bool IsShouldRemoveOverride(Type type)
		{
			var method = type.GetMethod("get_ShouldRemove",
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
				Type.EmptyTypes, null);
			if (method == null)
				return true;
			var declaring = method.DeclaringType;
			return declaring != typeof(Hediff) && declaring != typeof(HediffWithComps);
		}

		private static Plan Acquire(HediffWithComps hediff, List<HediffComp> comps, int count)
		{
			ref var stamp = ref PrepatcherFields.HediffCompTick(hediff);
			var plan = stamp.Plan;
			if (plan != null && ReferenceEquals(stamp.Source, comps) && stamp.Version == UVersion(comps))
				return plan;

			plan = Build(hediff, comps, count);
			if (plan == null)
			{
				stamp.Plan = null;
				return null;
			}

			stamp.Plan = plan;
			stamp.Source = comps;
			stamp.Version = UVersion(comps);
			return plan;
		}

		private static Plan Build(HediffWithComps hediff, List<HediffComp> comps, int count)
		{
			var def = hediff.def;
			Plan shared = null;
			if (def != null && !DefPlans.TryGetValue(def, out shared))
				shared = Publish(def, count);

			return shared != null && Matches(shared, comps, count)
				? shared
				: Compute(comps, count);
		}

		/// <summary>
		/// Derives a plan from the def's declared comp classes so instances that match it share one
		/// object. A def whose declaration cannot describe the list simply gets no cached plan.
		/// </summary>
		private static Plan Publish(HediffDef def, int count)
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
		private static bool Matches(Plan plan, List<HediffComp> comps, int count)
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

		private static Plan Compute(List<HediffComp> comps, int count)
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
			if ((phases & (1 << PostTickPhase)) != 0)
			{
				plan.PostTickMask |= bit;
				plan.PostTickCount++;
			}
			if ((phases & (1 << IntervalPhase)) != 0)
			{
				plan.IntervalMask |= bit;
				plan.IntervalCount++;
			}
			if ((phases & (1 << ShouldRemovePhase)) != 0)
				plan.ShouldRemoveMask |= bit;
		}

		/// <summary>
		/// Which phases a comp class implements. Vanilla's two base methods are empty, so a class that
		/// inherits one of them unchanged has nothing to run. An unreadable type is treated as
		/// implementing everything, which leaves the vanilla walk intact.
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
							i == IntervalPhase ? IntervalParameters : PostTickParameters))
						continue;
					phases |= (byte)(1 << i);
				}
				if (OverridesPhase(type, "get_CompShouldRemove", Type.EmptyTypes))
					phases |= (byte)(1 << ShouldRemovePhase);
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
				parameters, null);
			return method == null || method.DeclaringType != typeof(HediffComp);
		}

		/// <summary>
		/// Walks the comps that override <c>CompPostTick</c> behind the replaced <c>PostTick</c> body.
		/// The count is re-read per index so a list that shrank inside a callback stops the walk instead
		/// of throwing, which is what the vanilla loop does in that situation. The accumulated severity
		/// adjustment is applied exactly like vanilla.
		/// </summary>
		internal static bool PostTick(HediffWithComps hediff)
		{
			if (!CanRun())
				return false;

			var comps = hediff.comps;
			if (comps == null)
				return false;

			var count = comps.Count;
			// A hediff with no comps has nothing to skip; decline before any stamp work so the vanilla
			// null check and empty loop stay untouched.
			if (count == 0)
				return false;
			if (count > MaxComps)
				return false;

			var plan = Acquire(hediff, comps, count);
			if (plan == null || count - plan.PostTickCount < MinSkipped)
				return false;

			var severityAdjustment = 0f;
			WalkPostTickMask(comps, plan.PostTickMask, ref severityAdjustment);
			if (severityAdjustment != 0f)
				hediff.Severity += severityAdjustment;
			return true;
		}

		internal static bool PostTickInterval(HediffWithComps hediff, int delta)
		{
			if (!CanRun())
				return false;

			var comps = hediff.comps;
			if (comps == null)
				return false;

			var count = comps.Count;
			// A hediff with no comps has nothing to skip; decline before any stamp work so the vanilla
			// null check and empty loop stay untouched.
			if (count == 0)
				return false;
			if (count > MaxComps)
				return false;

			var plan = Acquire(hediff, comps, count);
			if (plan == null || count - plan.IntervalCount < MinSkipped)
				return false;

			var severityAdjustment = 0f;
			WalkPostIntervalMask(comps, plan.IntervalMask, delta, ref severityAdjustment);
			if (severityAdjustment != 0f)
				hediff.Severity += severityAdjustment;
			return true;
		}

		/// <summary>
		/// Ungated comp core for the health-tracker fast path. No gate is read here; the tracker entry
		/// already read it. A null/empty comp list has nothing to do. When the list is too long for a
		/// mask or no plan could be acquired, the full vanilla comp loop runs ungated here instead of
		/// bouncing back through the replaced <c>PostTick</c> body (which would re-read the gate).
		/// </summary>
		internal static void RunPostTickCore(HediffWithComps hediff)
		{
			var comps = hediff.comps;
			if (comps == null)
				return;

			var count = comps.Count;
			if (count == 0)
				return;

			Plan plan = count <= MaxComps ? Acquire(hediff, comps, count) : null;
			if (plan == null)
			{
				WalkAllPostTick(comps, count, hediff);
				return;
			}

			var severityAdjustment = 0f;
			WalkPostTickMask(comps, plan.PostTickMask, ref severityAdjustment);
			if (severityAdjustment != 0f)
				hediff.Severity += severityAdjustment;
		}

		/// <summary>Ungated <c>CompPostTickInterval</c> core for the fast path.</summary>
		internal static void RunPostTickIntervalCore(HediffWithComps hediff, int delta)
		{
			var comps = hediff.comps;
			if (comps == null)
				return;

			var count = comps.Count;
			if (count == 0)
				return;

			Plan plan = count <= MaxComps ? Acquire(hediff, comps, count) : null;
			if (plan == null)
			{
				WalkAllPostInterval(comps, count, delta, hediff);
				return;
			}

			var severityAdjustment = 0f;
			WalkPostIntervalMask(comps, plan.IntervalMask, delta, ref severityAdjustment);
			if (severityAdjustment != 0f)
				hediff.Severity += severityAdjustment;
		}

		/// <summary>
		/// Comps-first removal check for the fast path sweep. Returns false when the answer cannot be
		/// quick-decided (list too long, no plan), in which case the caller keeps the virtual
		/// <c>ShouldRemove</c> - which runs the vanilla comps-first-then-severity body. On a quick
		/// decision <paramref name="compRemove"/> is true when any comp says so.
		/// </summary>
		internal static bool TryAnyCompShouldRemove(HediffWithComps hediff, out bool compRemove)
		{
			compRemove = false;
			var comps = hediff.comps;
			if (comps == null)
				return true;

			var count = comps.Count;
			if (count == 0)
				return true;
			if (count > MaxComps)
				return false;

			var plan = Acquire(hediff, comps, count);
			if (plan == null)
				return false;

			var mask = plan.ShouldRemoveMask;
			while (mask != 0)
			{
				var index = BitOperations.TrailingZeroCount(mask);
				if ((uint)index >= (uint)comps.Count)
					break;
				if (comps[index].CompShouldRemove)
				{
					compRemove = true;
					return true;
				}
				mask &= mask - 1;
			}
			return true;
		}

		private static void WalkAllPostTick(List<HediffComp> comps, int count, HediffWithComps hediff)
		{
			var severityAdjustment = 0f;
			for (var i = 0; i < count; i++)
				comps[i].CompPostTick(ref severityAdjustment);
			if (severityAdjustment != 0f)
				hediff.Severity += severityAdjustment;
		}

		private static void WalkAllPostInterval(List<HediffComp> comps, int count, int delta,
			HediffWithComps hediff)
		{
			var severityAdjustment = 0f;
			for (var i = 0; i < count; i++)
				comps[i].CompPostTickInterval(ref severityAdjustment, delta);
			if (severityAdjustment != 0f)
				hediff.Severity += severityAdjustment;
		}

		private static void WalkPostTickMask(List<HediffComp> comps, ulong mask,
			ref float severityAdjustment)
		{
			while (mask != 0)
			{
				var index = BitOperations.TrailingZeroCount(mask);
				if ((uint)index >= (uint)comps.Count)
					break;
				comps[index].CompPostTick(ref severityAdjustment);
				mask &= mask - 1;
			}
		}

		private static void WalkPostIntervalMask(List<HediffComp> comps, ulong mask, int delta,
			ref float severityAdjustment)
		{
			while (mask != 0)
			{
				var index = BitOperations.TrailingZeroCount(mask);
				if ((uint)index >= (uint)comps.Count)
					break;
				comps[index].CompPostTickInterval(ref severityAdjustment, delta);
				mask &= mask - 1;
			}
		}

		/// <summary>
		/// True when the walk may run. The load-time body replacement is permanent, so the only runtime
		/// answer is the gate that <see cref="PrepatcherState.Refresh"/> recomputes from settings and
		/// compatibility results. Parallel pawn ticking is caught by <see cref="FindConflict"/> at startup.
		/// </summary>
		private static bool CanRun()
		{
			return HediffCompTickGate.Active;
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
				RefreshShouldRemoveInline();
				// The health-tracker loops are branched around. Prefixes, postfixes and finalizers wrap
				// the whole method, so they still run around the inserted fast path and are not
				// bypassed. A transpiler is only a conflict when it rewrites the hediff loop or sweep
				// the fast path jumps over; one that edits later parts of HealthTickInterval (healing,
				// regeneration) still runs after DoneContinue. HealthTick's body is replaced outright,
				// so any transpiler there is kept as a conflict.
				for (var i = 0; i < LoopTargets.Length; i++)
				{
					var reason = DescribeLoopTranspilers(LoopTargets[i], LoopTargetNames[i],
						inspectIntervalRegion: i == 1);
					if (reason != null)
						return reason;
				}

				// Hediff-level virtuals the loop may skip on a base-empty body; any patch on them would
				// be lost for those hediffs.
				for (var i = 0; i < HediffTargets.Length; i++)
				{
					var reason = DescribeForeignPatches(HediffTargets[i], HediffTargetNames[i]);
					if (reason != null)
						return reason;
				}

				// The fast-path loops call the comp mask core directly for exact HediffWithComps
				// instead of these replaced bodies, so any foreign patch (prefix, postfix, transpiler
				// or finalizer) would be skipped for those hediffs and must disable the option.
				for (var i = 0; i < Targets.Length; i++)
				{
					var reason = DescribeForeignPatches(Targets[i], TargetNames[i]);
					if (reason != null)
						return reason;
				}

				// These calls are skipped per comp, so every patch kind on them would be lost. CompShouldRemove
				// is excluded because a foreign patch on it only disables the inlined sweep (see
				// RefreshShouldRemoveInline), not the tick phases.
				for (var i = 0; i < PhaseTargets.Length; i++)
				{
					if (i == ShouldRemovePhase)
						continue;
					var name = i == ShouldRemovePhase ? nameof(HediffComp.CompShouldRemove)
						: PhaseMethodNames[i];
					var reason = DescribeForeignPatches(PhaseTargets[i], name);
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

		private static readonly OpCode[] OneByteOpCodes = new OpCode[256];
		private static readonly OpCode[] TwoByteOpCodes = new OpCode[256];
		private static bool _opCodeTablesReady;

		/// <summary>
		/// Foreign transpilers on a loop target. For <c>HealthTickInterval</c>, only a transpiler that
		/// references a member of the skipped hediff loop/sweep is reported; edits elsewhere in the
		/// method remain on the DoneContinue path. If the skipped-member set is unavailable, every
		/// transpiler is treated as a conflict.
		/// </summary>
		private static string DescribeLoopTranspilers(MethodBase target, string name, bool inspectIntervalRegion)
		{
			var info = target == null ? null : Harmony.GetPatchInfo(target);
			if (info?.Transpilers == null)
				return null;

			var names = new List<string>(4);
			foreach (var patch in info.Transpilers)
			{
				if (!IsForeign(patch?.owner))
					continue;
				if (inspectIntervalRegion && !TranspilerTouchesIntervalSkippedRegion(patch.PatchMethod))
					continue;
				names.Add(patch.owner + " (Transpiler)");
			}
			if (names.Count == 0)
				return null;

			return "a foreign transpiler on " + name + " rewrites the skipped hediff loop: " +
				string.Join(", ", names);
		}

		private static bool TranspilerTouchesIntervalSkippedRegion(MethodInfo transpiler)
		{
			var skipped = PrepatcherState.HealthIntervalSkippedMembers;
			if (skipped == null || skipped.Count == 0)
				return true;

			var skippedNames = new HashSet<string>(StringComparer.Ordinal);
			foreach (var key in skipped)
			{
				var split = key.IndexOf("::", StringComparison.Ordinal);
				if (split >= 0)
					skippedNames.Add(key.Substring(split + 2));
			}

			return MethodTouchesSkippedRegion(transpiler, skipped, skippedNames,
				new HashSet<MethodInfo>(), 0);
		}

		private static bool MethodTouchesSkippedRegion(MethodInfo method, HashSet<string> skipped,
			HashSet<string> skippedNames, HashSet<MethodInfo> visited, int depth)
		{
			if (method == null || !visited.Add(method))
				return false;

			byte[] il;
			try
			{
				il = method.GetMethodBody()?.GetILAsByteArray();
			}
			catch (Exception)
			{
				// An unreadable patch body cannot be proved harmless.
				return true;
			}
			if (il == null)
				return true;

			EnsureOpCodeTables();
			var module = method.Module;
			Type[] typeArgs = null;
			Type[] methodArgs = null;
			try
			{
				if (method.DeclaringType != null && method.DeclaringType.IsGenericType)
					typeArgs = method.DeclaringType.GetGenericArguments();
				if (method.IsGenericMethod)
					methodArgs = method.GetGenericArguments();
			}
			catch (Exception)
			{
				return true;
			}

			var i = 0;
			while (i < il.Length)
			{
				var first = il[i++];
				OpCode code;
				if (first == 0xFE)
				{
					if (i >= il.Length)
						break;
					code = TwoByteOpCodes[il[i++]];
				}
				else
				{
					code = OneByteOpCodes[first];
				}
				if (code.Size == 0)
					break;

				var operandType = code.OperandType;
				if (operandType == OperandType.InlineSwitch)
				{
					if (i + 4 > il.Length)
						break;
					var count = BitConverter.ToInt32(il, i);
					var next = (long)i + 4 + (long)count * 4;
					if (next > il.Length)
						break;
					i = (int)next;
					continue;
				}

				var size = OperandSize(operandType);
				if (i + size > il.Length)
					break;

				if (operandType == OperandType.InlineString)
				{
					string text = null;
					try
					{
						text = module.ResolveString(BitConverter.ToInt32(il, i));
					}
					catch (Exception)
					{
					}
					if (text != null && skippedNames.Contains(text))
						return true;
				}
				else if (operandType == OperandType.InlineMethod ||
					operandType == OperandType.InlineField ||
					operandType == OperandType.InlineTok)
				{
					var token = BitConverter.ToInt32(il, i);
					MemberInfo member = null;
					if (operandType != OperandType.InlineField)
					{
						try
						{
							member = module.ResolveMethod(token, typeArgs, methodArgs);
						}
						catch (Exception)
						{
						}
					}
					if (member == null)
					{
						try
						{
							member = module.ResolveField(token, typeArgs, methodArgs);
						}
						catch (Exception)
						{
						}
					}

					if (member != null)
					{
						var key = (TypeKey(member.DeclaringType) ?? "") + "::" + member.Name;
						if (skipped.Contains(key))
							return true;

						// Transpilers often delegate the matching to a helper in their own assembly.
						if (depth < 3 && member is MethodInfo called &&
							called.DeclaringType?.Assembly == method.DeclaringType?.Assembly &&
							!visited.Contains(called) &&
							MethodTouchesSkippedRegion(called, skipped, skippedNames, visited, depth + 1))
							return true;
					}
				}
				i += size;
			}
			return false;
		}

		private static string TypeKey(Type type)
		{
			if (type == null)
				return "";
			if (!type.IsGenericType)
				return type.FullName ?? type.Name;
			var args = type.GetGenericArguments();
			var builder = new StringBuilder(type.GetGenericTypeDefinition().FullName ?? type.Name);
			builder.Append('<');
			for (var i = 0; i < args.Length; i++)
			{
				if (i != 0)
					builder.Append(',');
				builder.Append(TypeKey(args[i]));
			}
			builder.Append('>');
			return builder.ToString();
		}

		private static int OperandSize(OperandType operandType)
		{
			switch (operandType)
			{
				case OperandType.InlineNone:
					return 0;
				case OperandType.ShortInlineBrTarget:
				case OperandType.ShortInlineI:
				case OperandType.ShortInlineVar:
					return 1;
				case OperandType.InlineVar:
					return 2;
				case OperandType.InlineI8:
				case OperandType.InlineR:
					return 8;
				case OperandType.InlineSwitch:
					return -1;
				default:
					return 4;
			}
		}

		private static void EnsureOpCodeTables()
		{
			if (_opCodeTablesReady)
				return;
			_opCodeTablesReady = true;
			foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
			{
				if (!(field.GetValue(null) is OpCode code))
					continue;
				var value = (ushort)code.Value;
				if (value < 0x100)
					OneByteOpCodes[value] = code;
				else if ((value & 0xFF00) == 0xFE00)
					TwoByteOpCodes[value & 0xFF] = code;
			}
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

			return "a foreign patch on HediffWithComps." + TargetNames[phase] + " could be bypassed: " +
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

			return "a foreign patch on " + name + " would be bypassed by the fast path: " +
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
