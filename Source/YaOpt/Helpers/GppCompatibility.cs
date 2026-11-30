using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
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

		private static int _lastUiRefreshFrame = -1;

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

			var changed = SetBan(nameof(YaOptSettings.OptParallelMaterialUpdate), materialConflict,
				MaterialReason);
			changed |= SetBan(nameof(YaOptSettings.OptReuseCorpseRender), corpseConflict, CorpseReason);
			changed |= SetBan(nameof(YaOptSettings.OptFightTargetReuse), fightTargetConflict,
				FightTargetReason);
			changed |= SetBan(nameof(YaOptSettings.OptInvisibilityCache), invisibilityConflict,
				InvisibilityReason);
			return changed;
		}

		/// <summary>
		/// Re-checks attached patches while the settings window is open and reapplies YaOpt patches when
		/// the lock state changes, so turning a GPP counterpart off makes the YaOpt option usable.
		/// </summary>
		internal static void RefreshFromSettingsWindow()
		{
			var frame = UnityEngine.Time.frameCount;
			if (frame == _lastUiRefreshFrame)
				return;
			_lastUiRefreshFrame = frame;
			if (Refresh())
				YaOpt.Patches.Patcher.TryPatch(true, false);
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