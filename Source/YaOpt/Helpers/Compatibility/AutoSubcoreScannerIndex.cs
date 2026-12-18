using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Per-map index of colonist buildings that carry Automatic Subcore Scanning's
	/// <c>CompBuildingEnterableAutoload</c>, used by its scanner work giver.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>FindScannerUtils.FindValidAndReadyEnterables</c> enumerates
	/// <c>ListerBuildings.allBuildingsColonist</c> and calls
	/// <c>TryGetComp&lt;CompBuildingEnterableAutoload&gt;</c> on every player building for every work
	/// scan. Every idle colonist with Basic work runs that scan, so the cost grows with the number
	/// of buildings in the colony even when there is no scanner at all.
	/// </para>
	/// <para>
	/// The index is built lazily from the same <c>allBuildingsColonist</c> list, preserving its order,
	/// and is then kept current by <c>ListerBuildings.Add/Remove</c>. The mod's own
	/// <c>IsReadyForPawn</c> and <c>CanAcceptPawn</c> methods still decide which indexed scanners are
	/// returned. <c>IsReadyForPawn</c> is evaluated first because both predicates are side-effect free
	/// and the readiness check avoids running the acceptance branch (including its failure messages)
	/// for scanners that are not waiting for a pawn.
	/// </para>
	/// <para>
	/// The component type and its methods live in another mod assembly, so they are resolved by name
	/// and invoked through compiled open-instance delegates. Any resolution failure leaves the mod's
	/// original method untouched.
	/// </para>
	/// </remarks>
	internal static class AutoSubcoreScannerIndex
	{
		private const string FindScannerUtilsTypeName =
			"Lomzie.AutomaticSubcoreScanning.AI.FindScannerUtils";

		private const string CompTypeName =
			"Lomzie.AutomaticSubcoreScanning.CompBuildingEnterableAutoload";

		private const string FindValidAndReadyEnterablesMethodName = "FindValidAndReadyEnterables";

		private struct Entry
		{
			public Building Building;

			public ThingComp Comp;
		}

		private sealed class State
		{
			public readonly List<Entry> Entries = new List<Entry>(4);

			public bool Built;
		}

		private static readonly Dictionary<ListerBuildings, State> States =
			new Dictionary<ListerBuildings, State>();

		private static bool _resolveAttempted;

		private static bool _resolved;

		private static string _failure = string.Empty;

		private static Type _compType;

		private static Func<ThingComp, Pawn, bool> _canAcceptPawn;

		private static Func<ThingComp, bool> _isReadyForPawn;

		internal static MethodBase FindValidAndReadyEnterablesMethod { get; private set; }

		static AutoSubcoreScannerIndex()
		{
			UpdateCallbackHelper.RegisterClearCacheCallback(Clear);
		}

		/// <summary>
		/// Resolves the mod types and builds the comp-method delegates once per session.
		/// </summary>
		internal static bool EnsureResolved(out string failure)
		{
			if (_resolveAttempted)
			{
				failure = _failure;
				return _resolved;
			}

			_resolveAttempted = true;
			_resolved = false;
			_failure = string.Empty;

			var utilsType = TypeLookup.Get(FindScannerUtilsTypeName);
			if (utilsType == null)
				return Fail(out failure, "FindScannerUtils type was not found");

			var method = AccessTools.Method(utilsType, FindValidAndReadyEnterablesMethodName,
				new[] { typeof(Pawn) });
			if (method == null || method.ReturnType != typeof(IEnumerable<Building_Enterable>))
				return Fail(out failure,
					"FindValidAndReadyEnterables(Pawn) no longer returns IEnumerable<Building_Enterable>");

			var compType = TypeLookup.Get(CompTypeName);
			if (compType == null || !typeof(ThingComp).IsAssignableFrom(compType))
				return Fail(out failure, "CompBuildingEnterableAutoload type was not found");

			var canAccept = compType.GetMethod("CanAcceptPawn",
				BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(Pawn) }, null);
			if (canAccept == null || canAccept.IsStatic || canAccept.ReturnType != typeof(bool))
				return Fail(out failure,
					"CompBuildingEnterableAutoload.CanAcceptPawn(Pawn) could not be resolved");

			var readyGetter = compType.GetProperty("IsReadyForPawn",
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetGetMethod(true);
			if (readyGetter == null || readyGetter.IsStatic || readyGetter.ReturnType != typeof(bool))
				return Fail(out failure,
					"CompBuildingEnterableAutoload.IsReadyForPawn could not be resolved");

			try
			{
				_canAcceptPawn = BuildCanAcceptDelegate(compType, canAccept);
				_isReadyForPawn = BuildReadyDelegate(compType, readyGetter);
			}
			catch (Exception ex)
			{
				return Fail(out failure, "delegate creation failed: " + ex.Message);
			}

			_compType = compType;
			FindValidAndReadyEnterablesMethod = method;
			_resolved = true;
			failure = string.Empty;
			return true;
		}

		/// <summary>
		/// Drop-in replacement for the mod's work-scan query. Returns false only when the original
		/// method should run instead (unresolved reflection or a pawn without a map).
		/// </summary>
		internal static bool TryFindValidAndReadyEnterables(Pawn pawn,
			out IEnumerable<Building_Enterable> result)
		{
			result = null;
			if (pawn == null || pawn.Map == null || !_resolved)
				return false;

			var lister = pawn.Map.listerBuildings;
			if (lister == null)
				return false;

			var state = GetState(lister);
			if (state.Entries.Count == 0)
			{
				result = Array.Empty<Building_Enterable>();
				return true;
			}

			var matches = new List<Building_Enterable>(state.Entries.Count);
			for (var i = 0; i < state.Entries.Count; i++)
			{
				var entry = state.Entries[i];
				var comp = entry.Comp;
				if (!_isReadyForPawn(comp))
					continue;
				if (!_canAcceptPawn(comp, pawn))
					continue;
				if (entry.Building is Building_Enterable enterable)
					matches.Add(enterable);
			}

			result = matches;
			return true;
		}

		internal static void OnAdded(ListerBuildings lister, Building building)
		{
			if (building == null || !_resolved)
				return;
			if (!States.TryGetValue(lister, out var state) || !state.Built)
				return;
			if (building.Faction != Faction.OfPlayer)
				return;

			var props = building.def.building;
			if (props != null && props.isNaturalRock)
				return;

			var comp = FindComp(building);
			if (comp != null)
				state.Entries.Add(new Entry { Building = building, Comp = comp });
		}

		internal static void OnRemoved(ListerBuildings lister, Building building)
		{
			if (building == null || !States.TryGetValue(lister, out var state) || !state.Built)
				return;

			var entries = state.Entries;
			for (var i = 0; i < entries.Count; i++)
			{
				if (!ReferenceEquals(entries[i].Building, building))
					continue;
				entries.RemoveAt(i);
				return;
			}
		}

		internal static void OnDisposed(ListerBuildings lister)
		{
			if (lister != null)
				States.Remove(lister);
		}

		private static State GetState(ListerBuildings lister)
		{
			if (States.TryGetValue(lister, out var state) && state.Built)
				return state;

			if (state == null)
			{
				state = new State();
				States.Add(lister, state);
			}
			else
			{
				state.Entries.Clear();
			}

			var buildings = lister.allBuildingsColonist;
			for (var i = 0; i < buildings.Count; i++)
			{
				var building = buildings[i];
				var comp = FindComp(building);
				if (comp != null)
					state.Entries.Add(new Entry { Building = building, Comp = comp });
			}

			state.Built = true;
			return state;
		}

		private static ThingComp FindComp(Building building)
		{
			if (!(building is ThingWithComps withComps))
				return null;

			var comps = withComps.AllComps;
			for (var i = 0; i < comps.Count; i++)
			{
				if (_compType.IsInstanceOfType(comps[i]))
					return comps[i];
			}
			return null;
		}

		private static void Clear()
		{
			States.Clear();
		}

		private static bool Fail(out string failure, string message)
		{
			_failure = message;
			failure = message;
			_resolved = false;
			return false;
		}

		private static Func<ThingComp, Pawn, bool> BuildCanAcceptDelegate(Type compType,
			MethodInfo method)
		{
			var dynamicMethod = new DynamicMethod("YaOpt_AutoSubcoreCanAcceptPawn", typeof(bool),
				new[] { typeof(ThingComp), typeof(Pawn) }, typeof(AutoSubcoreScannerIndex).Module, true);
			var il = dynamicMethod.GetILGenerator();
			il.Emit(OpCodes.Ldarg_0);
			il.Emit(OpCodes.Castclass, compType);
			il.Emit(OpCodes.Ldarg_1);
			il.Emit(OpCodes.Callvirt, method);
			il.Emit(OpCodes.Ret);
			return (Func<ThingComp, Pawn, bool>)dynamicMethod.CreateDelegate(
				typeof(Func<ThingComp, Pawn, bool>));
		}

		private static Func<ThingComp, bool> BuildReadyDelegate(Type compType, MethodInfo getter)
		{
			var dynamicMethod = new DynamicMethod("YaOpt_AutoSubcoreIsReadyForPawn", typeof(bool),
				new[] { typeof(ThingComp) }, typeof(AutoSubcoreScannerIndex).Module, true);
			var il = dynamicMethod.GetILGenerator();
			il.Emit(OpCodes.Ldarg_0);
			il.Emit(OpCodes.Castclass, compType);
			il.Emit(OpCodes.Callvirt, getter);
			il.Emit(OpCodes.Ret);
			return (Func<ThingComp, bool>)dynamicMethod.CreateDelegate(typeof(Func<ThingComp, bool>));
		}
	}
}