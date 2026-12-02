using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;
using YaOpt.Prepatch;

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
	/// after two tests. A tracker with three tool verbs therefore pays three virtual calls per tick to
	/// execute six comparisons.
	/// </para>
	/// <para>
	/// The shortcut cannot be "skip verbs of type X forever". A melee verb really can stay in
	/// <c>Bursting</c> across ticks: <c>Verb_MeleeAttack.TryCastShot</c> returns false while the caster is
	/// <c>FullBodyBusy</c>, <c>TryCastNextBurstShot</c> then leaves <c>burstShotsLeft</c> at one and
	/// returns before setting <c>Idle</c>, and only the next tick's <c>VerbTick</c> advances it. So the
	/// decision is made per tick from the two fields the body itself tests, and an active verb is still
	/// called. That makes the shortcut equivalent to the vanilla loop rather than merely equivalent most
	/// of the time.
	/// </para>
	/// <para>
	/// <c>VerbTick</c> is not virtual, so a subclass can only hide it with <c>new</c> and that hidden
	/// method is never reached through a <c>Verb</c>-typed call. Hiding it is still treated as unsafe,
	/// because a mod that wrote one may also call it directly. So is any Harmony patch on
	/// <c>Verb.VerbTick</c> — those would be skipped along with the call.
	/// </para>
	/// </remarks>
	/// <seealso cref="Prepatch.PrepatcherMethods.VerbsTick"/>
	public static class VerbTrackSkip
	{
		private const byte ModeUnknown = 0;

		/// <summary>Every verb inherits <c>VerbTick</c>, so the field scan is equivalent to the loop.</summary>
		private const byte ModeScan = 1;

		/// <summary>At least one verb needs the real call unconditionally.</summary>
		private const byte ModeWalk = 2;

		/// <summary>
		/// Per-tracker audit result. A zero value means "not audited yet", which is the correct starting
		/// state for a tracker created before this ran.
		/// </summary>
		public struct Plan
		{
			/// <summary>The list the audit describes, null until the first tick.</summary>
			public List<Verb> Source;

			/// <summary><c>List._version</c> when the audit ran.</summary>
			public int Version;

			/// <summary>The length that was audited.</summary>
			public int Count;

			/// <summary>One of the mode constants.</summary>
			public byte Mode;
		}

		private static readonly Dictionary<Type, bool> OwnVerbTick = new Dictionary<Type, bool>(64);

		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "verbs")]
		private static extern ref List<Verb> UVerbs(VerbTracker tracker);

		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "maintainedEffecters")]
		private static extern ref List<Tuple<Effecter, TargetInfo, TargetInfo>> UEffecters(Verb verb);

		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
		private static extern ref int UVersion<T>(List<T> list);

		/// <summary>
		/// Reads the count straight out of the backing field. <c>List.Count</c> is a property that may or may
		/// not inline, and this runs once per verb per tick on every pawn in the map.
		/// </summary>
		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_size")]
		private static extern ref int USize<T>(List<T> list);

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
			return UVerbs(tracker);
		}

		/// <summary>
		/// Proves the four field paths the shortcut depends on: the vanilla list, its version, a verb's
		/// effecter list, and the injected plan field. Unsafe accessors fail per call rather than at patch
		/// time, so an unusable one has to be detected before the option is reported as active.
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
				UVerbs(tracker) = list;
				if (!ReferenceEquals(Verbs(tracker), list))
					return false;

				var before = UVersion(list);
				list.Add(null);
				if (UVersion(list) == before)
					return false;

				ref var plan = ref PrepatcherFields.VerbPlan(tracker);
				plan.Source = list;
				plan.Count = 7;
				if (!ReferenceEquals(plan.Source, list) || plan.Count != 7)
					return false;

				// Reading the slot proves the accessor binds. An uninitialised verb has a null list there,
				// which is expected: the shortcut only reads verbs the tracker has already built. The probe
				// needs a concrete subclass because GetUninitializedObject rejects the abstract Verb itself.
				var verb = (Verb)RuntimeHelpers.GetUninitializedObject(typeof(Verb_Shoot));
				ref var effecters = ref UEffecters(verb);
				if (effecters != null)
					effecters.Clear();

				// _size is what the scan actually reads, so it gets its own probe: the field name in the
				// runtime's List<> is an implementation detail, not something the metadata guarantees.
				var probe = new List<Tuple<Effecter, TargetInfo, TargetInfo>>();
				probe.Add(null);
				if (USize(probe) != 1)
					return false;

				_probePassed = true;
			}
			catch (Exception)
			{
				_probePassed = false;
			}
			return _probePassed;
		}

		/// <summary>
		/// Ticks the tracker when the shortcut applies. Returns false when the caller has to run the
		/// vanilla loop instead.
		/// </summary>
		internal static bool Tick(VerbTracker tracker)
		{
			if (!PrepatcherState.VerbTickSkipActive)
				return false;

			var verbs = UVerbs(tracker);
			if (verbs == null)
				return true;

			ref var plan = ref PrepatcherFields.VerbPlan(tracker);
			var count = verbs.Count;
			if (!Describes(ref plan, verbs, count))
			{
				plan.Source = verbs;
				plan.Version = UVersion(verbs);
				plan.Count = count;
				plan.Mode = Audit(verbs, count);
			}

			if (plan.Mode != ModeScan)
				return false;

			// Same order and same visibility as the vanilla loop, including re-reading Count: a verb's tick
			// can end up rebuilding the list, and vanilla stops at whatever count it sees then. A verb whose
			// state or effecter list says it has work still goes through the real call, so nothing is lost
			// by testing the fields here.
			for (var i = 0; i < verbs.Count; i++)
			{
				var verb = verbs[i];
				if (verb.state == VerbState.Bursting || USize(UEffecters(verb)) > 0)
					verb.VerbTick();
			}
			return true;
		}

		private static bool Describes(ref Plan plan, List<Verb> verbs, int count)
		{
			return plan.Mode != ModeUnknown && plan.Count == count &&
				ReferenceEquals(plan.Source, verbs) && plan.Version == UVersion(verbs);
		}

		/// <summary>
		/// Decides whether the whole tracker can use the field scan. One verb that needs an unconditional
		/// call disables it for the tracker rather than mixing two paths, so the per-tick cost stays a
		/// single branch.
		/// </summary>
		private static byte Audit(List<Verb> verbs, int count)
		{
			for (var i = 0; i < count; i++)
			{
				var verb = verbs[i];
				if (verb == null || DeclaresOwnVerbTick(verb.GetType()))
					return ModeWalk;
			}
			return ModeScan;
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

				// The body is replaced at load time, so a transpiler written against the three-instruction
				// vanilla loop may no longer find its anchors.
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

			return "a foreign transpiler on " + name + " may lose its anchors: " +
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
