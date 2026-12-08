using System.Runtime.CompilerServices;
using RimWorld;
using Verse;
using YaOpt.Prepatch;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Keeps a per-<see cref="HediffSet"/> count of <see cref="Hediff_MissingPart"/> hediffs so the two
	/// hottest body-part queries become one comparison instead of a scan.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>GetNotMissingParts</c> walks all 64 body parts and calls <c>PartIsMissing</c> for every one of
	/// them, and <c>PartIsMissing</c> scans the whole hediff list. One unfiltered call therefore costs
	/// 64 × <c>hediffs.Count</c> iterations, and the melee verb list does two of those per verb per
	/// attack.
	/// </para>
	/// <para>
	/// With no missing part the unfiltered answer is exactly <c>pawn.def.race.body.AllParts</c>, so the
	/// count alone decides both methods. The count is only re-derived when the hediff list length
	/// changes or <c>HediffSet.DirtyCache</c> invalidates it, which is the same coverage vanilla's own
	/// <c>cachedHasHead</c>/<c>cachedMissingPartsCommonAncestors</c> rely on.
	/// </para>
	/// <para>
	/// State is injected into <see cref="HediffSet"/> by the Prepatcher, so the read is a plain field
	/// load on a path that runs thousands of times per second. A zero stamp is correct for a set with
	/// no hediffs yet, so no initializer is needed.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMissingPartsIndex"/>
	/// <seealso cref="Patches.Verse_HediffSet_GetNotMissingParts"/>
	/// <seealso cref="Patches.Verse_HediffSet_PartIsMissing"/>
	/// <seealso cref="Patches.Verse_HediffSet_DirtyCache"/>
	public static class MissingPartsIndex
	{
		private const int Unknown = -1;

		/// <summary>
		/// Per-hediff-set cache state, injected by the Prepatcher. <see cref="Stamp"/> is the hediff
		/// count the cached <see cref="Count"/> was derived from, or <see cref="Unknown"/> after an
		/// invalidation.
		/// </summary>
		public struct State
		{
			public int Count;
			public int Stamp;
		}

		/// <summary>
		/// Brings the cached count up to date with the current hediff list.
		/// </summary>
		/// <remarks>
		/// The stamp is written last so a partially updated entry can only ever look stale.
		/// </remarks>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static void Refresh(HediffSet set)
		{
			var hediffs = set.hediffs;
			ref var state = ref set.MissingPartState();
			if (state.Stamp == hediffs.Count)
				return;

			var count = 0;
			for (var i = 0; i < hediffs.Count; i++)
			{
				if (hediffs[i] is Hediff_MissingPart)
					count++;
			}

			state.Count = count;
			state.Stamp = hediffs.Count;
		}

		/// <summary>
		/// True when at least one body part is missing, which is the only case the vanilla scans can
		/// answer differently from "every part is present".
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool HasMissingPart(HediffSet set)
		{
			Refresh(set);
			return set.MissingPartState().Count != 0;
		}

		/// <summary>
		/// Marks the cached count stale. Called from <c>HediffSet.DirtyCache</c>, which every hediff add,
		/// remove and stage change funnels through.
		/// </summary>
		public static void Invalidate(HediffSet set)
		{
			set.MissingPartState().Stamp = Unknown;
		}
	}
}
