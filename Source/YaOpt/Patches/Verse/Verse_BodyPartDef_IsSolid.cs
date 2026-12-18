using System.Collections.Generic;
using HarmonyLib;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Answers <c>BodyPartDef.IsSolid</c> from the def once the hediff list is known to contain no added
	/// part, skipping the per-ancestor rescans.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla walks the part and every ancestor and, for each one, scans the whole hediff list looking
	/// for a <c>Hediff_AddedPart</c> on that part. Only when the whole chain has none does it return the
	/// def's own <c>solid</c> field. A single pass over the list can prove that case, which is the common
	/// one; when any added part exists the vanilla body runs so the per-part matching is unchanged.
	/// </para>
	/// <para>
	/// The fallback value is the instance's <c>solid</c> field, not the argument part's def, because the
	/// method is an instance member: other callers may invoke it on a different def than
	/// <c>part.def</c>. Returning the field keeps every call site exact, including a null part.
	/// </para>
	/// <para>
	/// A null <c>hediffs</c> list keeps the vanilla body. Vanilla reaches the list solely through the
	/// part loop, so <c>IsSolid(null, null)</c> answers the def's own <c>solid</c> field without
	/// touching it - foreign mods read the definition value exactly that way - while a null list under
	/// a real part dereferences it and throws, and the original body keeps that exception point.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptIsSolidFastPath"/>
	[HarmonyPatch(typeof(BodyPartDef), nameof(BodyPartDef.IsSolid))]
	internal static class Verse_BodyPartDef_IsSolid
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptIsSolidFastPath.Enabled;
		}

		// Low priority so a foreign prefix gets the first say; a skip here also skips the body and
		// every foreign transpiler, which PatchConflictDetector reports.
		[HarmonyPriority(Priority.Low)]
		static bool Prefix(BodyPartDef __instance, List<Hediff> hediffs, ref bool __result)
		{
			// A null list is either the definition-only query or a caller error; the original body
			// answers the first and keeps the exception of the second.
			if (hediffs == null)
				return true;

			for (var i = 0; i < hediffs.Count; i++)
			{
				if (hediffs[i] is Hediff_AddedPart)
					return true;
			}

			__result = __instance.solid;
			return false;
		}
	}
}
