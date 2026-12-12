using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Serves <see cref="TaleManager.GetLatestTale"/> from the per-(def, pawn) single-slot index.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Priority: this Prefix uses the default Harmony Normal priority (no <see cref="HarmonyPriority"/>
	/// attribute). It must run AFTER GPP's <c>GppOpinionSplit.PreIn</c> Prefix on this method, which
	/// installs at priority 800 and returns <c>void</c>
	/// (<c>D:\game\New-Folder\perf\gpp-decomp\GUIPerformancePatch\GppOpinionSplit.cs</c> 273-296). Harmony
	/// executes higher-priority Prefixes first, so Normal (0) always runs later than 800.
	/// </para>
	/// <para>
	/// Why: GPP pairs <c>PreIn</c> with a finalizer <c>FinIn</c> at Normal priority
	/// (GppOpinionSplit.cs 811-856). <c>PreIn</c> writes the start timestamp into <c>__state</c> only
	/// while its nesting <c>depth</c> is above zero and never touches <c>depth</c>; <c>FinIn</c> adds the
	/// elapsed time only for a non-zero <c>__state</c>. The <c>PreOp</c>/<c>FinOp</c> pair that does
	/// <c>depth++</c> / <c>depth--</c> belongs to a different target, <c>Pawn_RelationsTracker.OpinionOf</c>
	/// (256-262, 734-746, 794-808), and the <c>depth</c> counter is balanced only there. Skipping this
	/// method's body before <c>PreIn</c> would therefore not corrupt any counter — it would leave
	/// <c>__state</c> at zero, which makes GPP's <c>GetLatestTale</c> sub-measurement read 0 forever: a
	/// measurement blind spot, not a behaviour change. The patch spec's literal 900 would produce exactly
	/// that; the Normal priority below is the deliberate deviation from that number, matching
	/// analysis §4.7.
	/// </para>
	/// <para>
	/// Miss equivalence: when the fingerprint check passes, the index already covers the whole list —
	/// <c>Rebuild</c> enumerates every tale and Add/RemoveTale maintain it incrementally, and tales
	/// only ever enter the list through <c>Add</c>, which <c>AddSlot</c> covers. So an absent key is
	/// equivalent to the vanilla scan returning null: a miss sets <c>__result = null</c> and short-
	/// circuits instead of falling through to the O(N) scan. The only non-decidable boundary is
	/// <c>def == null</c>, which keeps <c>return true</c>; vanilla scans there and necessarily nulls.
	/// </para>
	/// </remarks>
	[HarmonyPatch(typeof(TaleManager), nameof(TaleManager.GetLatestTale))]
	internal static class RimWorld_TaleManager_GetLatestTale
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptTaleIndex.Enabled;
		}

		static bool Prefix(TaleManager __instance, TaleDef def, Pawn pawn, ref Tale __result)
		{
			if (!YaOptGlobal.Settings.OptTaleIndex.Applied)
				return true;

			// Vanilla scans the whole list and necessarily returns null for a null def; keep the
			// original method on that boundary instead of taking it over.
			if (def == null)
				return true;

			if (TaleLatestIndex.TryGetLatest(__instance, def, pawn, out var tale))
			{
				__result = tale;
				return false;
			}

			// Key absent: the covered index agrees with a null vanilla result. Short-circuit rather
			// than paying the full-list scan on this common negative case.
			__result = null;
			return false;
		}
	}
}
