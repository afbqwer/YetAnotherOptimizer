using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld.Planet;
using YaOpt.Prepatch;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Walks only the world-object comps that actually override the tick phase being run.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>WorldObject.Tick</c> and <c>WorldObject.TickInterval</c> are nothing but a walk over
	/// <c>comps</c> calling a virtual that most comp classes never override: a settlement carries five
	/// comps and all five inherit the empty bodies, so every game tick spends five dispatches to reach
	/// no code. Only <c>ImportantPawnComp</c> (downed refugee, prisoner willing to join) overrides
	/// <c>CompTick</c> in vanilla, and seven comp classes override <c>CompTickInterval</c>.
	/// </para>
	/// <para>
	/// The cache keeps, per object, a compact array of the comps that must be called for each phase. A
	/// direct array of references beats an index array or a 64-bit mask here: world objects are few
	/// enough that a per-object array is free, and the walk then costs one array load and one dispatch
	/// per live comp instead of a list index, a bounds check and a bit scan. Measured with
	/// <c>dotnet run -c Release -- --worldcomp</c> in <c>Source/Bench/YaOpt.Bench</c> on .NET 10, a
	/// nine-comp site carrying two live comps costs 11.8 ns per object-tick for the vanilla walk,
	/// 2.3 ns for the mask walk and 1.7 ns for this walk including the stamp check.
	/// </para>
	/// <para>
	/// A plan is only reused while <c>(list reference, List._version)</c> matches the list it was built
	/// from: replacing <c>comps</c> changes the reference, and <c>Add</c>, <c>Remove</c>, <c>Insert</c>,
	/// <c>Clear</c> or an indexer write bumps the version. A comp cannot change its own type, so the
	/// per-type answer never needs to be invalidated. The stamp is an injected field, so an object that
	/// has never ticked is a zeroed stamp that never matches and is rebuilt on first use.
	/// </para>
	/// <para>
	/// Skipping a call also skips every foreign Harmony patch on it, so any patch on the two comp phase
	/// methods is a conflict. The two replaced bodies are load-time replacements, so a foreign transpiler
	/// written against the vanilla loop has nothing left to match and is reported too.
	/// </para>
	/// <para>
	/// Stamps are written from the walk itself, which is the only thread that runs a world tick in 1.7.
	/// A mutation of <c>comps</c> made inside a comp callback is seen on the next tick, because the
	/// version bump invalidates the stamp; within the walk the cached array keeps the order the list had
	/// when it was read, while vanilla would follow the shifted list. Vanilla world-object comps are
	/// built once from the def and never edit the list from a tick, so that divergence has no caller.
	/// </para>
	/// </remarks>
	/// <seealso cref="Prepatch.PrepatcherMethods.WorldObjectTick"/>
	/// <seealso cref="WorldObjectTickCompatibility"/>
	public static class WorldObjectCompTickCache
	{
		/// <summary>Set on a comp class that declares its own <c>CompTick</c>.</summary>
		private const byte TickPhase = 1;

		/// <summary>Set on a comp class that declares its own <c>CompTickInterval</c>.</summary>
		private const byte IntervalPhase = 2;

		/// <summary>Both phases, and the answer for a comp that cannot be inspected or is null.</summary>
		private const byte AllPhases = TickPhase | IntervalPhase;

		/// <summary>Per-object plan for both tick phases, proved against the live comp list.</summary>
		public struct Stamp
		{
			/// <summary>The list the plan was derived from, null until the first tick builds one.</summary>
			public List<WorldObjectComp> Source;

			/// <summary><c>List._version</c> of that list when the plan was derived.</summary>
			public int Version;

			/// <summary>The comps that override <c>CompTick</c>, in list order.</summary>
			public WorldObjectComp[] TickComps;

			/// <summary>The comps that override <c>CompTickInterval</c>, in list order.</summary>
			public WorldObjectComp[] IntervalComps;
		}

		private static readonly Type[] IntervalParameters = { typeof(int) };

		private static readonly Dictionary<Type, byte> TypePhases = new Dictionary<Type, byte>(64);

		/// <summary>The two comp phase methods whose bodies the skip relies on.</summary>
		internal static readonly MethodBase[] PhaseTargets =
		{
			AccessTools.Method(typeof(WorldObjectComp), nameof(WorldObjectComp.CompTick)),
			AccessTools.Method(typeof(WorldObjectComp), nameof(WorldObjectComp.CompTickInterval),
				IntervalParameters),
		};

		/// <summary>The two vanilla walks that are replaced at load time.</summary>
		internal static readonly MethodBase[] Targets =
		{
			AccessTools.Method(typeof(WorldObject), "Tick"),
			AccessTools.Method(typeof(WorldObject), "TickInterval", IntervalParameters),
		};

		private static readonly string[] PhaseMethodNames =
		{
			nameof(WorldObjectComp.CompTick),
			nameof(WorldObjectComp.CompTickInterval),
		};

		private static readonly string[] TargetNames = { "WorldObject.Tick", "WorldObject.TickInterval" };

		private static bool _probed;

		private static bool _probePassed;

		// The vanilla comp list is read through the publicized reference; only List<T>._version needs an
		// accessor, because Krafs.Publicizer does not cover System.Private.CoreLib.
		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
		internal static extern ref int UVersion<T>(List<T> list);

		/// <summary>
		/// Proves the runtime paths the walk depends on: the injected stamp, the publicized
		/// <c>comps</c> field, <c>List._version</c> and the empty base phase bodies.
		/// </summary>
		internal static bool Resolve()
		{
			if (_probed)
				return _probePassed;
			_probed = true;

			try
			{
				var worldObject = (WorldObject)RuntimeHelpers.GetUninitializedObject(typeof(WorldObject));
				var comps = new List<WorldObjectComp>();
				worldObject.comps = comps;
				if (!ReferenceEquals(worldObject.comps, comps))
					return false;

				var before = UVersion(comps);
				comps.Add(null);
				if (UVersion(comps) == before)
					return false;

				ref var stamp = ref PrepatcherFields.WorldObjectCompTick(worldObject);
				stamp.Source = comps;
				stamp.Version = before;
				stamp.TickComps = Array.Empty<WorldObjectComp>();
				if (!ReferenceEquals(stamp.Source, comps) || stamp.Version != before ||
					stamp.TickComps == null)
					return false;

				_probePassed = BasePhasesAreEmpty();
			}
			catch (Exception)
			{
				_probePassed = false;
			}
			return _probePassed;
		}

		/// <summary>
		/// Replacement body for <c>WorldObject.Tick</c>. False means the caller must run the vanilla walk.
		/// </summary>
		internal static bool Tick(WorldObject worldObject)
		{
			if (!WorldObjectCompTickGate.Active)
				return false;

			var comps = worldObject.comps;
			// An object with no comps has nothing to walk, so the vanilla body does nothing either. Paid
			// before the stamp check because caravans and travelling transporters carry no comps at all.
			if (comps == null || comps.Count == 0)
				return false;

			ref var stamp = ref PrepatcherFields.WorldObjectCompTick(worldObject);
			if (!ReferenceEquals(stamp.Source, comps) || stamp.Version != UVersion(comps))
				Rebuild(ref stamp, comps);

			var calls = stamp.TickComps;
			if (calls.Length == 0)
				return true;

			for (var i = 0; i < calls.Length; i++)
				calls[i].CompTick();
			return true;
		}

		/// <summary>
		/// Whether this object's comp phase would call anything, building the plan when it is stale.
		/// </summary>
		/// <remarks>
		/// Used by the tick scheduler to decide whether an object can be visited only on its interval
		/// tick: a false answer means <c>WorldObject.Tick</c> reaches no comp body, so a skipped tick is
		/// indistinguishable from a tick that ran. It never ticks a comp itself, and it bypasses
		/// <see cref="WorldObjectCompTickGate"/> on purpose - that gate decides whether the replacement
		/// bodies use the plan, while the plan's content is a fact about the types either way.
		/// </remarks>
		internal static bool HasTickComps(WorldObject worldObject)
		{
			var comps = worldObject.comps;
			if (comps == null || comps.Count == 0)
				return false;

			ref var stamp = ref PrepatcherFields.WorldObjectCompTick(worldObject);
			if (!ReferenceEquals(stamp.Source, comps) || stamp.Version != UVersion(comps))
				Rebuild(ref stamp, comps);

			return stamp.TickComps.Length > 0;
		}

		/// <summary>Replacement body for <c>WorldObject.TickInterval</c>.</summary>
		internal static bool TickInterval(WorldObject worldObject, int delta)
		{
			if (!WorldObjectCompTickGate.Active)
				return false;

			var comps = worldObject.comps;
			if (comps == null || comps.Count == 0)
				return false;

			ref var stamp = ref PrepatcherFields.WorldObjectCompTick(worldObject);
			if (!ReferenceEquals(stamp.Source, comps) || stamp.Version != UVersion(comps))
				Rebuild(ref stamp, comps);

			var calls = stamp.IntervalComps;
			if (calls.Length == 0)
				return true;

			for (var i = 0; i < calls.Length; i++)
				calls[i].CompTickInterval(delta);
			return true;
		}

		/// <summary>
		/// Rebuilds both phase plans from the live list, reusing the arrays while their lengths still
		/// match so an object whose comps change back and forth does not churn the heap.
		/// </summary>
		private static void Rebuild(ref Stamp stamp, List<WorldObjectComp> comps)
		{
			var count = comps.Count;
			var tickCount = 0;
			var intervalCount = 0;
			for (var i = 0; i < count; i++)
			{
				var phases = PhasesOf(comps[i]);
				if ((phases & TickPhase) != 0)
					tickCount++;
				if ((phases & IntervalPhase) != 0)
					intervalCount++;
			}

			var tickComps = Acquire(stamp.TickComps, tickCount);
			var intervalComps = Acquire(stamp.IntervalComps, intervalCount);

			var t = 0;
			var n = 0;
			for (var i = 0; i < count; i++)
			{
				var comp = comps[i];
				var phases = PhasesOf(comp);
				if ((phases & TickPhase) != 0)
					tickComps[t++] = comp;
				if ((phases & IntervalPhase) != 0)
					intervalComps[n++] = comp;
			}

			stamp.TickComps = tickComps;
			stamp.IntervalComps = intervalComps;
			stamp.Source = comps;
			stamp.Version = UVersion(comps);
		}

		private static WorldObjectComp[] Acquire(WorldObjectComp[] current, int count)
		{
			if (count == 0)
				return Array.Empty<WorldObjectComp>();
			if (current != null && current.Length == count)
				return current;
			return new WorldObjectComp[count];
		}

		private static byte PhasesOf(WorldObjectComp comp)
		{
			// A null entry must reach the same NullReferenceException the vanilla walk would raise.
			return comp == null ? AllPhases : TypePhasesOf(comp.GetType());
		}

		/// <summary>
		/// Which phases a comp class implements. An uninspectable type is treated as overriding both,
		/// which keeps the vanilla walk for it.
		/// </summary>
		private static byte TypePhasesOf(Type type)
		{
			byte phases;
			if (TypePhases.TryGetValue(type, out phases))
				return phases;

			try
			{
				phases = 0;
				if (OverridesPhase(type, nameof(WorldObjectComp.CompTick), null))
					phases |= TickPhase;
				if (OverridesPhase(type, nameof(WorldObjectComp.CompTickInterval), IntervalParameters))
					phases |= IntervalPhase;
			}
			catch (Exception)
			{
				phases = AllPhases;
			}

			TypePhases[type] = phases;
			return phases;
		}

		/// <summary>
		/// True when the type declares its own method. A type that cannot be inspected counts as
		/// overriding, which keeps the vanilla call.
		/// </summary>
		private static bool OverridesPhase(Type type, string name, Type[] parameters)
		{
			var method = type.GetMethod(name,
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
				parameters ?? Type.EmptyTypes, null);
			return method == null || method.DeclaringType != typeof(WorldObjectComp);
		}

		/// <summary>
		/// Confirms the premise instead of assuming it: a comp that inherits a phase method has nothing
		/// to run, which only holds while the base bodies stay empty.
		/// </summary>
		private static bool BasePhasesAreEmpty()
		{
			for (var i = 0; i < PhaseTargets.Length; i++)
			{
				var il = (PhaseTargets[i] as MethodInfo)?.GetMethodBody()?.GetILAsByteArray();
				if (il == null || il.Length == 0)
					return false;

				// Single-byte opcodes only, so any real instruction fails the test.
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

		/// <summary>
		/// Explains why the walk must not run, or null when it may. Every patch that would be skipped
		/// by the missing calls, and every body rewrite that has nothing left to match, is a conflict.
		/// </summary>
		internal static string FindConflict()
		{
			try
			{
				if (!BasePhasesAreEmpty())
					return "WorldObjectComp.CompTick or CompTickInterval is no longer empty";

				// Empty comps are never called at all, so every patch kind on the phase methods is lost.
				for (var i = 0; i < PhaseTargets.Length; i++)
				{
					var reason = DescribeForeignPatches(PhaseTargets[i], PhaseMethodNames[i]);
					if (reason != null)
						return reason;
				}

				// The bodies themselves are replaced, so a transpiler or a skipping prefix has no
				// vanilla loop left to work on.
				for (var i = 0; i < Targets.Length; i++)
				{
					var reason = DescribeShortCircuitingPatches(Targets[i], i);
					if (reason != null)
						return reason;
				}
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
		private static string DescribeShortCircuitingPatches(MethodBase target, int index)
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
					// GPP's skip calls CompTick exactly on the comps that override it, which is the same
					// set this cache walks, so its takeover leaves the observable behavior unchanged.
					if (GppCompatibility.IsCompatibleWorldObjectTickPatch(target, patch))
						continue;
					names.Add(patch.owner + " (Prefix)");
				}
			}

			if (names.Count == 0)
				return null;

			return "a foreign patch on " + TargetNames[index] +
				" could be bypassed: " + string.Join(", ", names);
		}

		/// <summary>Any foreign patch on a comp phase method, because those calls are skipped.</summary>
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
			return !string.IsNullOrEmpty(owner) && !IsOurs(owner);
		}

		private static bool IsOurs(string owner)
		{
			return owner.Equals("YetAnotherOptimizer", StringComparison.Ordinal) ||
				owner.StartsWith("YetAnotherOptimizer.", StringComparison.Ordinal);
		}
	}
}
