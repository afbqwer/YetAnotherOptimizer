using Prepatcher;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using YaOpt.Helpers;

namespace YaOpt.Prepatch
{
	/// <summary>
	/// Injected per-instance cache fields for vanilla types.
	/// </summary>
	/// <remarks>
	/// The built-in PrepatcherCompat runs injection before mod constructors, so the fields exist
	/// for every instance created afterwards. Accessors are rewritten into direct field access.
	/// </remarks>
	public static class PrepatcherFields
	{
		[PrepatcherField]
		[ValueInitializer(nameof(CreateListerState))]
		public static extern ref ListerBuildingsCache.State Lister(this ListerBuildings target);

		[PrepatcherField]
		[ValueInitializer(nameof(CreateImmunityState))]
		public static extern ref ImmunityCache.State Immunity(this ImmunityHandler target);

		[PrepatcherField]
		[ValueInitializer(nameof(CreateRefuelState))]
		public static extern ref RefuelWorkCandidates.State RefuelCandidates(this Map target);

		/// <summary>
		/// Packed invisibility state. Zero means "no invisibility comp", which is also the correct
		/// answer before the first publish, so a plain default is enough and no initializer is
		/// needed. See <see cref="YaOpt.Helpers.PawnInvisibilityCache"/> for the bit layout.
		/// </summary>
		[PrepatcherField]
		public static extern ref long Invisibility(this Pawn target);

		[PrepatcherField]
		public static extern ref bool ShamblerState(this Pawn target);

		/// <summary>
		/// Cached sleep-related hediff answers. Zero means "unknown", which is the correct answer for
		/// a hediff set that has not been queried yet, so no initializer is needed. See
		/// <see cref="SleepWakeCache"/>.
		/// </summary>
		[PrepatcherField]
		public static extern ref SleepWakeCache.State SleepWakeState(this HediffSet target);

		/// <summary>
		/// Cached missing-part count and the hediff count it was derived from. A zero stamp is correct
		/// for a hediff set that has no hediffs yet, so no initializer is needed. See
		/// <see cref="MissingPartsIndex"/>.
		/// </summary>
		[PrepatcherField]
		public static extern ref MissingPartsIndex.State MissingPartState(this HediffSet target);

		/// <summary>
		/// One-based index of the part inside its body's <c>AllParts</c> list; zero means "not numbered".
		/// Zero is the correct default, so no initializer is needed. See <see cref="MissingPartsIndex"/>.
		/// </summary>
		[PrepatcherField]
		public static extern ref int PartIndex(this BodyPartRecord target);

		/// <summary>
		/// Precomputed stage thresholds for <see cref="StageSeverity"/>. A zero value means "not built",
		/// which is the correct state before the post-load prewarm runs, so no initializer is needed.
		/// </summary>
		[PrepatcherField]
		public static extern ref StageSeverity.Table StageSeverityTable(this HediffDef target);

		/// <summary>
		/// Per-driver bookkeeping for <see cref="ToilRecursionGuard"/>. All fields are counters for
		/// the current tick, so a zero default is correct and no initializer is needed.
		/// </summary>
		[PrepatcherField]
		public static extern ref ToilRecursionGuard.State ToilGuard(this JobDriver target);

		/// <summary>
		/// Per-driver condition sampling state for <see cref="DriverConditionCadence"/>. A zero value
		/// means "due and unclassified", which is correct for a driver that has not ticked yet, so no
		/// initializer is needed.
		/// </summary>
		[PrepatcherField]
		public static extern ref DriverConditionCadence.State DriverCondCadence(this JobDriver target);

		/// <summary>
		/// Cached rest effectiveness for <see cref="BedRestStatCache"/>. A zero
		/// <c>ValidUntilTick</c> means "never computed", which is always older than the current tick,
		/// so no initializer is needed.
		/// </summary>
		[PrepatcherField]
		public static extern ref BedRestStatCache.State BedRestStat(this Building_Bed target);

		/// <summary>
		/// Draw parameters used by the parallel material preparation, so the draw phase can tell
		/// whether this node's block was filled for the current request.
		/// </summary>
		[PrepatcherField]
		public static extern ref MaterialPrepareState PreparedMaterial(this PawnRenderNode target);

		/// <summary>
		/// Cached draw inputs for dead-pawn render preparation reuse.
		/// </summary>
		[PrepatcherField]
		public static extern ref CorpseRenderState CorpseRender(this PawnRenderTree target);

