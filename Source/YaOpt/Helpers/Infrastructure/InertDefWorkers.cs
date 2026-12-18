using RimWorld;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Stand-in for an <see cref="IncidentDef"/> whose <c>workerClass</c> is missing or cannot be
	/// instantiated. Never fires, never throws.
	/// </summary>
	/// <remarks>
	/// Kept here rather than next to the patch because the assignment happens inside a load-time
	/// replacement body: a def that cannot construct its worker is rewritten to point at this type, so
	/// later access returns an inert worker instead of throwing inside a tick.
	/// </remarks>
	internal sealed class IncidentWorker_AlwaysSkip : IncidentWorker
	{
		public override float BaseChanceThisGame => 0f;

		public override float ChanceFactorNow(IIncidentTarget target) => 0f;

		protected override bool CanFireNowSub(IncidentParms parms) => true;

		protected override bool TryExecuteWorker(IncidentParms parms) => true;
	}

	/// <summary>
	/// Stand-in for a <see cref="WorkGiverDef"/> whose <c>giverClass</c> is missing or cannot be
	/// instantiated. Skips every pawn.
	/// </summary>
	internal sealed class WorkGiver_AlwaysSkip : WorkGiver
	{
		public override bool ShouldSkip(Pawn pawn, bool forced = false) => true;
	}
}
