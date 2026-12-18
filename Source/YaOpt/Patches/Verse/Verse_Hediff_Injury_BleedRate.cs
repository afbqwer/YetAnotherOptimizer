using HarmonyLib;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Answers <c>Hediff_Injury.BleedRate</c> with zero when the injury is already tended or permanent,
	/// before the expensive solid-part scan runs.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla evaluates <c>(Part != null &amp;&amp; Part.def.IsSolid(Part, hediffs)) || IsTended() ||
	/// IsPermanent()</c>. <c>IsSolid</c> walks the part's ancestor chain and rescans the whole hediff list
	/// once per ancestor, and every hurt pawn pays it for every injury on each bleed-rate recalculation.
	/// Most injuries in a colony are tended, so the cheap answer is already decided before that scan.
	/// </para>
	/// <para>
	/// Moving the two cheap predicates first cannot change the value: every branch it reaches returns
	/// zero, and a tended or permanent injury also returns zero in vanilla regardless of whether the part
	/// is solid. The dead and non-bleeding pawns keep the vanilla path so the original evaluation order
	/// is preserved when both cheap predicates are false.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptBleedRateTendedFirst"/>
	[HarmonyPatch(typeof(Hediff_Injury), nameof(Hediff_Injury.BleedRate), MethodType.Getter)]
	internal static class Verse_Hediff_Injury_BleedRate
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptBleedRateTendedFirst.Enabled;
		}

		// Low priority so a foreign prefix gets the first say; a skip here also skips the body and
		// every foreign transpiler, which PatchConflictDetector reports.
		[HarmonyPriority(Priority.Low)]
		static bool Prefix(Hediff_Injury __instance, ref float __result)
		{
			// Vanilla answers zero for both cases as well; running the original keeps the exception
			// point and the remaining checks unchanged for pawns that cannot bleed anyway.
			if (__instance.pawn.Dead || !__instance.pawn.health.CanBleed)
				return true;

			if (__instance.IsTended() || __instance.IsPermanent())
			{
				__result = 0f;
				return false;
			}

			return true;
		}
	}
}
