using HarmonyLib;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Opens and closes the hediff notification batch around
	/// <see cref="PawnGenerator.GenerateInitialHediffs"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The two generation passes are siblings in <c>PawnGenerator.GeneratePawn</c>:
	/// <c>GenerateGenes</c> runs first, then this method, one call layer up. The two patches open
	/// their own independent batches, so neither window nests inside the other; the batch's
	/// <c>_active</c> reentrancy guard still blocks any accidental nesting, in which case the
	/// second <c>Begin</c> fails and its finalizer flushes nothing.
	/// </para>
	/// <para>
	/// This pass accepts pawns that carry no gene tracker (animals, non-biotech races), so the
	/// batch is opened without the gene prerequisite the gene pass keeps. The intercepted
	/// notifications are still matched to this pawn by identity, so a different pawn's
	/// hediff, work-type or renderer call is never captured.
	/// </para>
	/// <para>
	/// Inside the window, <see cref="GeneNotificationBatch.MarkHediffDirty"/> rebuilds the health
	/// indexes, cached answers, damage factors, capacities and summary health inline. Only the
	/// four wide presentation invalidations - wound-overlay cache, portrait cache, atlas frame set
	/// and meditation-focus availability cache - are deferred to the single final flush. The
	/// deferred work is never read mid-window: the pawn has not been spawned and is not drawn yet,
	/// and the fresh <see cref="Hediff"/> instances created by <c>HediffMaker.MakeHediff</c> /
	/// <c>AddHediff</c> do not need a refreshed graphics cache before the pawn appears. The
	/// finalizer runs on every exit path, including an exception, so the deferred flush and the
	/// <c>_active</c> / <c>_pawn</c> cleanup always happen; the batch state is cleared before the
	/// flush <c>DirtyCache</c> so our own interceptors do not capture it a second time.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOpt.YaOptSettings.OptPawnGenerationIndex"/>
	/// <seealso cref="GeneNotificationBatch"/>
	[HarmonyPatch(typeof(PawnGenerator), "GenerateInitialHediffs")]
	internal static class Verse_PawnGenerator_GenerateInitialHediffs
	{
		static bool Prepare()
		{
			return PawnGenerationIndexCompat.MasterEnabled && PawnGenerationIndexCompat.GeneBatchReady;
		}

		static void Prefix(Pawn pawn, out bool __state)
		{
			__state = PawnGenerationIndexCompat.MasterEnabled
				&& PawnGenerationIndexCompat.GeneBatchReady
				&& GeneNotificationBatch.Begin(pawn, requireGenes: false);
		}

		static void Finalizer(bool __state)
		{
			GeneNotificationBatch.End(__state);
		}
	}
}
