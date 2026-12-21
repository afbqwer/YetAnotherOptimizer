using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Skips the per-verb <c>VerbTick</c> call for verbs that provably have nothing to do.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>VerbTracker.VerbsTick</c> dispatches <c>VerbTick</c> on every verb every tick. For a pawn that
	/// is not shooting that is pure overhead: the body only acts while <c>state == Bursting</c>, and its
	/// effecter loop only runs while <c>maintainedEffecters</c> is non-empty. Everything else returns
	/// after two tests. A tracker with three tool verbs therefore pays three calls per tick to
	/// execute six comparisons.
	/// </para>
	/// <para>
	/// The shortcut is per verb: a type cannot be skipped unconditionally just because of what it is.
	/// Vanilla melee is the one exception that can be proved statically — it is single-shot, with the
	/// <c>WarmupComplete</c> to <c>TryCastNextBurstShot</c> chain running inside the cast call, so a
	/// successful hit decrements <c>burstShotsLeft</c> to zero and a failed one (caster
	/// <c>FullBodyBusy</c>) sets it to zero explicitly; both leave the verb <c>Idle</c> before
	/// returning, and melee never adds an effecter. A verb with <c>BurstShotCount &gt; 1</c> and a gap
	/// between shots (ranged bursts, modded melee flurries) does stay in <c>Bursting</c> across ticks,
	/// and <c>Verb_ShootBeam</c> advances in <c>BurstingTick</c>. Those all have
	/// <c>state == Bursting</c>, so the per-tick decision still calls them, and an effecter-maintaining
	/// verb is called for the same reason. That makes the per-verb scan equivalent to the vanilla loop
	/// rather than merely equivalent most of the time.
	/// </para>
	/// <para>
	/// <see cref="ModeAllMelee"/> goes one step further for a tracker whose verbs are all vanilla melee:
	/// every one of them is idle at every tick boundary by construction, so the whole walk is dropped
	/// instead of run with two tests per verb. It is a separate, default-off option because the one
	/// escape is an exception thrown out of <c>TryCastShot</c>, which leaves the verb in
	/// <c>Bursting</c> with one shot left; vanilla then retries (and rethrows) every tick, while the
	/// skip leaves it stuck. Only the exact vanilla classes qualify, so a modded subclass — which may
	/// override <c>WarmupComplete</c> or <c>ShotsPerBurst</c> — always keeps the per-verb scan.
	/// </para>
	/// <para>
	/// <c>VerbTick</c> is not virtual, so a subclass can only hide it with <c>new</c> and that hidden
	/// method is never reached through a <c>Verb</c>-typed call. Hiding it is still treated as unsafe,
	/// because a mod that wrote one may also call it directly. So is any Harmony patch on
	/// <c>Verb.VerbTick</c> — those would be skipped along with the call.
	/// </para>
	/// </remarks>
	/// <seealso cref="Prepatch.PrepatcherMethods.TryVerbsTickFastPath"/>
	public static class VerbTrackSkip
	{
		/// <summary>Every verb inherits <c>VerbTick</c>, so the field scan is equivalent to the loop.</summary>
		internal const byte ModeScan = 1;

		/// <summary>At least one verb needs the real call unconditionally.</summary>
		internal const byte ModeWalk = 2;

		/// <summary>
		/// Every verb is a vanilla melee attack, so no verb in the list can be doing anything at a tick
		/// boundary and the whole walk is skipped. Only reachable while
		/// <see cref="AllMeleeVerbGate.Active"/> is set.
		/// </summary>
		internal const byte ModeAllMelee = 3;

		/// <summary>
		/// Per-tracker audit result. A zero value is the correct starting state for a tracker created
		/// before this ran: its null <see cref="Source"/> is what the hot path tests to trigger the
		/// first audit.
		/// </summary>
		public struct Plan
		{
			/// <summary>The list the audit describes, null until the first tick.</summary>
			public List<Verb> Source;

			/// <summary><c>List._version</c> when the audit ran.</summary>
			public int Version;

			/// <summary>One of the mode constants.</summary>
			public byte Mode;
		}

		private static readonly Dictionary<Type, bool> OwnVerbTick = new Dictionary<Type, bool>(64);

		// Only the BCL's private _version needs an accessor: Krafs.Publicizer covers Assembly-CSharp,
		// not System.Private.CoreLib. The vanilla fields (tracker.verbs, verb.maintainedEffecters)
		// and List.Count are read directly through the publicized reference.
		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
		private static extern ref int UVersion<T>(List<T> list);

		private static bool _probed;

		private static bool _probePassed;

		/// <summary>
		/// Resolved at type init. <see cref="FindConflict"/> is asked while the settings are open, and
		/// <c>AccessTools.Method</c> builds a lookup key on every call.
		/// </summary>
		private static readonly MethodInfo VerbTickMethod = AccessTools.Method(
			typeof(Verb), nameof(Verb.VerbTick));

		private static readonly MethodInfo VerbsTickMethod = AccessTools.Method(
			typeof(VerbTracker), nameof(VerbTracker.VerbsTick));

		/// <summary>The tracker's verb list, or null when it has not been initialised yet.</summary>
		internal static List<Verb> Verbs(VerbTracker tracker)
		{
			return tracker.verbs;
		}

		/// <summary>
		/// Proves the three runtime paths the shortcut depends on: the vanilla verb list field, the BCL
		/// list version, and the injected plan field. A failed runtime access check throws on first use,
		/// so it has to be settled before the option is reported as active.
		/// </summary>
		internal static bool Resolve()
		{
			if (_probed)
				return _probePassed;
			_probed = true;

			try
			{
				var tracker = (VerbTracker)RuntimeHelpers.GetUninitializedObject(typeof(VerbTracker));
				var list = new List<Verb>();
				tracker.verbs = list;
				if (!ReferenceEquals(Verbs(tracker), list))
					return false;

				var before = UVersion(list);
				list.Add(null);
				if (UVersion(list) == before)
					return false;

				ref var plan = ref PrepatcherFields.VerbPlan(tracker);
				plan.Source = list;
				plan.Mode = ModeScan;
				if (!ReferenceEquals(plan.Source, list) || plan.Mode != ModeScan)
					return false;

				// Reading the slot proves the publicized field is reachable at runtime. An uninitialised
				// verb has a null list there, which is expected: the shortcut only reads verbs the
				// tracker has already built. The probe needs a concrete subclass because
				// GetUninitializedObject rejects the abstract Verb itself.
				var verb = (Verb)RuntimeHelpers.GetUninitializedObject(typeof(Verb_Shoot));
				if (verb.maintainedEffecters != null)
					verb.maintainedEffecters.Clear();

				_probePassed = true;
			}
			catch (Exception)
			{
				_probePassed = false;
			}
			return _probePassed;
		}

		/// <summary>
		/// Decides whether the whole tracker can use the field scan, or skip it outright. One verb that
		/// needs an unconditional call disables the scan for the tracker rather than mixing two paths, so
		/// the per-tick cost stays a single branch.
		/// </summary>
		internal static byte Audit(List<Verb> verbs, int count)
		{
			// Tried first because it is the cheapest answer to reach for a melee-only list, and it fails
			// on the first verb that is not one of the two whitelisted classes.
			if (AllMeleeVerbGate.Active && AllVanillaMelee(verbs, count))
				return ModeAllMelee;

			for (var i = 0; i < count; i++)
			{
				var verb = verbs[i];
				if (verb == null || DeclaresOwnVerbTick(verb.GetType()))
					return ModeWalk;
			}
			return ModeScan;
		}

		/// <summary>
		/// True when every verb in the list is one of the two concrete vanilla melee classes.
		/// </summary>
		/// <remarks>
		/// Exact type equality is deliberate. A subclass may override <c>WarmupComplete</c> or
		/// <c>ShotsPerBurst</c>, which is precisely what would make a verb stay <c>Bursting</c> between
		/// ticks, so only the classes whose behavior is known from the 1.7 sources qualify. A melee class
		/// added by a later vanilla version simply fails the test and keeps the per-verb scan, which is
		/// the safe direction for a whitelist.
		/// <para>
		/// An effecter already being maintained disqualifies the list as well. Neither class adds one, but
		/// <c>AddEffecterToMaintain</c> is public, so a mod can put a melee verb in that state; the audit
		/// only sees the list as it is when it runs, which is why the state is checked here rather than
		/// assumed.
		/// </para>
		/// </remarks>
		private static bool AllVanillaMelee(List<Verb> verbs, int count)
		{
			if (count <= 0)
				return false;

			for (var i = 0; i < count; i++)
			{
				var verb = verbs[i];
				if (verb == null)
					return false;

				var type = verb.GetType();
				if (type != typeof(Verb_MeleeAttackDamage) && type != typeof(Verb_MeleeApplyHediff))
					return false;

				if (verb.maintainedEffecters.Count != 0)
					return false;
			}
			return true;
		}

		/// <summary>
		/// True when the type declares its own <c>VerbTick</c>. The base method is not virtual, so the only
		/// way to add one is to hide it; the hidden method is unreachable through a <c>Verb</c> reference,
		/// but treating it as unsafe keeps a mod that calls it directly working.
		/// </summary>
		private static bool DeclaresOwnVerbTick(Type type)
		{
			bool own;
			if (OwnVerbTick.TryGetValue(type, out own))
				return own;

			try
			{
				var method = type.GetMethod(nameof(Verb.VerbTick),
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
					Type.EmptyTypes, null);
				own = method != null && method.DeclaringType != typeof(Verb);
			}
			catch (Exception)
			{
				own = true;
			}

			OwnVerbTick[type] = own;
			return own;
		}

		/// <summary>
		/// Explains why the shortcut must not run, or null when it may.
		/// </summary>
		internal static string FindConflict()
		{
			try
			{
				// Skipping the call skips every patch attached to it, whatever the patch kind.
				var reason = DescribeForeignPatches(VerbTickMethod, "Verb.VerbTick");
				if (reason != null)
					return reason;

				// The prepended guard fast path can bypass a transpiler-modified body: a foreign
				// transpiler on VerbsTick would be rewritten past by the quick return, so it is a conflict.
				var transpilerReason = DescribeForeignTranspilers(VerbsTickMethod, "VerbTracker.VerbsTick");
				if (transpilerReason != null)
					return transpilerReason;

				var parallel = GppCompatibility.DescribeParallelPawnTick();
				if (parallel != null)
					return parallel;

				return OverclockCompatibility.DescribeParallelPawnTick();
			}
			catch (Exception ex)
			{
				return "the patch check itself failed (" + ex.GetType().Name + ")";
			}
		}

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

			return "a foreign patch on " + name + " would be skipped: " + string.Join(", ", names);
		}

		private static string DescribeForeignTranspilers(MethodBase target, string name)
		{
			var info = target == null ? null : Harmony.GetPatchInfo(target);
			if (info == null)
				return null;

			var names = new List<string>(2);
			CollectForeign(info.Transpilers, "Transpiler", names);
			if (names.Count == 0)
				return null;

			return "a foreign transpiler on " + name + " would be bypassed by the verb-tick guard: " +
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
