using System.Collections.Generic;
using HarmonyLib;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Answers the unfiltered <c>GetNotMissingParts</c> query with <c>BodyDef.AllParts</c> when no body
	/// part is missing.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The vanilla method is an iterator over all 64 body parts and calls <c>PartIsMissing</c> for each
	/// one, which scans the hediff list. With no missing part the filter removes nothing, so the result
	/// is the body's part list itself - element for element, in the same order.
	/// </para>
	/// <para>
	/// Only the default query takes the fast path: any height, depth, tag or parent filter still needs
	/// the per-part predicate. <see cref="MissingPartsIndex"/> decides whether the list is safe to hand
	/// out; a stale entry makes this prefix fall back to vanilla, which never writes on the read path.
	/// </para>
	/// <para>
	/// Returns the body's own list rather than a copy. Nothing in vanilla mutates the result of this
	/// method, but a mod that casts it to <c>List</c> and edits it would now edit
	/// <c>BodyDef.AllParts</c>; the alternative was an allocation per call on a path that runs thousands
	/// of times per second.
	/// </para>
	/// <para>
	/// A caller that amputates a part while enumerating the result sees the whole list here, whereas the
	/// vanilla iterator would skip the removed part from that point on. Vanilla has no such caller;
	/// iterating a body-part list while changing the hediff set is already outside what the original
	/// supports.
	/// </para>
	/// <para>
	/// The list is the one the index was built against, not <c>pawn.def.race.body</c>: a race can have a
	/// body per life stage and a mod can replace <c>Pawn.RaceProps</c>, and both only rewrite
	/// Assembly-CSharp call sites. A mod that swaps the body <b>without</b> reaching <c>DirtyCache</c>
	/// leaves the index on the previous body until the set is rebuilt; that window returns what the
	/// unsuppressed vanilla path would have returned, and every per-part reader rejects the foreign parts
	/// through <see cref="MissingPartsIndex.TryGetPartIndex"/> in the meantime.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMissingPartsIndex"/>
	[HarmonyPatch(typeof(HediffSet), nameof(HediffSet.GetNotMissingParts))]
	internal static class Verse_HediffSet_GetNotMissingParts
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			return settings.OptMissingPartsIndex.Enabled &&
				PrepatcherState.MissingPartsActive;
		}

		// Low priority so a foreign prefix gets the first say; a skip here also skips the body and every
		// foreign transpiler, which PatchConflictDetector reports - except HAR's body rewrite, which the
		// index now reproduces in its own body resolution.
		[HarmonyPriority(Priority.Low)]
		static bool Prefix(HediffSet __instance, BodyPartHeight height, BodyPartDepth depth,
			BodyPartTagDef tag, BodyPartRecord partParent, ref IEnumerable<BodyPartRecord> __result)
		{
			if (height != BodyPartHeight.Undefined || depth != BodyPartDepth.Undefined || tag != null ||
				partParent != null)
				return true;

			ref var state = ref __instance.MissingPartState();
			if (!MissingPartsIndex.IsUsable(__instance, ref state) || state.MissingCount != 0)
				return true;

			// The body comes from the index, not from the def: a race may swap the body per life stage
			// (HAR) or replace Pawn.RaceProps outright (Muse), and both only rewrite Assembly-CSharp.
			// Vanilla dereferences the same chain without a null check; falling back keeps its exception
			// point and type unchanged.
			var allParts = state.Body?.AllParts;
			if (allParts == null)
				return true;

			__result = allParts;
			return false;
		}
	}
}
