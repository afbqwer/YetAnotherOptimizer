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
	/// count alone decides both methods.
	/// </para>
	/// <para>
	/// <b>One writer.</b> The count is rebuilt by <see cref="MissingPartsIndex.Rebuild"/> from the
	/// <c>HediffSet.DirtyCache</c> postfix only, which runs on the main thread (or on the loading thread,
	/// before any rendering exists). Readers never write: a mismatched stamp means "fall back to the
	/// vanilla scan", never "rebuild here". Workers such as <c>PawnRenderNodeWorker.CanDrawNow</c> reach
	/// <c>PartIsMissing</c> and <c>GetNotMissingParts</c> through <c>ParallelPreDraw</c>, and the previous
	/// implementation rebuilt on that read path, which raced the main thread and walked a live list with
	/// a stale upper bound.
	/// </para>
	/// <para>
	/// <b>The stamp is the list length, not an epoch.</b> A zero stamp is the correct answer for a set
	/// with no hediffs. A saved set is loaded through <c>ExposeData</c>, which calls <c>DirtyCache</c>
	/// after the list is populated, so a loaded set is rebuilt before it is queried. A set that somehow
	/// gains hediffs without <c>DirtyCache</c> mismatches and falls back, at worst paying the vanilla
	/// scan it would have paid anyway.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMissingPartsIndex"/>
	/// <seealso cref="Patches.Verse_HediffSet_GetNotMissingParts"/>
	/// <seealso cref="Patches.Verse_HediffSet_PartIsMissing"/>
	/// <seealso cref="Patches.Verse_HediffSet_DirtyCache"/>
	public static class MissingPartsIndex
	{
		/// <summary>
		/// Per-hediff-set cache state, injected by the Prepatcher. <see cref="Stamp"/> is the hediff
		/// count the cached <see cref="Count"/> was derived from.
		/// </summary>
		public struct State
		{
			public int Count;
			public int Stamp;
		}

		/// <summary>
		/// Rebuilds the cached count. This is the only writer, called from the <c>DirtyCache</c> postfix.
		/// </summary>
		/// <remarks>
		/// <see cref="State.Count"/> is written before <see cref="State.Stamp"/> so a concurrent reader
		/// can only observe a stale count together with the old stamp, which either mismatches the list
		/// length or matches a length for which the count is still the value built from that length.
		/// </remarks>
		public static void Rebuild(HediffSet set)
		{
			var hediffs = set.hediffs;
			var count = 0;
			for (var i = 0; i < hediffs.Count; i++)
			{
				if (hediffs[i] is Hediff_MissingPart)
					count++;
			}

			ref var state = ref set.MissingPartState();
			state.Count = count;
			state.Stamp = hediffs.Count;
		}

		/// <summary>
		/// Reads the cached count without writing anything. Returns false when the entry is stale, in
		/// which case the caller must run the vanilla path.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool TryGetMissingPartCount(HediffSet set, out int count)
		{
			ref var state = ref set.MissingPartState();
			if (state.Stamp != set.hediffs.Count)
			{
				count = 0;
				return false;
			}

			count = state.Count;
			return true;
		}
	}
}
