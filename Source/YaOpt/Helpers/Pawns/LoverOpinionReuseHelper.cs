using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Reuses the opinion already evaluated while selecting the pawn's most-liked love partner, so
	/// the lover thought does not recompute the winner's opinion a second time.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla <c>Thought_OpinionOfMyLover.BaseMoodOffset</c> calls
	/// <c>LovePartnerRelationUtility.ExistingMostLikedLovePartnerRel</c>, which loops the direct
	/// relations and calls <c>OpinionOf</c> for every love-partner candidate, then calls
	/// <c>OpinionOf</c> on the winner a second time. <c>ThoughtWorker_OpinionOfMyLover</c> repeats the
	/// same selection and then recomputes the winner's opinion for its <c>!= 0</c> check. The fast
	/// path keeps the winner's opinion from the selection loop and reuses it for both.
	/// </para>
	/// <para>
	/// The reused value is equivalent to a fresh <c>OpinionOf</c> call: the selection loop and the
	/// reuse read run synchronously on the main thread, with no relation, thought, hediff or
	/// hostility state changing in between. The candidate filter, flesh check and strict
	/// greater-than tie-break mirror <c>ExistingMostLikedLovePartnerRel</c> exactly. Nothing here
	/// caches across ticks, calls, threads or re-entry: the value lives in local variables for the
	/// duration of one method body, so an exception leaves no shared state behind.
	/// </para>
	/// <para>
	/// The fallback methods reproduce the vanilla call chain body-for-body. They run when the option
	/// is off, the load-time replacement did not install, or a foreign patch on the entry methods or
	/// the bypassed selection utility keeps the fast path closed.
	/// </para>
	/// </remarks>
	internal static class LoverOpinionReuseHelper
	{
		/// <summary>
		/// Fast path for <c>Thought_OpinionOfMyLover.BaseMoodOffset</c>: reuse the winner's opinion
		/// from the selection loop instead of calling <c>OpinionOf</c> a second time.
		/// </summary>
		public static float FastBaseMoodOffset(Thought_OpinionOfMyLover thought)
		{
			var pawn = thought.pawn;
			if (TrySelectLover(pawn, out _, out var opinion))
				return ApplyMoodOffset(opinion);

			// No candidate: vanilla would dereference the null relation and throw the same way the
			// fallback below does; keep that behavior instead of inventing a silent zero.
			return VanillaBaseMoodOffset(thought);
		}

		/// <summary>
		/// Body-for-body <c>Thought_OpinionOfMyLover.BaseMoodOffset</c> fallback.
		/// </summary>
		public static float VanillaBaseMoodOffset(Thought_OpinionOfMyLover thought)
		{
			var pawn = thought.pawn;
			var rel = LovePartnerRelationUtility.ExistingMostLikedLovePartnerRel(pawn, allowDead: false);
			var opinion = pawn.relations.OpinionOf(rel.otherPawn);
			return ApplyMoodOffset(opinion);
		}

		/// <summary>
		/// Fast path for <c>ThoughtWorker_OpinionOfMyLover.CurrentStateInternal</c>: reuse the winner's
		/// opinion from the selection loop for the final <c>!= 0</c> check.
		/// </summary>
		public static ThoughtState FastCurrentStateInternal(ThoughtWorker_OpinionOfMyLover worker, Pawn p)
		{
			if (!TrySelectLover(p, out var rel, out var opinion))
				return false;

			var other = rel.otherPawn;
			if (!other.IsColonist || other.IsWorldPawn() || !other.relations.everSeenByPlayer)
				return false;

			return opinion != 0;
		}

		/// <summary>
		/// Body-for-body <c>ThoughtWorker_OpinionOfMyLover.CurrentStateInternal</c> fallback.
		/// </summary>
		public static ThoughtState VanillaCurrentStateInternal(ThoughtWorker_OpinionOfMyLover worker, Pawn p)
		{
			var rel = LovePartnerRelationUtility.ExistingMostLikedLovePartnerRel(p, allowDead: false);
			if (rel == null)
				return false;
			if (!rel.otherPawn.IsColonist || rel.otherPawn.IsWorldPawn() ||
				!rel.otherPawn.relations.everSeenByPlayer)
			{
				return false;
			}
			return p.relations.OpinionOf(rel.otherPawn) != 0;
		}

		/// <summary>
		/// Replicates <c>ExistingMostLikedLovePartnerRel(p, allowDead: false)</c>, returning both the
		/// winning relation and its opinion so the caller can reuse that opinion.
		/// </summary>
		/// <remarks>
		/// The filter and comparison order are copied from the vanilla utility: non-flesh pawns have
		/// no partner; only lover/fiance/spouse relations on living pawns count; the first candidate
		/// reaching the strict maximum wins ties. <see cref="LovePartnerRelationUtility.IsLovePartnerRelation"/>
		/// and <c>Pawn_RelationsTracker.OpinionOf</c> are still invoked as vanilla calls, so a mod
		/// prefix, postfix or transpiler on either keeps wrapping the fast path.
		/// </remarks>
		private static bool TrySelectLover(Pawn p, out DirectPawnRelation bestRel, out int bestOpinion)
		{
			bestRel = null;
			bestOpinion = 0;
			if (!p.RaceProps.IsFlesh)
				return false;

			var relations = p.relations.DirectRelations;
			DirectPawnRelation currentBest = null;
			var currentOpinion = int.MinValue;
			for (var i = 0; i < relations.Count; i++)
			{
				var rel = relations[i];
				if (rel.otherPawn.Dead || !LovePartnerRelationUtility.IsLovePartnerRelation(rel.def))
					continue;

				var opinion = p.relations.OpinionOf(rel.otherPawn);
				if (currentBest == null || opinion > currentOpinion)
				{
					currentBest = rel;
					currentOpinion = opinion;
				}
			}

			bestRel = currentBest;
			bestOpinion = currentOpinion;
			return currentBest != null;
		}

		/// <summary>
		/// The vanilla mood-offset formula applied to a reused opinion: scale by 0.1, then clamp to at
		/// least -1 when negative or at least +1 when positive.
		/// </summary>
		private static float ApplyMoodOffset(int opinion)
		{
			var num = 0.1f * opinion;
			if (num < 0f)
				return Mathf.Min(num, -1f);
			return Mathf.Max(num, 1f);
		}
	}
}
