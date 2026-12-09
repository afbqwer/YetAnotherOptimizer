using HarmonyLib;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Returns <c>BodyPartRecord.Index</c> from the injected per-part index instead of a linear search.
	/// </summary>
	/// <remarks>
	/// Vanilla computes the property as <c>body.GetIndexOfPart(this)</c>, which walks all body parts. It is
	/// used by <c>Scribe_BodyParts</c> for every part-bearing hediff on every save, and by the save loader
	/// when it rebuilds the part table. The injected value is assigned from the same <c>AllParts</c> list,
	/// so the answer is identical; an unnumbered part falls back to the vanilla search, which is also how
	/// a part that is not in its body answers -1.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMissingPartsIndex"/>
	[HarmonyPatch(typeof(BodyPartRecord), nameof(BodyPartRecord.Index), MethodType.Getter)]
	internal static class Verse_BodyPartRecord_Index
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			return settings.OptMissingPartsIndex.Enabled &&
				PrepatcherState.MissingPartsActive;
		}

		[HarmonyPriority(Priority.Low)]
		static bool Prefix(BodyPartRecord __instance, ref int __result)
		{
			var raw = __instance.PartIndex();
			if (raw == 0)
				return true;

			// A stale number after a def hot reload or a mod-edited body must not stand in for a part
			// the list no longer holds; the vanilla search returns -1 there.
			var body = __instance.body;
			if (body == null || body.GetPartAtIndex(raw - 1) != __instance)
				return true;

			__result = raw - 1;
			return false;
		}
	}
}
