using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Prepatch;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Skips <c>Precept.Tick</c> for precepts whose runtime type does not override it.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>Ideo.IdeoTick</c> runs every game tick for every ideoligion and calls <c>precepts[i].Tick()</c>.
	/// The base <c>Precept.Tick</c> is empty, and in vanilla only <c>Precept_Role</c> and
	/// <c>Precept_Ritual</c> override it, so the vast majority of those virtual calls do nothing. The
	/// override answer depends only on the runtime type, which cannot change after construction, so a
	/// per-ideo list of the precepts that need a tick is enough.
	/// </para>
	/// <para>
	/// The list is rebuilt when <c>(Ideo.precepts, List._version)</c> changes. Vanilla replaces that list
	/// while loading, and <c>AddPrecept</c>, <c>RemovePrecept</c> and the impact sort all bump the version,
	/// so the signature covers every vanilla mutation. The stamp is an injected field on <see cref="Ideo"/>;
	/// a zero stamp simply means "no list yet" and is always rebuilt before use.
	/// </para>
	/// <para>
	/// Skipping a base <c>Precept.Tick</c> call also skips any foreign Harmony patch attached to that empty
	/// method, so such patches are treated as conflicts and close the fast path. A type whose override
	/// cannot be inspected is treated as tickable, which keeps the vanilla call.
	/// </para>
	/// </remarks>
	/// <seealso cref="Prepatch.PrepatcherMethods.IdeoTick"/>
	/// <seealso cref="PreceptTickCompatibility"/>
	public static class PreceptTickCache
	{
		/// <summary>Per-ideo proof that the tick list still describes the live precept list.</summary>
		public struct Stamp
		{
			/// <summary>The list the tick list was derived from, null until the first tick.</summary>
			public List<Precept> Source;

			/// <summary><c>List._version</c> of that list when it was scanned.</summary>
			public int Version;

			/// <summary>The precepts whose runtime type overrides <c>Tick</c>, in tick order.</summary>
			public Precept[] Tickable;

			/// <summary>Number of valid entries in <see cref="Tickable"/>.</summary>
			public int Count;
		}

		/// <summary>
		/// Per-ritual classification of the obligation triggers, so the tick loop can decide whether a
		/// ritual tick is provably inert without walking the trigger list every tick.
		/// </summary>
		/// <remarks>
		/// The plan is keyed by the trigger list reference and its <c>List._version</c>, so any addition,
		/// removal or replacement of a trigger forces a rebuild. <see cref="Flags"/> records which trigger
		/// ticks carry a foreign patch at scan time; a changed answer also forces a rebuild.
		/// </remarks>
		public struct RitualPlan
		{
			/// <summary>The trigger list this plan was derived from, null until the first decision.</summary>
			public List<RitualObligationTrigger> Source;

			/// <summary><c>List._version</c> of that list when it was scanned.</summary>
			public int Version;

			/// <summary>Bit 0: the empty base trigger tick is patched; bit 1: the date trigger tick is patched.</summary>
			public int Flags;

			/// <summary>True once the runtime type classification below has been computed.</summary>
			public bool KindKnown;

			/// <summary>True when the runtime type dispatches <c>Tick</c> to <c>Precept_Ritual.Tick</c>.</summary>
			public bool BaseRitual;

			/// <summary>True when at least one trigger is a vanilla date trigger.</summary>
			public bool HasDate;

			/// <summary>True when a date trigger is allowed to run for a non-player ideoligion.</summary>
			public bool HasNonPlayerDate;

			/// <summary>True when at least one trigger has a tick that must not be skipped.</summary>
			public bool HasOtherTickTrigger;
		}

		private enum RitualTriggerShape : byte
		{
			Base,
			Date,
			Other,
		}

		private static readonly Dictionary<Type, bool> TypeNeedsTick = new Dictionary<Type, bool>(64);

		private static readonly Dictionary<Type, bool> RitualBaseTick = new Dictionary<Type, bool>(32);

		private static readonly Dictionary<Type, RitualTriggerShape> TriggerShapes =
			new Dictionary<Type, RitualTriggerShape>(64);

		private static bool _probed;

		private static bool _probePassed;

		private static bool _ritualProbed;

		private static bool _ritualPassed;

		private static bool _ritualBroken;

		// The precept list is read through the publicized reference; only the BCL's private _version
		// needs an accessor, because Krafs.Publicizer does not cover System.Private.CoreLib.
		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
		private static extern ref int UVersion<T>(List<T> list);

		/// <summary>
		/// Proves the injected stamp, the publicized precept list and <c>List._version</c> work, and that
		/// the base <c>Precept.Tick</c> body is still empty. A failed check closes the fast path.
		/// </summary>
		internal static bool Resolve()
		{
			if (_probed)
				return _probePassed;
			_probed = true;

			try
			{
				var ideo = (Ideo)RuntimeHelpers.GetUninitializedObject(typeof(Ideo));
				var list = new List<Precept>();
				ideo.precepts = list;
				if (!ReferenceEquals(ideo.precepts, list))
					return false;

				var before = UVersion(list);
				list.Add(null);
				if (UVersion(list) == before)
					return false;

				ref var stamp = ref PrepatcherFields.PreceptTick(ideo);
				stamp.Source = list;
				stamp.Version = before;
				_probePassed = ReferenceEquals(stamp.Source, list) && stamp.Version == before &&
					IsBaseTickEmpty();
			}
			catch (Exception)
			{
				_probePassed = false;
			}
			return _probePassed;
		}

		/// <summary>
		/// True when the fast path may run. The player's switch is read as the <c>_enabled</c> field, not
		/// through <c>OptimizationOption.Enabled</c> and not through <c>_applied</c>: this gate only ever
		/// turns the fast path off, and it is polled once per ideo per tick, where the property's ban-set
		/// lookup and its four nested calls cost more than the branch it guards.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The other three conditions <c>Enabled</c> folds in are already settled by the time this runs.
		/// A ban, a missing <c>RequiredMod</c> or multiplayer incompatibility makes <c>Prepare()</c>
		/// return false, which means the patch carrying this call is not installed at all; a locked-off
		/// option has its <c>_enabled</c> forced to false by <see cref="OptimizationOption.Validate"/>.
		/// </para>
		/// <para>
		/// A live read can only make the caller fall back to the vanilla loop, which is safe at any time,
		/// whereas turning the option on still waits for the next patch pass: <c>IdeoTickUsable</c> and
		/// <c>PreceptRitualSkipActive</c> are fixed after it.
		/// </para>
		/// </remarks>
		public static bool CanRun()
		{
			return PrepatcherState.IdeoTickUsable && !PrepatcherState.IdeoTickConflict &&
				YaOptGlobal.Settings.OptIdeoCheck._enabled;
		}

		/// <summary>
		/// Ticks the precepts whose type overrides <c>Tick</c>. Returns false when the caller has to run
		/// the vanilla loop instead.
		/// </summary>
		public static bool TickIdeo(Ideo ideo)
		{
			if (!CanRun())
				return false;

			var precepts = ideo.precepts;
			if (precepts == null)
				return false;

			ref var stamp = ref PrepatcherFields.PreceptTick(ideo);
			var version = UVersion(precepts);
			if (!ReferenceEquals(stamp.Source, precepts) || stamp.Version != version ||
				stamp.Tickable == null)
			{
				Rebuild(ref stamp, precepts, version);
			}

			var tickable = stamp.Tickable;
			var count = stamp.Count;
			var skipRitual = RitualSkipEnabled();
			var playerHasIdeo = skipRitual && HasPlayerIdeo(ideo);
			for (var i = 0; i < count; i++)
			{
				var precept = tickable[i];
				if (skipRitual && precept is Precept_Ritual ritual &&
					CanSkipRitualTick(ritual, ideo, playerHasIdeo))
				{
					continue;
				}
				precept.Tick();
			}
			return true;
		}

		/// <summary>
		/// True when the ritual-only skip may run. Unlike <see cref="CanRun"/>, this does not depend on
		/// the base-precept filter or on <c>Ideo.IdeoTick</c> being conflict-free: the skip is also
		/// applied in the vanilla fallback loop. The switch is read as the <c>_enabled</c> field for the
		/// same reason as there - it has to stay live so a toggle takes effect without a restart, and the
		/// field gives that without the property's ban-set lookup.
		/// </summary>
		internal static bool RitualSkipEnabled()
		{
			return PrepatcherState.PreceptRitualSkipActive &&
				YaOptGlobal.Settings.OptIdeoCheck._enabled;
		}

		/// <summary>
		/// True when the player faction holds this ideoligion. Mirrors the gate inside
		/// <c>RitualObligationTrigger_Date.Tick</c> without dereferencing a missing player faction.
		/// </summary>
		internal static bool HasPlayerIdeo(Ideo ideo)
		{
			var faction = Faction.OfPlayerSilentFail;
			return faction != null && faction.ideos != null && faction.ideos.Has(ideo);
		}

		/// <summary>
		/// True when skipping this ritual's tick cannot do observable work. The caller has already
		/// checked that the runtime type resolves to <c>Precept_Ritual.Tick</c>, the player has no
		/// foreign patch on that body, and every needed trigger tick was classified without error.
		/// </summary>
		internal static bool CanSkipRitualTick(Precept_Ritual ritual, Ideo ideo, bool playerHasIdeo)
		{
			if (_ritualBroken || !_ritualPassed)
				return false;

			// The date trigger reads ritual.ideo, not the list owner. They are always the same in
			// vanilla; a mismatch falls back to the ritual's own ideoligion instead of guessing.
			if (!ReferenceEquals(ritual.ideo, ideo))
				playerHasIdeo = HasPlayerIdeo(ritual.ideo);

			ref var plan = ref PrepatcherFields.PreceptRitualPlan(ritual);
			// The runtime type cannot change, so the dispatch answer is cached on the ritual itself.
			// This keeps a reflection or dictionary lookup out of the per-tick path.
			if (!plan.KindKnown)
			{
				plan.BaseRitual = IsBaseRitualTick(ritual.GetType());
				plan.KindKnown = true;
			}
			if (!plan.BaseRitual)
				return false;

			var obligations = ritual.activeObligations;
			if (obligations != null && obligations.Count != 0)
				return false;

			var triggers = ritual.obligationTriggers;
			if (triggers == null)
				return true;

			var version = UVersion(triggers);
			var flags = TriggerFlags();
			if (plan.Source == null || !ReferenceEquals(plan.Source, triggers) ||
				plan.Version != version || plan.Flags != flags)
			{
				if (!RebuildRitualPlan(ritual, ref plan, triggers, version, flags))
					return false;
			}

			if (plan.HasOtherTickTrigger || plan.HasNonPlayerDate)
				return false;

			if (!plan.HasDate)
				return true;

			if (ritual.isAnytime)
				return true;

			return !playerHasIdeo;
		}

		private static int TriggerFlags()
		{
			var flags = 0;
			if (PrepatcherState.BaseTriggerTickPatched)
				flags |= 1;
			if (PrepatcherState.DateTriggerTickPatched)
				flags |= 2;
			return flags;
		}

		/// <summary>
		/// Scans the trigger list once per list version. A null trigger is treated as inert because
		/// calling it would throw; every unexpected shape is treated as tickable, which keeps the
		/// vanilla call rather than losing real work.
		/// </summary>
		private static bool RebuildRitualPlan(Precept_Ritual ritual, ref RitualPlan plan,
			List<RitualObligationTrigger> triggers, int version, int flags)
		{
			try
			{
				plan.Source = triggers;
				plan.Version = version;
				plan.Flags = flags;
				plan.HasDate = false;
				plan.HasNonPlayerDate = false;
				plan.HasOtherTickTrigger = false;

				for (var i = 0; i < triggers.Count; i++)
				{
					var trigger = triggers[i];
					if (trigger == null)
						continue;

					// A trigger that points at another ritual would be classified against the wrong
					// ideoligion. Keep the vanilla call instead of guessing.
					if (trigger.ritual != null && !ReferenceEquals(trigger.ritual, ritual))
					{
						plan.HasOtherTickTrigger = true;
						return true;
					}

					switch (TriggerShapeOf(trigger))
					{
						case RitualTriggerShape.Base:
							if ((flags & 1) != 0)
							{
								plan.HasOtherTickTrigger = true;
								return true;
							}
							continue;
						case RitualTriggerShape.Date:
							if ((flags & 2) != 0)
							{
								plan.HasOtherTickTrigger = true;
								return true;
							}
							plan.HasDate = true;
							if (!trigger.mustBePlayerIdeo)
								plan.HasNonPlayerDate = true;
							continue;
						default:
							plan.HasOtherTickTrigger = true;
							return true;
					}
				}
				return true;
			}
			catch (Exception)
			{
				// A broken classification must disable the shortcut, not throw from the tick loop.
				_ritualBroken = true;
				plan.Source = null;
				return false;
			}
		}

		private static bool IsBaseRitualTick(Type type)
		{
			bool result;
			if (RitualBaseTick.TryGetValue(type, out result))
				return result;

			try
			{
				var method = type.GetMethod(nameof(Precept.Tick),
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
					Type.EmptyTypes, null);
				result = method != null && method.DeclaringType == typeof(Precept_Ritual);
			}
			catch (Exception)
			{
				result = false;
			}

			RitualBaseTick[type] = result;
			return result;
		}

		private static RitualTriggerShape TriggerShapeOf(RitualObligationTrigger trigger)
		{
			var type = trigger.GetType();
			RitualTriggerShape shape;
			if (TriggerShapes.TryGetValue(type, out shape))
				return shape;

			var method = type.GetMethod(nameof(RitualObligationTrigger.Tick),
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
				Type.EmptyTypes, null);
			if (method == null || method.DeclaringType == typeof(RitualObligationTrigger))
				shape = RitualTriggerShape.Base;
			else if (method.DeclaringType == typeof(RitualObligationTrigger_Date))
				shape = RitualTriggerShape.Date;
			else
				shape = RitualTriggerShape.Other;

			TriggerShapes[type] = shape;
			return shape;
		}

		private static void Rebuild(ref Stamp stamp, List<Precept> precepts, int version)
		{
			var count = precepts.Count;
			if (stamp.Tickable == null || stamp.Tickable.Length < count)
				stamp.Tickable = new Precept[Math.Max(count, 4)];

			var tickable = stamp.Tickable;
			var used = 0;
			for (var i = 0; i < count; i++)
			{
				var precept = precepts[i];
				if (precept != null && NeedsTick(precept.GetType()))
					tickable[used++] = precept;
			}

			// Drop references past the new count so a shrunken list cannot keep precepts alive.
			for (var i = used; i < stamp.Count; i++)
				tickable[i] = null;

			stamp.Count = used;
			stamp.Source = precepts;
			stamp.Version = version;
		}

		/// <summary>
		/// Whether a precept type declares its own <c>Tick</c>. An unreadable type is treated as tickable,
		/// which keeps the vanilla call rather than losing a real override.
		/// </summary>
		private static bool NeedsTick(Type type)
		{
			bool needs;
			if (TypeNeedsTick.TryGetValue(type, out needs))
				return needs;

			try
			{
				var method = type.GetMethod(nameof(Precept.Tick),
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
					Type.EmptyTypes, null);
				needs = method == null || method.DeclaringType != typeof(Precept);
			}
			catch (Exception)
			{
				needs = true;
			}

			TypeNeedsTick[type] = needs;
			return needs;
		}

		/// <summary>
		/// The base tick has to stay empty: a vanilla change or a foreign body rewrite would make every
		/// skipped base call lose real work.
		/// </summary>
		private static bool IsBaseTickEmpty()
		{
			return IsEmptyMethod(typeof(Precept).GetMethod(nameof(Precept.Tick)));
		}

		/// <summary>
		/// True when the method body contains only <c>nop</c>s plus a final <c>ret</c>. Single-byte
		/// opcodes only, so a real instruction anywhere in the body fails the test.
		/// </summary>
		private static bool IsEmptyMethod(MethodBase method)
		{
			var body = method?.GetMethodBody();
			var il = body?.GetILAsByteArray();
			if (il == null || il.Length == 0)
				return false;

			var sawRet = false;
			for (var i = 0; i < il.Length; i++)
			{
				if (il[i] == OpCodes.Ret.Value)
				{
					sawRet = true;
					continue;
				}
				if (il[i] != OpCodes.Nop.Value)
					return false;
			}
			return sawRet;
		}

		/// <summary>
		/// Proves the per-ritual plan field, the trigger-list version accessor and the empty base trigger
		/// tick before the ritual skip is allowed to run. A failed check disables only the ritual skip;
		/// the base precept skip keeps working.
		/// </summary>
		internal static bool ResolveRitualSkip()
		{
			if (_ritualProbed)
				return _ritualPassed;
			_ritualProbed = true;

			try
			{
				var ritual = (Precept_Ritual)RuntimeHelpers.GetUninitializedObject(typeof(Precept_Ritual));
				var triggers = new List<RitualObligationTrigger>();
				ritual.obligationTriggers = triggers;

				var version = UVersion(triggers);
				ref var plan = ref PrepatcherFields.PreceptRitualPlan(ritual);
				plan.Source = triggers;
				plan.Version = version;
				_ritualPassed = ReferenceEquals(plan.Source, triggers) && plan.Version == version &&
					IsEmptyMethod(typeof(RitualObligationTrigger).GetMethod(
						nameof(RitualObligationTrigger.Tick)));
			}
			catch (Exception)
			{
				_ritualPassed = false;
			}

			return _ritualPassed;
		}

		/// <summary>
		/// True when <c>Precept.Tick</c> is no longer an unpatched empty body. The ritual skip calls
		/// <c>Precept_Ritual.Tick</c>, which starts with <c>base.Tick()</c>, so this is a hard gate for
		/// that shortcut even when the separate base-precept filter stays disabled.
		/// </summary>
		internal static bool HasBasePreceptTickConflict()
		{
			var tick = AccessTools.Method(typeof(Precept), nameof(Precept.Tick));
			return tick == null || !IsEmptyMethod(tick) || HasAnyForeignPatch(tick);
		}

		/// <summary>
		/// True when a foreign patch touches <c>Precept_Ritual.Tick</c>. Skipping the whole body would
		/// lose every prefix, postfix, transpiler and finalizer attached to it.
		/// </summary>
		internal static bool HasPreceptRitualTickConflict()
		{
			var tick = AccessTools.Method(typeof(Precept_Ritual), nameof(Precept_Ritual.Tick));
			return tick == null || HasAnyForeignPatch(tick);
		}

		/// <summary>
		/// True when a foreign patch touches the empty <c>RitualObligationTrigger.Tick</c>. Such a patch
		/// would be lost for triggers that do not declare their own override.
		/// </summary>
		internal static bool HasBaseTriggerTickConflict()
		{
			var tick = AccessTools.Method(typeof(RitualObligationTrigger),
				nameof(RitualObligationTrigger.Tick));
			return tick == null || HasAnyForeignPatch(tick);
		}

		/// <summary>
		/// True when a foreign patch touches <c>RitualObligationTrigger_Date.Tick</c>. The shortcut
		/// treats a date trigger as an obligation-only call, so any other work would be lost.
		/// </summary>
		internal static bool HasDateTriggerTickConflict()
		{
			var tick = AccessTools.Method(typeof(RitualObligationTrigger_Date),
				nameof(RitualObligationTrigger_Date.Tick));
			return tick == null || HasAnyForeignPatch(tick);
		}

		private static bool HasAnyForeignPatch(MethodBase method)
		{
			if (PatchConflictGuard.HasForeignPatch(method))
				return true;

			var finalizers = new List<string>(1);
			PatchConflictGuard.CollectForeignFinalizers(method, finalizers);
			return finalizers.Count != 0;
		}

		/// <summary>
		/// Returns every reason the tick list must not be used, or null when it may. The compatibility
		/// helper records these as a patch conflict on <c>OptIdeoCheck</c>.
		/// </summary>
		internal static List<string> FindConflict()
		{
			var reasons = new List<string>(2);

			var tick = AccessTools.Method(typeof(Precept), nameof(Precept.Tick));
			if (tick == null)
			{
				reasons.Add("Precept.Tick is missing");
			}
			else
			{
				if (!IsBaseTickEmpty())
					reasons.Add("Precept.Tick is no longer empty");
				// Every patch kind would be lost for base precepts that are no longer called.
				PatchConflictGuard.CollectForeignConflicts(tick, includeAll: true, reasons);
				PatchConflictGuard.CollectForeignFinalizers(tick, reasons);
			}

			var ideoTick = AccessTools.Method(typeof(Ideo), nameof(Ideo.IdeoTick));
			if (ideoTick == null)
			{
				reasons.Add("Ideo.IdeoTick is missing");
			}
			else
			{
				// The body is replaced at load time. A foreign transpiler has no vanilla instructions left
				// to match, so it conflicts. A prefix or postfix still runs around the replacement exactly
				// as it ran around the original body — a throttle prefix that returns false still skips our
				// body on purpose — so those patches are kept and only reported as peers.
				PatchConflictGuard.CollectForeignTranspilers(ideoTick, reasons);
			}

			return reasons.Count == 0 ? null : reasons;
		}

		/// <summary>
		/// Names the foreign prefixes and postfixes on <c>Ideo.IdeoTick</c>. They are not conflicts because
		/// the body replacement runs inside them, but the name lets a slow ideo tick be traced to the mod
		/// that throttles or instruments it.
		/// </summary>
		internal static string DescribeIdeoTickPeers()
		{
			var tick = AccessTools.Method(typeof(Ideo), nameof(Ideo.IdeoTick));
			if (tick == null)
				return string.Empty;

			var info = Harmony.GetPatchInfo(tick);
			if (info == null)
				return string.Empty;

			var mod = YaOptMod.Instance;
			if (mod == null)
				return string.Empty;

			var harmonyId = mod.Harmony.Id;
			var earlyId = mod.EarlyHarmony.Id;
			List<string> peers = null;
			CollectPeers(info.Prefixes, "prefix", harmonyId, earlyId, ref peers);
			CollectPeers(info.Postfixes, "postfix", harmonyId, earlyId, ref peers);
			return peers == null ? string.Empty : string.Join("; ", peers);
		}

		private static void CollectPeers(IReadOnlyList<Patch> patches, string kind, string harmonyId,
			string earlyId, ref List<string> peers)
		{
			for (var i = 0; i < patches.Count; i++)
			{
				var owner = patches[i].owner;
				if (owner == harmonyId || owner == earlyId)
					continue;

				peers ??= new List<string>(2);
				peers.Add(owner + " (" + kind + ")");
			}
		}
	}
}
