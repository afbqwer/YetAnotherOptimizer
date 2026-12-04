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

		private static readonly Dictionary<Type, bool> TypeNeedsTick = new Dictionary<Type, bool>(64);

		private static bool _probed;

		private static bool _probePassed;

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
		/// True when the fast path may run. The option can be toggled without a restart, so the setting is
		/// read directly; the injected field and the conflict answer are fixed after startup.
		/// </summary>
		public static bool CanRun()
		{
			return PrepatcherState.IdeoTickUsable && !PrepatcherState.IdeoTickConflict &&
				YaOptMod.Instance?.Settings?.OptIdeoCheck.Enabled == true;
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
			for (var i = 0; i < count; i++)
				tickable[i].Tick();
			return true;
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
			var body = typeof(Precept).GetMethod(nameof(Precept.Tick))?.GetMethodBody();
			var il = body?.GetILAsByteArray();
			if (il == null || il.Length == 0)
				return false;

			// Single-byte opcodes only, so a real instruction anywhere in the body fails the test.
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
				// The body is replaced at load time, so a foreign transpiler has no vanilla instructions to
				// match and a prefix written against the vanilla body can no longer rely on it.
				PatchConflictGuard.CollectForeignPrefixOrTranspilers(ideoTick, reasons);
			}

			return reasons.Count == 0 ? null : reasons;
		}
	}
}
