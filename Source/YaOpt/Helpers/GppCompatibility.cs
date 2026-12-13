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
	/// <para>
	/// The state is read from Harmony patch info, so it follows what is actually attached rather than the
	/// saved setting value. That is deliberate - a patch can be installed by a feature this mod has no
	/// setting for - but it also defines the blind spot: GPP decides at load time whether to install and
	/// afterwards only re-checks its setting inside the hook, so turning a feature off mid-session leaves
	/// the patch attached and Harmony's patch info keeps reporting it. Only a restart removes it.
	/// </para>
	/// <para>
	/// Where a whitelist is needed, key it to the patch method rather than to the owner: GPP has several
	/// patches on some methods of interest and they share one owner string.
	/// </para>
	/// </remarks>
	internal static class GppCompatibility
	{
		private const string GppHarmonyPrefix = "wowgag.guiperformancepatch";

		// The mod's own About name, resolved at runtime so a rename on their side cannot leave these
		// tooltip reasons naming a title that no longer exists; see GppToggle.GppModName. Built as
		// properties rather than static fields: a static field would freeze whatever the name resolved to
		// when this class first initialised, which can be before the running mod list is published.
		private static string MaterialReason => GppToggle.GppModName + " (pawn material patches)";

		private static string CorpseReason => GppToggle.GppModName + " (reuse corpse rendering)";

		private static string FightTargetReason => GppToggle.GppModName + " (fight target reuse)";

		private static string InvisibilityReason => GppToggle.GppModName + " (invisibility judgment reuse)";

		private static string ConnectivityReason => GppToggle.GppModName + " (connectivity dedup)";

		private const string ParallelPawnTickType = "GUIPerformancePatch.GppParPawnTick";
		private const string ConnDedupType = "GUIPerformancePatch.GppConnDedup";
		private const string ForbidCacheType = "GUIPerformancePatch.GppForbidCache";
		private const string EmptyWorldObjectType = "GUIPerformancePatch.GppWorldObjTick";
		private const string TickProfilerType = "GUIPerformancePatch.GppTicks";

		private static string ParallelReason => GppToggle.GppModName + " (parallel pawn ticking)";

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
		/// Whitelists GPP's empty comp-tick skip on <c>WorldObject.Tick</c>: its prefix and its
		/// stats-only postfix both belong to the same feature, so neither is a lost foreign patch when
		/// the cache walks only the comps that override the phase.
		/// </summary>
		internal static bool IsCompatibleWorldObjectTickPatch(MethodBase target, Patch patch)
		{
			return IsWorldObjectTick(target) &&
				patch?.PatchMethod?.DeclaringType?.FullName == EmptyWorldObjectType;
		}

		private static bool IsWorldObjectTick(MethodBase target)
		{
			return target != null && target.Name == "Tick" &&
				target.DeclaringType == typeof(WorldObject) &&
				target.GetParameters().Length == 0;
		}

		/// <summary>
		/// Whitelists GPP's tick profiler on <c>WorldObjectsHolderTick</c>, which measures the loop instead of
		/// owning it.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The pair is <c>Start</c> and <c>Stop</c> around a stopwatch and nothing else: <c>Start</c> writes 0
		/// when the probe is off, <c>Stop</c> returns immediately on that 0, and this build's probe is off.
		/// Neither touches the object list, and a prefix that returns void cannot skip the method. When our
		/// prefix does skip it, their <c>__state</c> stays 0 and their postfix does nothing, so the two
		/// coexist in either direction.
		/// </para>
		/// <para>
		/// This matters because the pair is installed unconditionally, while the loop takeover next door
		/// (<c>GppWorldIdle</c>) is installed only when its setting is on at load. Treating the profiler as a
		/// conflict made the buckets unusable for anyone running GPP, even with every GPP tick feature off,
		/// and left nothing in the report that a reader could act on.
		/// </para>
		/// </remarks>
		internal static bool IsInertWorldObjectsHolderProfiler(MethodBase target, Patch patch)
		{
			if (target == null || target.Name != nameof(WorldObjectsHolder.WorldObjectsHolderTick))
				return false;

			var method = patch?.PatchMethod;
			if (method?.DeclaringType?.FullName != TickProfilerType)
				return false;

			return method.Name == "PreWObjects" || method.Name == "PostWObjects";
		}

		private static bool SetBan(string settingId, bool conflict, string reason)
		{
			if (!conflict)
				return CompatibilityDefines.Unban(settingId, "gpp");

			if (CompatibilityDefines.CachedBannedOptimizations.Contains(settingId) &&
				CompatibilityDefines.CachedBannedBy.TryGetValue(settingId, out var existing) &&
				existing == reason)
				return false;

			CompatibilityDefines.Ban(settingId, reason, "gpp");
			return true;
		}
	}
}