		/// <summary>
		/// Cached tick phase for a thing: the hash offset its ID produces, and the normal-ticker countdown.
		/// A zero hash means "not computed yet" and a zero countdown means "not seeded", which are both the
		/// correct state for a thing that has not been given an ID or has not ticked yet. See
		/// <see cref="YaOpt.Helpers.ThingPhaseCache"/> for the invalidation rules.
		/// </summary>
		[PrepatcherField]
		public static extern ref ThingPhaseCache.State PhaseCache(this Thing target);

		/// <summary>
		/// Comp tick plan stamp. A zero value means "no plan yet", which is also the correct answer for a
		/// thing that has not ticked since it was created, so no initializer is needed. See
		/// <see cref="YaOpt.Helpers.ThingCompTickCache"/> for why the list reference and version are enough.
		/// </summary>
		[PrepatcherField]
		public static extern ref ThingCompTickCache.Stamp CompTickCache(this ThingWithComps target);

		/// <summary>
		/// Hediff comp post-tick plan stamp. A zero value means "no plan yet", which is also the correct
		/// answer for a hediff that has not ticked since it was created, so no initializer is needed. See
		/// <see cref="YaOpt.Helpers.HediffCompTickCache"/> for why the list reference and version are enough.
		/// </summary>
		[PrepatcherField]
		public static extern ref HediffCompTickCache.Stamp HediffCompTick(this HediffWithComps target);

		/// <summary>
		/// Per-pawn in-place hediff snapshot for the health-tracker fast path. A zero stamp means "no
		/// snapshot yet", which is also the correct answer before the first tick. See
		/// <see cref="YaOpt.Helpers.HediffTickFastPath"/>.
		/// </summary>
		[PrepatcherField]
		public static extern ref HediffTickSnapshot HediffTickSnapshot(
			this Pawn_HealthTracker target);

		/// <summary>
		/// Verb tick audit stamp. A zero value means "not audited yet", which is also the correct answer
		/// for a tracker that has not ticked since it was created, so no initializer is needed. See
		/// <see cref="YaOpt.Helpers.VerbTrackSkip"/> for why the list reference and version are enough.
		/// </summary>
		[PrepatcherField]
		public static extern ref VerbTrackSkip.Plan VerbPlan(this VerbTracker target);

		/// <summary>
		/// Gene tick plan stamp. A zero value means "no plan yet", which is also the correct answer for a
		/// tracker that has not ticked since it was created, so no initializer is needed. See
		/// <see cref="YaOpt.Helpers.GeneTickSkip"/> for why the list references and versions are enough.
		/// </summary>
		[PrepatcherField]
		public static extern ref GeneTickSkip.Stamp GeneTick(this Pawn_GeneTracker target);

		/// <summary>
		/// Per-ideo tickable-precept list. A zero stamp means "no list yet", which is also correct for an
		/// ideoligion that has not ticked since it was created, so no initializer is needed. See
		/// <see cref="YaOpt.Helpers.PreceptTickCache"/> for why the list reference and version are enough.
		/// </summary>
		[PrepatcherField]
		public static extern ref PreceptTickCache.Stamp PreceptTick(this Ideo target);

		/// <summary>
		/// Per-ritual trigger classification used by the no-op ritual tick skip. A zero plan means "not
		/// built yet", which is always rebuilt before the first decision. See
		/// <see cref="YaOpt.Helpers.PreceptTickCache"/> for the invalidation rules.
		/// </summary>
		[PrepatcherField]
		public static extern ref PreceptTickCache.RitualPlan PreceptRitualPlan(this Precept_Ritual target);

		/// <summary>
		/// Per-world-object comp tick plan. A zero stamp means "no plan yet", which is always rebuilt
		/// before the walk. See <see cref="YaOpt.Helpers.WorldObjectCompTickCache"/>.
		/// </summary>
		[PrepatcherField]
		public static extern ref WorldObjectCompTickCache.Stamp WorldObjectCompTick(
			this WorldObject target);

		/// <summary>
		/// Maintained freshness hint for a map's region grid. Zero means "not known to be clean",
		/// which is the correct answer for a grid that was never published, so no value initializer is
		/// needed. See <see cref="RegionQueryFast"/> for the write set and the invariants.
		/// </summary>
		[PrepatcherField]
		public static extern ref RegionCleanState RegionState(this RegionGrid target);

		public static ListerBuildingsCache.State CreateListerState()
		{
			return new ListerBuildingsCache.State();
		}

		public static ImmunityCache.State CreateImmunityState()
		{
			return new ImmunityCache.State();
		}

		public static RefuelWorkCandidates.State CreateRefuelState()
		{
			return new RefuelWorkCandidates.State();
		}
	}
}