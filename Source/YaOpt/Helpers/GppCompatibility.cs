using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using YaOpt.Defines;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Locks YaOpt optimizations while WOWGAG's Performance Patch has an overlapping patch attached.
	/// </summary>
	/// <remarks>
	/// The state is read from Harmony patch info, so toggling a GPP feature on or off is reflected by
	/// the actual patch presence rather than by its saved setting value.
	/// </remarks>
	internal static class GppCompatibility
	{
		private const string GppHarmonyPrefix = "wowgag.guiperformancepatch";
		private const string MaterialReason = "WOWGAG's Performance Patch (pawn material patches)";
		private const string CorpseReason = "WOWGAG's Performance Patch (reuse corpse rendering)";
		private const string FightTargetReason = "WOWGAG's Performance Patch (fight target reuse)";
		private const string InvisibilityReason = "WOWGAG's Performance Patch (invisibility judgment reuse)";
		private const string ConnectivityReason = "WOWGAG's Performance Patch (connectivity dedup)";

		private const string ParallelPawnTickType = "GUIPerformancePatch.GppParPawnTick";
		private const string ConnDedupType = "GUIPerformancePatch.GppConnDedup";
		private const string ForbidCacheType = "GUIPerformancePatch.GppForbidCache";
		private const string EmptyWorldObjectType = "GUIPerformancePatch.GppWorldObjTick";
		private const string IdleWorldObjectType = "GUIPerformancePatch.GppWorldIdle";

		private const string ParallelReason = "WOWGAG's Performance Patch (parallel pawn ticking)";
		private const string IdleWorldObjectReason =
			"WOWGAG's Performance Patch (idle world-object tick skip)";

		private static string _parallelVerdict;

		private static bool _parallelScanned;

		private static readonly MethodInfo GetMaterial = AccessTools.Method(typeof(PawnRenderNodeWorker),
			nameof(PawnRenderNodeWorker.GetMaterialPropertyBlock));

		private static readonly MethodInfo PreDraw = AccessTools.Method(typeof(PawnRenderNodeWorker),
			nameof(PawnRenderNodeWorker.PreDraw));

		private static readonly MethodInfo ParallelPreDraw = AccessTools.Method(typeof(PawnRenderTree),
			nameof(PawnRenderTree.ParallelPreDraw));

		private static readonly MethodInfo BestAttackTarget = AccessTools.Method(
			typeof(AttackTargetFinder), nameof(AttackTargetFinder.BestAttackTarget));

		private static readonly MethodInfo IsPsychologicallyInvisible = AccessTools.Method(
			typeof(InvisibilityUtility), nameof(InvisibilityUtility.IsPsychologicallyInvisible),
			new[] { typeof(Pawn) });

		private static readonly MethodInfo HealthTick = AccessTools.Method(
			typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.HealthTick));

		private static readonly MethodInfo TickListTick = AccessTools.Method(
			typeof(TickList), nameof(TickList.Tick));

		private static readonly MethodInfo UpdateIncrementally = AccessTools.Method(
			typeof(ConnectivitySource), nameof(ConnectivitySource.UpdateIncrementally));

		private static readonly MethodInfo CheckCurrentToilEndOrFail = AccessTools.Method(
			typeof(JobDriver), nameof(JobDriver.CheckCurrentToilEndOrFail));

		private static readonly MethodInfo WorldObjectsHolderTick = AccessTools.Method(
			typeof(WorldObjectsHolder), nameof(WorldObjectsHolder.WorldObjectsHolderTick));

		/// <summary>
		/// Drops the per-pass memo so the next probe reads the current patch state. Called at the start of
		/// every compatibility pass.
		/// </summary>
		internal static void ResetScanCache()
		{
			_parallelScanned = false;
			_parallelVerdict = null;
		}

		/// <summary>
		/// Explains why the comp tick walk must stay off, or null. GPP's parallel pawn tick moves comp ticks
		/// onto worker threads, and the per-thing stamp that the walk writes is not synchronized, so a
		/// concurrent write plus a torn plan is a real hazard rather than a lost optimization.
		/// </summary>
		/// <remarks>
		/// An attached patch is the reliable signal. The saved setting is also read because GPP may install
		/// its patches after YaOpt, in which case the option has to be banned before the first tick.
		/// <para>
		/// The answer is memoized for the pass: three detectors ask it, and each answer costs several
		/// <c>GetPatchInfo</c> calls plus a type probe that is guaranteed to miss when GPP is not installed.
		/// </para>
		/// </remarks>
		internal static string DescribeParallelPawnTick()
		{
			if (_parallelScanned)
				return _parallelVerdict;

			_parallelScanned = true;

			if (HasGppPatchType(HealthTick, ParallelPawnTickType) ||
				HasGppPatchType(TickListTick, ParallelPawnTickType) ||
				HasParallelPawnTickPrefix())
				return _parallelVerdict = ParallelReason + " is patched in";

			if (HasParallelPawnTickSetting())
				return _parallelVerdict = ParallelReason + " is enabled in its settings";

			return null;
		}

		private static bool HasParallelPawnTickPrefix()
		{
			for (var i = 0; i < ThingCompTickCache.Targets.Length; i++)
			{
				if (HasGppPatchType(ThingCompTickCache.Targets[i], ParallelPawnTickType))
					return true;
			}
			return false;
		}

		private static bool HasParallelPawnTickSetting()
		{
			try
			{
				var mod = AccessTools.TypeByName("GUIPerformancePatch.GppMod");
				var getter = mod == null ? null : AccessTools.PropertyGetter(mod, "Settings");
				var settings = getter == null ? null : getter.Invoke(null, null);
				if (settings == null)
					return false;

				var field = settings.GetType().GetField("parPawnTick",
					BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				return field?.GetValue(settings) is bool enabled && enabled;
			}
			catch (Exception)
			{
				// An unreadable GPP version with parallel ticking possible is treated as enabled.
				return HasGppAssembly();
			}
		}

		private static bool HasGppAssembly()
		{
			foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
			{
				if (assembly.GetName().Name == "GUIPerformancePatch")
					return true;
			}
			return false;
		}

		internal static bool Refresh()
		{
			var materialConflict = HasGppMaterialPatch(GetMaterial) || HasGppMaterialPatch(PreDraw);
			var corpseConflict = HasGppPatchType(ParallelPreDraw, "GUIPerformancePatch.GppRenderOpt");
			var fightTargetConflict = HasGppPatchType(BestAttackTarget, "GUIPerformancePatch.GppFightTarget");
			// GPP's prefix writes __result and can skip the original. YaOpt's cache would write the
			// same result from a second can-skip prefix; ban this option whenever GPP's counterpart
			// is attached so only one cache answers the query.
			var invisibilityConflict = HasGppPatchType(IsPsychologicallyInvisible,
				"GUIPerformancePatch.GppInvisible");
			// GPP's dedup transpiler rewrites the same ldsfld/Clear anchors YaOpt's connectivity
			// patch consumes. GPP attaches first at startup, so YaOpt would only log a no-op shape
			// warning. Lock the option while the counterpart is attached.
			var connectivityConflict = HasGppPatchType(UpdateIncrementally, ConnDedupType);

			var changed = SetBan(nameof(YaOptSettings.OptParallelMaterialUpdate), materialConflict,
				MaterialReason);
			changed |= SetBan(nameof(YaOptSettings.OptReuseCorpseRender), corpseConflict, CorpseReason);
			changed |= SetBan(nameof(YaOptSettings.OptFightTargetReuse), fightTargetConflict,
				FightTargetReason);
			changed |= SetBan(nameof(YaOptSettings.OptInvisibilityCache), invisibilityConflict,
				InvisibilityReason);
			changed |= SetBan(nameof(YaOptSettings.OptConnectivityUpdate), connectivityConflict,
				ConnectivityReason);
			return changed;
		}

		private static bool HasGppMaterialPatch(MethodBase target)
		{
			var info = target == null ? null : Harmony.GetPatchInfo(target);
			if (info == null)
				return false;

			foreach (var patch in info.Transpilers)
			{
				if (IsGppOwner(patch))
					return true;
			}

			return HasGppPatchType(info, "GUIPerformancePatch.GppMatFacts") ||
				HasGppPatchType(info, "GUIPerformancePatch.GppMatColorId") ||
				HasGppPatchType(info, "GUIPerformancePatch.GppPreDrawSkip");
		}

		private static bool HasGppPatchType(MethodBase target, string typeName)
		{
			var info = target == null ? null : Harmony.GetPatchInfo(target);
			return info != null && HasGppPatchType(info, typeName);
		}

		private static bool HasGppPatchType(HarmonyLib.Patches info, string typeName)
		{
			return HasGppPatchType(info.Prefixes, typeName) ||
				HasGppPatchType(info.Postfixes, typeName) ||
				HasGppPatchType(info.Transpilers, typeName);
		}

		private static bool HasGppPatchType(IEnumerable<Patch> patches, string typeName)
		{
			if (patches == null)
				return false;

			foreach (var patch in patches)
			{
				if (patch?.PatchMethod?.DeclaringType?.FullName == typeName)
					return true;
			}
			return false;
		}

		private static bool IsGppOwner(Patch patch)
		{
			return patch?.owner != null &&
				patch.owner.StartsWith(GppHarmonyPrefix, System.StringComparison.Ordinal);
		}

		/// <summary>
		/// Returns true when a foreign patch on <see cref="JobDriver.CheckCurrentToilEndOrFail"/>
		/// coexists with the condition cadence, so the cadence option keeps its default.
		/// </summary>
		/// <remarks>
		/// GPP's forbid cache transpiler only brackets the body with <c>EnterInj</c>/<c>LeaveInj</c>
		/// so <c>ForbidUtility.IsForbidden</c> can reuse a result within one end check. The cadence
		/// prefix skips that body on non-due ticks, which skips both halves of the bracket together:
		/// the scope is never left half-entered, and on a due tick the transpiler runs exactly as it
		/// would without the cadence. GPP's cache is simply not consulted on the ticks the cadence
		/// removes, where no forbid check runs at all.
		/// </remarks>
		internal static bool IsCompatibleEndCheckPatch(MethodBase target, Patch patch)
		{
			return target == CheckCurrentToilEndOrFail &&
				patch?.PatchMethod?.DeclaringType?.FullName == ForbidCacheType;
		}

		/// <summary>
		/// True when GPP's empty comp-tick skip owns <c>WorldObject.Tick</c>.
		/// </summary>
		/// <remarks>
		/// That prefix calls <c>CompTick</c> on exactly the comps whose type overrides it and then
		/// returns false, so it replaces the base loop instead of editing it. For every object the
		/// world-object cache skips (no comp overrides <c>CompTick</c>) it calls nothing and drops the
		/// original body, which is why the cache may treat the wrapped body as the verified loop.
		/// </remarks>
		internal static bool SkipsEmptyWorldObjectCompTick(MethodBase target)
		{
			return IsWorldObjectTick(target) && HasGppPatchType(target, EmptyWorldObjectType);
		}

		/// <summary>
		/// Whitelists GPP's empty comp-tick skip on <c>WorldObject.Tick</c>: its prefix and its
		/// stats-only postfix both belong to the same feature, so neither is a lost foreign patch when
		/// the cache skips <c>DoTick</c> for an inert object.
		/// </summary>
		internal static bool IsCompatibleWorldObjectTickPatch(MethodBase target, Patch patch)
		{
			return IsWorldObjectTick(target) &&
				patch?.PatchMethod?.DeclaringType?.FullName == EmptyWorldObjectType;
		}

		/// <summary>
		/// Returns why GPP's idle world-object skip makes the load-time holder replacement unreachable,
		/// or null when that feature is not attached.
		/// </summary>
		/// <remarks>
		/// <c>GppWorldIdle</c> is a priority-0 boolean prefix on <c>WorldObjectsHolderTick</c>: it runs
		/// the whole object loop itself and returns false, so the replaced body is never entered. Its
		/// bail-outs (non-main thread, its own foreign-patch watch, the every-256th-tick sample) do fall
		/// back to the body, but none of them is a state the replacement can rely on.
		/// </remarks>
		internal static string DescribeIdleWorldObjectTakeover()
		{
			if (!HasGppPatchType(WorldObjectsHolderTick, IdleWorldObjectType))
				return null;

			return IdleWorldObjectReason + " runs the object loop from its own prefix";
		}

		private static bool IsWorldObjectTick(MethodBase target)
		{
			return target != null && target.Name == "Tick" &&
				target.DeclaringType == typeof(WorldObject) &&
				target.GetParameters().Length == 0;
		}

		private static bool SetBan(string settingId, bool conflict, string reason)
		{
			if (!conflict)
				return CompatibilityDefines.Unban(settingId);

			if (CompatibilityDefines.CachedBannedOptimizations.Contains(settingId) &&
				CompatibilityDefines.CachedBannedBy.TryGetValue(settingId, out var existing) &&
				existing == reason)
				return false;

			CompatibilityDefines.Ban(settingId, reason);
			return true;
		}
	}
}