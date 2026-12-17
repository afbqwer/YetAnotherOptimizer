#if YAOPT_NEED_PROBE
// Diagnostic probe: "where does a pawn's need tick go, and is the 150-tick gate behaving?"
// Compiled only when the YAOPT_NEED_PROBE symbol is set:
//
//   dotnet build Source/YaOpt.sln -c Release -p:YaOptNeedProbe=true
//
// A normal build leaves this file empty; keep the probe out of shipped assemblies. It is the
// measurement counterpart of .analysis/1.7-NEEDS-TICK-CHAIN-ANALYSIS-2026-12-10.md.
//
// What is measured, and why it is split this way:
//
//   Pawn.TickInterval calls needs.NeedsTrackerTickInterval(delta) on every interval tick, and that
//   method is the only producer of NeedInterval in the game: it evaluates one hash gate and then
//   loops the need list. The probe therefore has three top-level anchors, matching those three
//   levels of the chain, plus a fourth nested layer that splits the three vanilla big needs:
//
//     1. NeedsTrackerTickInterval  prefix/postfix -> the interval span, the delta, the need count.
//        This is the right denominator for "what does one 150-tick need pass cost".
//     2. every declared NeedNeedInterval override  -> the body, attributed to its NeedDef.
//        Patching declarations instead of the abstract slot covers Need_Seeker subclasses
//        (RoomSize, Comfort, Outdoors, Indoors) and modded needs without a per-type table.
//     3. TickManager.DoSingleTick  -> the 600-tick window and the frame denominator, the same
//        window the AI, precept and tick-list probes use.
//     4. sub-stage patches inside Food, Rest and Mood -> the body split into its callees, the
//        STAGES section. A stage frame is only armed while the outer NeedInterval call belongs to
//        the matching owner kind (and only vanilla Need_Food / Need_Rest / Need_Mood), so a helper
//        called by UI, think tree or another need is not charged to a need body. Rows are inclusive
//        and nested: indentation shows the known containment, and only top-level rows (Parent None)
//        are summed against the def body to print "other". A row is not a flame graph for helpers
//        that are reached from more than one place (see the notes on MaxLevel and UpdateAllMoodThoughts).
//
//   The two spans are reported together so the closure is visible: interval span vs the sum of the
//   need bodies inside it. Whatever is left is the gate, the loop, the IsFrozen pre-read (see
//   below) and the probe's own bookkeeping. A closure that does not add up is a broken
//   measurement, not a hidden cost, and is printed rather than folded into a need.
//
// The gate identity this probe exists to confirm:
//
//   gated intervals / interval calls == mean delta / 150
//
//   Over one window every pawn contributes exactly 600 ticks of delta, and (if the gate works)
//   exactly four gated intervals. Those two facts make the ratio above an identity for any mix of
//   camera rates, so the dump prints the observed ratio next to the predicted one. A mismatch
//   means someone changed UpdateRateTicks, replaced the tracker, or a mod calls it off-cadence.
//   Reading the delta histogram next to it tells which of the three it is: the vanilla cadence
//   only ever produces delta <= 15 and a 1/150 gated fraction.
//
// Why IsFrozen is evaluated by the probe itself:
//
//   "How much of the need cost is paid while frozen" is the question behind every proposal to
//   skip needs for sleeping, downed or off-map pawns, and it cannot be answered from the tick
//   counters: a frozen need still enters its NeedInterval, it just exits early. The prefix reads
//   need.IsFrozen before it takes the start stamp, so the read itself is outside the measured
//   span (it lands in UNACCOUNTED) and every body is attributed to frozen or live.
//   IsFrozen is a pure query in vanilla and in every override audited on 1.7, so reading it does
//   not change behaviour; it does roughly double the frozen-path checks while the probe is on.
//
// Accounting rules:
//
//   - Elapsed time is Stopwatch ticks, converted to ms only in the dump. The hot path is two
//     timestamp reads, one bool read and one array index; no dictionary, closure or allocation.
//   - Rows are indexed by NeedDef.index, the same stable database index the precept and tick-list
//     probes use for their def tables. The array is grown on demand and never shrinks; Def and
//     Name survive Reset so a new window does not re-resolve them.
//   - A nested NeedInterval frame (Need_Mood calls base Need_Seeker.NeedInterval) is counted but
//     not attributed: only the outermost frame owns its row, otherwise the inner seeker body would
//     be charged to the same def twice. The nested count is printed so the closure stays readable.
//   - A NeedInterval that runs outside any interval span is charged to STRAY instead of being
//     silently mixed in. Vanilla has no such caller, so the expected value is zero; a non-zero
//     row names a mod that drives needs on its own schedule.
//
// Known limits, so the output is not over-read:
//
//   - Body time is inclusive. Need_Mood's row contains its seeker body, its thought rebuild, its
//     memory decay and one in five observer walks. Divide by calls for a per-pass shape, not for
//     a per-subsystem cost; the subsystems are separated by their own probes and options.
//   - The frame percentage uses the whole DoSingleTick call as denominator, so it is a share of
//     the simulation, not of the need path.
//   - Need.IsFrozen is read once per need call, before the stamp. A need whose IsFrozen has side
//     effects (none in vanilla) would be measured wrong and would also be broken in vanilla.
//   - The gate ratio is exact only for a window in which every pawn was alive and ticking for all
//     600 ticks. Pawns that spawn or die mid-window perturb it by up to one pawn's worth of
//     calls, which is why the dump allows a 20% band before printing MISMATCH.
//   - The probes' intervals are 150 ticks and the window is 600, so a single window holds about
//     four passes per pawn. That is enough to rank defs, not enough to trust a single max.
//   - STAGES rows are inclusive and only armed while the matching vanilla need body is on the
//     stack. Nested rows overlap their parent; only rows with Parent None partition the body.
//     MaxLevel (Food) is evaluated before FoodFallPerTickAssumingCategory (the CurCategory
//     argument), by the CurLevel clamp and by Starving, so its top-level row is disjoint from
//     "fall" and covers all of those MaxNutrition stat queries together. UpdateAllMoodThoughts
//     is reached both from TotalMoodOffset (when thoughtsDirty) and from the situational interval:
//     the dirty refresh is its own row under appendSituational, and the scheduled row stays under
//     situational. Its children split existing cached-thought recalculation from TryCreateThought
//     creation (and the nested CanGetThought / ThoughtWorker.CurrentState / RecalculateState calls
//     inside creation); when GPP's GppMoodDefIndex17 owns the body, the GPP MOOD counter row is the
//     authoritative split between its fast body and its periodic original-body verification call.
//     TotalMoodOffset's children split GetAllMoodThoughts + situational append, plus whichever
//     grouping path ran: vanilla distinctGroups/groupOffset or the YaOpt helper's offsets,
//     grouping, membership and optional post-hook replay. The MOOD OFFSET sections record
//     probe-build per-call timing in the helper's MoodOffset loop, keyed by ThoughtDef and
//     Thought subtype, and print the slowest single calls; that timestamp pair adds a small
//     overhead to helperOffsets. The sub-stage patches add prefix/postfix overhead to every armed
//     call, so a heavily split row reads slightly higher than the same body with the probe off;
//     compare stages against each other, not against vanilla.
//   - StatExtension.GetStatValue is a very hot global helper; in a probe build its prefix runs on
//     every stat query and exits unless the active need kind is Rest and the stat is one of the two
//     Rest factors. This overhead lands in the simulation frame, not in a need row.
//   - If a need body throws, Harmony skips postfixes, so the owner kind can stay latched for the
//     rest of that tick. EnterTick, EnterInterval, LeaveInterval and Reset all clear it, so the
//     damage is bounded to the failed tick; the same exception already corrupts the closure row.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using RimWorld;
using Verse;
using YaOpt.Settings;

namespace YaOpt.Helpers
{
	internal static class NeedTickProbe
	{
		/// <summary>Ticks per dump window, matching the AI, precept and tick-list probes.</summary>
		public const int WindowTicks = 600;

		private const int MaxRows = 20;

		/// <summary>humanlike, animal, mechanoid, other — the split that changes the cadence.</summary>
		private const int CategoryCount = 4;

		/// <summary>Bucket 0..15 are the possible deltas; 16 collects anything larger.</summary>
		private const int DeltaBuckets = 17;

		/// <summary>Which vanilla need owns the active outer NeedInterval body.</summary>
		internal enum NeedKind
		{
			Other = 0,
			Food = 1,
			Rest = 2,
			Mood = 3,
		}

		/// <summary>Fixed sub-stage rows for Food, Rest and Mood. Never reorder without updating StageInfos.</summary>
		internal enum NeedStage
		{
			None = -1,
			// Food
			FoodFall = 0,
			FoodMaxLevel,
			FoodMalnutrition,
			FoodIsFrozen,
			// Rest
			RestIsFrozen,
			RestGainStat,
			RestFallRate,
			RestFallStat,
			RestCanSleep,
			RestMtb,
			// Mood
			MoodSeeker,
			MoodIsFrozen,
			MoodInstantLevel,
			MoodTotalOffset,
			MoodCollect,
			MoodAppendSituational,
			MoodUpdateAllDirty,
			MoodDistinctGroups,
			MoodGroupOffset,
			MoodHelperOffsets,
			MoodHelperGrouping,
			MoodHelperMembership,
			MoodHelperPostHook,
			MoodRecentMemory,
			MoodThoughts,
			MoodSituational,
			MoodUpdateAll,
			MoodUpdateRecalc,
			MoodUpdateCreate,
			MoodUpdateCreateCanGet,
			MoodUpdateCreateState,
			MoodUpdateCreateRecalc,
			MoodRemoveExpiredThoughts,
			MoodMemories,
			MoodMemoryTick,
			MoodRemoveExpiredMemories,
			MoodObserver,
			MoodObserveScan,
			Count
		}

		private static readonly double PerMs = Stopwatch.Frequency / 1000.0;
		private static readonly double PerUs = Stopwatch.Frequency / 1000000.0;

		/// <summary>One NeedsTrackerTickInterval frame. Owned by the outermost call only.</summary>
		internal struct IntervalState
		{
			internal long StartedAt;
			internal bool Owned;
		}

		/// <summary>One NeedInterval call. Owned by the outermost call only.</summary>
		internal struct NeedCallState
		{
			internal long StartedAt;
			internal bool Owned;
			internal bool Frozen;
		}

		/// <summary>One armed sub-stage frame. Inactive frames cost one bool check in the postfix.</summary>
		internal struct StageState
		{
			internal long StartedAt;
			internal bool Active;
			internal byte Context;
		}

		/// <summary>Effective IsFrozen getter frame; depth-guarded because overrides call base.</summary>
		internal struct FrozenState
		{
			internal long StartedAt;
			internal bool Active;
			internal bool Tracked;
			internal NeedKind Kind;
		}

		private struct StageRow
		{
			internal long Ticks;
			internal long Calls;
			internal long Max;
		}

		private struct MoodOffsetRow
		{
			internal ThoughtDef Def;
			internal string Name;
			internal string TypeName;
			internal long Ticks;
			internal long Calls;
			internal long Max;
		}

		private struct SlowMoodOffset
		{
			internal long Ticks;
			internal ThoughtDef Def;
			internal string TypeName;
		}

		private struct StageInfo
		{
			internal string Name;
			internal NeedKind Owner;
			internal NeedStage Parent;
			internal int Indent;
		}

		private struct DefRow
		{
			internal NeedDef Def;
			internal string Name;
			internal NeedKind Kind;
			internal long Ticks;
			internal long Calls;
			internal long Max;
			internal long FrozenTicks;
			internal long FrozenCalls;
		}

		private struct CategoryRow
		{
			internal string Name;
			internal long Intervals;
			internal long Gated;
			internal long NeedCalls;
			internal long IntervalTicks;
			internal long NeedTicks;
			internal long MaxInterval;
		}

		private static DefRow[] _rows;
		private static CategoryRow[] _categories;
		private static int[] _deltaHistogram;
		private static StageRow[] _stages;
		private static StageInfo[] _stageInfos;
		private static MoodOffsetRow[] _moodOffsetRows;

		private const int MaxSlowMoodOffsets = 5;
		private static readonly SlowMoodOffset[] _slowMoodOffsets =
			new SlowMoodOffset[MaxSlowMoodOffsets];
		private static long _moodOffsetCalls;
		private static long _moodOffsetTicks;
		private static long _moodOffsetMax;
		private static long _moodOffsetNoDefCalls;
		private static long _moodOffsetNoDefTicks;

		private static bool _gppLookupDone;
		private static Type _gppMoodType;
		private static long[] _gppPrev;
		private static readonly string[] GppMoodFields =
		{
			"Calls", "Ours", "OrigSamples", "OrigTicks", "OurTimed", "OurTicks",
			"DefsSum", "CachedSum", "Created", "LinearCalls", "CheckSamples",
			"CheckMismatch", "PassedForeign"
		};

		// Window.
		private static int _windowTicks;
		private static long _frameTicks;

		// Interval totals, the denominators every row is read against.
		private static long _intervalTicks;
		private static long _intervalCalls;
		private static long _gatedIntervals;
		private static long _needCalls;
		private static long _needTicksInside;
		private static long _deltaSum;
		private static int _negativeDeltas;
		private static long _nestedIntervals;
		private static long _nestedNeedCalls;
		private static long _strayCalls;
		private static long _strayTicks;
		private static long _unkeyedCalls;
		private static long _unkeyedTicks;

		// Current interval frame.
		private static int _intervalDepth;
		private static bool _intervalOpen;
		private static int _intervalNeedCalls;
		private static int _activeCategory;
		private static ThingDef _activePawnDef;

		// Current need frame.
		private static int _needDepth;
		private static NeedKind _needKind;
		private static int _frozenDepth;
		private static bool _suppressFrozen;
		private static int _updateAllDepth;
		private static int _tryCreateDepth;
		private static int _appendSituationalDepth;

		// Per-tick and per-window worst cases.
		private static long _tickIntervalTicks;
		private static long _worstTick;
		private static int _worstTickAt;
		private static long _worstInterval;
		private static int _worstIntervalAt;
		private static ThingDef _worstIntervalPawnDef;
		private static int _worstIntervalCategory;
		private static int _worstIntervalNeedCalls;
		private static long _worstCall;
		private static NeedDef _worstCallDef;
		private static long _worstFrozenCall;
		private static NeedDef _worstFrozenCallDef;

		private static DefRow[] Rows()
		{
			var rows = _rows;
			if (rows != null)
				return rows;
			rows = new DefRow[64];
			_rows = rows;
			return rows;
		}

		private static DefRow[] GrowRows(int index)
		{
			var rows = _rows;
			var size = rows == null ? 64 : rows.Length;
			size = Math.Max(Math.Max(index + 1, size * 2), 64);
			Array.Resize(ref rows, size);
			_rows = rows;
			return rows;
		}

		private static CategoryRow[] Categories()
		{
			var rows = _categories;
			if (rows != null)
				return rows;
			rows = new CategoryRow[CategoryCount];
			rows[0].Name = "humanlike";
			rows[1].Name = "animal";
			rows[2].Name = "mechanoid";
			rows[3].Name = "other";
			_categories = rows;
			return rows;
		}

		private static int[] DeltaHistogram()
		{
			var histogram = _deltaHistogram;
			if (histogram != null)
				return histogram;
			histogram = new int[DeltaBuckets];
			_deltaHistogram = histogram;
			return histogram;
		}

		private static StageRow[] Stages()
		{
			var stages = _stages;
			if (stages != null)
				return stages;
			stages = new StageRow[(int)NeedStage.Count];
			_stages = stages;
			return stages;
		}

		private static MoodOffsetRow[] MoodOffsetRows()
		{
			var rows = _moodOffsetRows;
			if (rows != null)
				return rows;
			rows = new MoodOffsetRow[64];
			_moodOffsetRows = rows;
			return rows;
		}

		private static MoodOffsetRow[] GrowMoodOffsetRows(int index)
		{
			var rows = _moodOffsetRows;
			var size = rows == null ? 64 : rows.Length;
			size = Math.Max(Math.Max(index + 1, size * 2), 64);
			Array.Resize(ref rows, size);
			_moodOffsetRows = rows;
			return rows;
		}

		private static StageInfo[] StageInfos()
		{
			var infos = _stageInfos;
			if (infos != null)
				return infos;
			infos = new StageInfo[(int)NeedStage.Count];
			infos[(int)NeedStage.FoodFall] = Info("fall", NeedKind.Food, NeedStage.None, 1);
			infos[(int)NeedStage.FoodMaxLevel] = Info("maxLevel", NeedKind.Food, NeedStage.None, 1);
			infos[(int)NeedStage.FoodMalnutrition] = Info("malnutrition", NeedKind.Food, NeedStage.None, 1);
			infos[(int)NeedStage.FoodIsFrozen] = Info("isFrozen", NeedKind.Food, NeedStage.None, 1);

			infos[(int)NeedStage.RestIsFrozen] = Info("isFrozen", NeedKind.Rest, NeedStage.None, 1);
			infos[(int)NeedStage.RestGainStat] = Info("gainStat", NeedKind.Rest, NeedStage.None, 1);
			infos[(int)NeedStage.RestFallRate] = Info("fallRate", NeedKind.Rest, NeedStage.None, 1);
			infos[(int)NeedStage.RestFallStat] = Info("fallStat", NeedKind.Rest, NeedStage.None, 1);
			infos[(int)NeedStage.RestCanSleep] = Info("canSleep", NeedKind.Rest, NeedStage.None, 1);
			infos[(int)NeedStage.RestMtb] = Info("mtb", NeedKind.Rest, NeedStage.None, 1);

			infos[(int)NeedStage.MoodSeeker] = Info("seeker", NeedKind.Mood, NeedStage.None, 1);
			infos[(int)NeedStage.MoodIsFrozen] = Info("isFrozen", NeedKind.Mood, NeedStage.MoodSeeker, 2);
			infos[(int)NeedStage.MoodInstantLevel] = Info("instantLevel", NeedKind.Mood, NeedStage.MoodSeeker, 2);
			infos[(int)NeedStage.MoodTotalOffset] = Info("totalMoodOffset", NeedKind.Mood, NeedStage.MoodInstantLevel, 3);
			infos[(int)NeedStage.MoodCollect] = Info("collect", NeedKind.Mood, NeedStage.MoodTotalOffset, 4);
			infos[(int)NeedStage.MoodAppendSituational] = Info("appendSituational", NeedKind.Mood, NeedStage.MoodCollect, 5);
			infos[(int)NeedStage.MoodDistinctGroups] = Info("distinctGroups", NeedKind.Mood, NeedStage.MoodTotalOffset, 4);
			infos[(int)NeedStage.MoodGroupOffset] = Info("groupOffset", NeedKind.Mood, NeedStage.MoodTotalOffset, 4);
			infos[(int)NeedStage.MoodHelperOffsets] = Info("helperOffsets", NeedKind.Mood, NeedStage.MoodTotalOffset, 4);
			infos[(int)NeedStage.MoodHelperGrouping] = Info("helperGrouping", NeedKind.Mood, NeedStage.MoodTotalOffset, 4);
			infos[(int)NeedStage.MoodHelperMembership] = Info("helperMembership", NeedKind.Mood, NeedStage.MoodTotalOffset, 4);
			infos[(int)NeedStage.MoodHelperPostHook] = Info("helperPostHook", NeedKind.Mood, NeedStage.MoodTotalOffset, 4);
			infos[(int)NeedStage.MoodRecentMemory] = Info("recentMemory", NeedKind.Mood, NeedStage.None, 1);
			infos[(int)NeedStage.MoodThoughts] = Info("thoughts", NeedKind.Mood, NeedStage.None, 1);
			infos[(int)NeedStage.MoodSituational] = Info("situational", NeedKind.Mood, NeedStage.MoodThoughts, 2);
			infos[(int)NeedStage.MoodUpdateAll] = Info("updateAll", NeedKind.Mood, NeedStage.MoodSituational, 3);
			infos[(int)NeedStage.MoodUpdateAllDirty] = Info("updateAllDirty", NeedKind.Mood, NeedStage.MoodAppendSituational, 6);
			infos[(int)NeedStage.MoodUpdateRecalc] = Info("recalc", NeedKind.Mood, NeedStage.MoodUpdateAll, 4);
			infos[(int)NeedStage.MoodUpdateCreate] = Info("create", NeedKind.Mood, NeedStage.MoodUpdateAll, 4);
			infos[(int)NeedStage.MoodUpdateCreateCanGet] = Info("createCanGet", NeedKind.Mood, NeedStage.MoodUpdateCreate, 5);
			infos[(int)NeedStage.MoodUpdateCreateState] = Info("createState", NeedKind.Mood, NeedStage.MoodUpdateCreate, 5);
			infos[(int)NeedStage.MoodUpdateCreateRecalc] = Info("createRecalc", NeedKind.Mood, NeedStage.MoodUpdateCreate, 5);
			infos[(int)NeedStage.MoodRemoveExpiredThoughts] = Info("removeExpired", NeedKind.Mood, NeedStage.MoodSituational, 3);
			infos[(int)NeedStage.MoodMemories] = Info("memories", NeedKind.Mood, NeedStage.MoodThoughts, 2);
			infos[(int)NeedStage.MoodMemoryTick] = Info("memoryTick", NeedKind.Mood, NeedStage.MoodMemories, 3);
			infos[(int)NeedStage.MoodRemoveExpiredMemories] = Info("removeExpiredMemories", NeedKind.Mood, NeedStage.MoodMemories, 3);
			infos[(int)NeedStage.MoodObserver] = Info("observer", NeedKind.Mood, NeedStage.None, 1);
			infos[(int)NeedStage.MoodObserveScan] = Info("observeScan", NeedKind.Mood, NeedStage.MoodObserver, 2);
			_stageInfos = infos;
			return infos;
		}

		private static StageInfo Info(string name, NeedKind owner, NeedStage parent, int indent)
		{
			return new StageInfo { Name = name, Owner = owner, Parent = parent, Indent = indent };
		}

		/// <summary>Classifies the Need that owns an interval body; only the three vanilla kinds are staged.</summary>
		internal static NeedKind KindOf(Need need)
		{
			if (need is Need_Food)
				return NeedKind.Food;
			if (need is Need_Rest)
				return NeedKind.Rest;
			if (need is Need_Mood)
				return NeedKind.Mood;
			return NeedKind.Other;
		}

		/// <summary>Arms a sub-stage frame only when the active outer need body belongs to expected.</summary>
		internal static void EnterStage(NeedKind expected, out StageState state)
		{
			state = default(StageState);
			if (_needKind != expected)
				return;
			state.Active = true;
			state.StartedAt = Stopwatch.GetTimestamp();
		}

		/// <summary>Records one armed sub-stage frame; unarmed frames return immediately.</summary>
		internal static void LeaveStage(StageState state, NeedStage stage)
		{
			if (!state.Active)
				return;
			var elapsed = Stopwatch.GetTimestamp() - state.StartedAt;
			if (elapsed < 0)
				elapsed = 0;
			RecordStage(stage, elapsed);
		}

		/// <summary>Times one AppendMoodThoughts frame and marks UpdateAll as a dirty-refresh child.</summary>
		internal static void BeginAppendSituational(out StageState state)
		{
			EnterStage(NeedKind.Mood, out state);
			if (state.Active)
				_appendSituationalDepth++;
		}

		internal static void EndAppendSituational(StageState state)
		{
			if (_appendSituationalDepth > 0)
				_appendSituationalDepth--;
			LeaveStage(state, NeedStage.MoodAppendSituational);
		}

		/// <summary>Tracks the UpdateAllMoodThoughts frame so nested worker probes can attribute by context.</summary>
		internal static void BeginUpdateAll(out StageState state)
		{
			EnterStage(NeedKind.Mood, out state);
			if (!state.Active)
				return;
			_updateAllDepth++;
			// A dirty refresh is entered through totalMoodOffset -> GetAllMoodThoughts ->
			// AppendMoodThoughts; keep it separate from the scheduled situational interval so the
			// row hierarchy and the dirty cost are both explicit.
			if (_appendSituationalDepth > 0)
				state.Context = 1;
		}

		internal static void EndUpdateAll(StageState state)
		{
			if (_updateAllDepth > 0)
				_updateAllDepth--;
			LeaveStage(state, state.Context == 1 ? NeedStage.MoodUpdateAllDirty : NeedStage.MoodUpdateAll);
		}

		/// <summary>Times one missing-def creation attempt, only when it belongs to UpdateAllMoodThoughts.</summary>
		internal static void BeginTryCreate(out StageState state)
		{
			state = default(StageState);
			if (_needKind != NeedKind.Mood || _updateAllDepth <= 0)
				return;
			state.Active = true;
			state.StartedAt = Stopwatch.GetTimestamp();
			_tryCreateDepth++;
		}

		internal static void EndTryCreate(StageState state)
		{
			if (!state.Active)
				return;
			if (_tryCreateDepth > 0)
				_tryCreateDepth--;
			var elapsed = Stopwatch.GetTimestamp() - state.StartedAt;
			if (elapsed < 0)
				elapsed = 0;
			RecordStage(NeedStage.MoodUpdateCreate, elapsed);
		}

		/// <summary>Separates existing cached-thought recalculation from recalculation inside TryCreateThought.</summary>
		internal static void BeginUpdateRecalc(out StageState state)
		{
			state = default(StageState);
			if (_needKind != NeedKind.Mood || _updateAllDepth <= 0)
				return;
			state.Active = true;
			state.StartedAt = Stopwatch.GetTimestamp();
			state.Context = _tryCreateDepth > 0 ? (byte)1 : (byte)0;
		}

		internal static void EndUpdateRecalc(StageState state)
		{
			if (!state.Active)
				return;
			var elapsed = Stopwatch.GetTimestamp() - state.StartedAt;
			if (elapsed < 0)
				elapsed = 0;
			RecordStage(state.Context == 1 ? NeedStage.MoodUpdateCreateRecalc : NeedStage.MoodUpdateRecalc,
				elapsed);
		}

		/// <summary>Times CanGetThought calls that run inside a TryCreateThought attempt.</summary>
		internal static void BeginCreateCanGet(out StageState state)
		{
			state = default(StageState);
			if (_needKind != NeedKind.Mood || _tryCreateDepth <= 0)
				return;
			state.Active = true;
			state.StartedAt = Stopwatch.GetTimestamp();
		}

		internal static void EndCreateCanGet(StageState state)
		{
			LeaveStage(state, NeedStage.MoodUpdateCreateCanGet);
		}

		/// <summary>Times ThoughtWorker.CurrentState calls that run inside a TryCreateThought attempt.</summary>
		internal static void BeginCreateState(out StageState state)
		{
			state = default(StageState);
			if (_needKind != NeedKind.Mood || _tryCreateDepth <= 0)
				return;
			state.Active = true;
			state.StartedAt = Stopwatch.GetTimestamp();
		}

		internal static void EndCreateState(StageState state)
		{
			LeaveStage(state, NeedStage.MoodUpdateCreateState);
		}

		/// <summary>
		/// Records one MoodOffset() call made by the YaOpt total-mood helper, keyed by ThoughtDef so a
		/// single slow modded thought can be separated from the ordinary per-memory loop. The caller
		/// passes Stopwatch ticks for the call itself; the extra timestamp pair is probe-build cost.
		/// </summary>
		internal static void RecordHelperMoodOffset(Thought thought, long elapsed)
		{
			if (elapsed < 0)
				elapsed = 0;
			_moodOffsetCalls++;
			_moodOffsetTicks += elapsed;
			if (elapsed > _moodOffsetMax)
				_moodOffsetMax = elapsed;

			var def = thought != null ? thought.def : null;
			if (def != null && def.index >= 0)
			{
				var rows = MoodOffsetRows();
				if (def.index >= rows.Length)
					rows = GrowMoodOffsetRows(def.index);
				ref var row = ref rows[def.index];
				if (row.Def == null)
				{
					row.Def = def;
					row.Name = def.defName;
					row.TypeName = thought.GetType().Name;
				}
				row.Ticks += elapsed;
				row.Calls++;
				if (elapsed > row.Max)
					row.Max = elapsed;
			}
			else
			{
				_moodOffsetNoDefCalls++;
				_moodOffsetNoDefTicks += elapsed;
			}

			if (elapsed > _slowMoodOffsets[MaxSlowMoodOffsets - 1].Ticks)
			{
				var insert = MaxSlowMoodOffsets - 1;
				while (insert > 0 && elapsed > _slowMoodOffsets[insert - 1].Ticks)
				{
					_slowMoodOffsets[insert] = _slowMoodOffsets[insert - 1];
					insert--;
				}
				_slowMoodOffsets[insert].Ticks = elapsed;
				_slowMoodOffsets[insert].Def = def;
				_slowMoodOffsets[insert].TypeName = thought != null ? thought.GetType().Name : "?";
			}
		}

		/// <summary>Arms a Rest stat frame, split by which of the two Rest factors was queried.</summary>
		internal static void EnterStatStage(StatDef stat, out StageState state)
		{
			state = default(StageState);
			if (_needKind != NeedKind.Rest)
				return;
			if (stat != StatDefOf.RestRateMultiplier && stat != StatDefOf.RestFallRateFactor)
				return;
			state.Active = true;
			state.StartedAt = Stopwatch.GetTimestamp();
		}

		/// <summary>Closes a Rest stat frame and charges it to gain or fall.</summary>
		internal static void LeaveStatStage(StageState state, StatDef stat)
		{
			if (!state.Active)
				return;
			var elapsed = Stopwatch.GetTimestamp() - state.StartedAt;
			if (elapsed < 0)
				elapsed = 0;
			RecordStage(stat == StatDefOf.RestRateMultiplier ? NeedStage.RestGainStat : NeedStage.RestFallStat,
				elapsed);
		}

		/// <summary>
		/// Arms one effective IsFrozen getter frame. Suppressed while the probe itself reads IsFrozen
		/// before stamping a need call; nested override -> base calls are collapsed to the outer frame.
		/// </summary>
		internal static void BeginFrozen(out FrozenState state)
		{
			state.StartedAt = 0;
			state.Active = false;
			state.Tracked = false;
			state.Kind = NeedKind.Other;
			if (_suppressFrozen)
				return;
			state.Tracked = true;
			_frozenDepth++;
			if (_frozenDepth != 1 || _needKind == NeedKind.Other)
				return;
			state.Active = true;
			state.Kind = _needKind;
			state.StartedAt = Stopwatch.GetTimestamp();
		}

		/// <summary>Closes one IsFrozen getter frame and charges it to the active need's kind.</summary>
		internal static void EndFrozen(FrozenState state)
		{
			if (state.Tracked && _frozenDepth > 0)
				_frozenDepth--;
			if (!state.Active)
				return;
			var elapsed = Stopwatch.GetTimestamp() - state.StartedAt;
			if (elapsed < 0)
				elapsed = 0;
			var stage = state.Kind == NeedKind.Food ? NeedStage.FoodIsFrozen :
				state.Kind == NeedKind.Rest ? NeedStage.RestIsFrozen : NeedStage.MoodIsFrozen;
			RecordStage(stage, elapsed);
		}

		private static void RecordStage(NeedStage stage, long elapsed)
		{
			var stages = Stages();
			ref var row = ref stages[(int)stage];
			row.Ticks += elapsed;
			row.Calls++;
			if (elapsed > row.Max)
				row.Max = elapsed;
		}

		/// <summary>Humanlike first: a mechanoid or animal never reports as humanlike.</summary>
		private static int CategoryOf(Pawn pawn)
		{
			if (pawn == null)
				return 3;
			var race = pawn.RaceProps;
			if (race == null)
				return 3;
			if (race.Humanlike)
				return 0;
			if (race.Animal)
				return 1;
			if (race.IsMechanoid)
				return 2;
			return 3;
		}

		/// <summary>Opens one NeedsTrackerTickInterval frame and records its delta.</summary>
		internal static void EnterInterval(Pawn_NeedsTracker tracker, int delta, out IntervalState state)
		{
			state.Owned = false;
			state.StartedAt = 0;

			if (_intervalDepth != 0)
			{
				_intervalDepth++;
				_nestedIntervals++;
				return;
			}
			_intervalDepth = 1;

			state.Owned = true;
			state.StartedAt = Stopwatch.GetTimestamp();

			// A previous frame can be lost to an exception thrown inside a need body: Harmony does
			// not run the postfix then, and Thing.DoTick swallows the throw. Reset the child ledger
			// here so a lost frame cannot leave the depth latched and mute every later row.
			_needDepth = 0;
			_needKind = NeedKind.Other;
			_frozenDepth = 0;
			_suppressFrozen = false;
			_updateAllDepth = 0;
			_tryCreateDepth = 0;
			_appendSituationalDepth = 0;
			_intervalOpen = true;
			_intervalNeedCalls = 0;

			var pawn = tracker != null ? tracker.pawn : null;
			_activePawnDef = pawn != null ? pawn.def : null;
			_activeCategory = CategoryOf(pawn);

			_intervalCalls++;
			if (delta < 0)
			{
				_negativeDeltas++;
			}
			else
			{
				_deltaSum += delta;
				var histogram = DeltaHistogram();
				histogram[delta < DeltaBuckets ? delta : DeltaBuckets - 1]++;
			}
		}

		/// <summary>Closes the interval frame and folds it into the window and its pawn class.</summary>
		internal static void LeaveInterval(IntervalState state)
		{
			if (_intervalDepth > 0)
				_intervalDepth--;
			if (!state.Owned)
				return;

			_intervalOpen = false;
			_needKind = NeedKind.Other;
			_frozenDepth = 0;
			_suppressFrozen = false;
			_updateAllDepth = 0;
			_tryCreateDepth = 0;
			_appendSituationalDepth = 0;

			var elapsed = Stopwatch.GetTimestamp() - state.StartedAt;
			if (elapsed < 0)
				elapsed = 0;

			_intervalTicks += elapsed;
			_tickIntervalTicks += elapsed;

			var needCalls = _intervalNeedCalls;
			_needCalls += needCalls;
			if (needCalls != 0)
				_gatedIntervals++;

			var categories = Categories();
			ref var category = ref categories[_activeCategory];
			category.Intervals++;
			category.IntervalTicks += elapsed;
			category.NeedCalls += needCalls;
			if (needCalls != 0)
				category.Gated++;
			if (elapsed > category.MaxInterval)
				category.MaxInterval = elapsed;

			if (elapsed > _worstInterval)
			{
				_worstInterval = elapsed;
				_worstIntervalAt = _windowTicks + 1;
				_worstIntervalPawnDef = _activePawnDef;
				_worstIntervalCategory = _activeCategory;
				_worstIntervalNeedCalls = needCalls;
			}

			_intervalNeedCalls = 0;
		}

		/// <summary>Opens one NeedInterval frame; reads IsFrozen before the stamp.</summary>
		internal static void BeginNeed(Need need, out NeedCallState state)
		{
			state.Owned = false;
			state.StartedAt = 0;

			// The probe's own IsFrozen read must not be charged to the isFrozen stage. A nested
			// frame (Need_Mood -> base Need_Seeker.NeedInterval) would otherwise be armed because
			// the outer Mood body is already active.
			_suppressFrozen = true;
			state.Frozen = need != null && need.IsFrozen;
			_suppressFrozen = false;

			_needDepth++;
			state.Owned = _needDepth == 1;
			if (state.Owned)
				_needKind = KindOf(need);
			state.StartedAt = Stopwatch.GetTimestamp();
		}

		/// <summary>Charges one finished NeedInterval to its NeedDef and to frozen or live.</summary>
		internal static void EndNeed(NeedCallState state, Need need)
		{
			if (_needDepth > 0)
				_needDepth--;
			if (!state.Owned)
			{
				// Need_Mood -> base Need_Seeker.NeedInterval. The outer frame already covers it;
				// the nested span is reported as the Mood "seeker" stage instead.
				_nestedNeedCalls++;
				if (_needKind == NeedKind.Mood && need is Need_Seeker)
				{
					var seekerElapsed = Stopwatch.GetTimestamp() - state.StartedAt;
					if (seekerElapsed < 0)
						seekerElapsed = 0;
					RecordStage(NeedStage.MoodSeeker, seekerElapsed);
				}
				return;
			}

			var kind = _needKind;
			_needKind = NeedKind.Other;

			var elapsed = Stopwatch.GetTimestamp() - state.StartedAt;
			if (elapsed < 0)
				elapsed = 0;

			if (_intervalOpen)
			{
				_intervalNeedCalls++;
				_needTicksInside += elapsed;
			}
			else
			{
				_strayCalls++;
				_strayTicks += elapsed;
			}

			var def = need != null ? need.def : null;
			if (def == null || def.index < 0)
			{
				_unkeyedCalls++;
				_unkeyedTicks += elapsed;
				return;
			}

			var index = def.index;
			var rows = Rows();
			if (index >= rows.Length)
				rows = GrowRows(index);

			ref var row = ref rows[index];
			row.Ticks += elapsed;
			row.Calls++;
			if (elapsed > row.Max)
				row.Max = elapsed;
			if (state.Frozen)
			{
				row.FrozenTicks += elapsed;
				row.FrozenCalls++;
				if (elapsed > _worstFrozenCall)
				{
					_worstFrozenCall = elapsed;
					_worstFrozenCallDef = def;
				}
			}
			if (row.Def == null)
			{
				row.Def = def;
				row.Name = def.defName;
				row.Kind = kind;
			}

			if (elapsed > _worstCall)
			{
				_worstCall = elapsed;
				_worstCallDef = def;
			}

			if (_activeCategory >= 0 && _activeCategory < CategoryCount)
			{
				// Lazily created here as well: a stray call can arrive before the first interval, and
				// the array must exist before it is indexed.
				Categories()[_activeCategory].NeedTicks += elapsed;
			}
		}

		/// <summary>Clears the per-tick scratch at the start of a simulation tick.</summary>
		internal static void EnterTick()
		{
			_tickIntervalTicks = 0;
			// Bounds a latched owner kind from a previous tick that threw mid-body to one tick.
			_needKind = NeedKind.Other;
			_frozenDepth = 0;
			_suppressFrozen = false;
			_updateAllDepth = 0;
			_tryCreateDepth = 0;
			_appendSituationalDepth = 0;
		}

		/// <summary>Folds the finished tick's scratch into the window's worst-case row.</summary>
		internal static void ExitTick()
		{
			if (_tickIntervalTicks > _worstTick)
			{
				_worstTick = _tickIntervalTicks;
				_worstTickAt = _windowTicks + 1;
			}
		}

		/// <summary>Advances the window with the whole simulation tick as its denominator.</summary>
		internal static void Tick(long frameTicks)
		{
			_frameTicks += frameTicks > 0 ? frameTicks : 0;
			if (++_windowTicks < WindowTicks)
				return;
			_windowTicks = 0;
			Dump();
			Reset();
		}

		private static void Dump()
		{
			try
			{
				if (_intervalCalls == 0)
					return;

				var sb = new StringBuilder();
				sb.AppendLine("[YaOpt-NeedProbe] ===== window " + WindowTicks + " ticks =====");
				AppendConfig(sb);

				var frameMs = _frameTicks / PerMs;
				var intervalMs = _intervalTicks / PerMs;
				sb.AppendLine("[YaOpt-NeedProbe] NEEDS: " + intervalMs.ToString("F2") + " ms, " +
					(intervalMs / WindowTicks).ToString("F4") + " ms/tick, " +
					(frameMs > 0 ? (intervalMs * 100.0 / frameMs).ToString("F2") : "0.00") +
					"% of DoSingleTick (" + frameMs.ToString("F2") + " ms)");

				var gatedPercent = _intervalCalls > 0
					? _gatedIntervals * 100.0 / _intervalCalls : 0.0;
				sb.AppendLine("[YaOpt-NeedProbe] CHAIN: " + _intervalCalls + " interval calls, " +
					_gatedIntervals + " gated (" + gatedPercent.ToString("F1") + "%), " +
					(_intervalCalls > 0 ? (_deltaSum * 1.0 / _intervalCalls).ToString("F2") : "0.00") +
					" mean delta; " + _needCalls + " need calls, " +
					(_gatedIntervals > 0 ? (_needCalls * 1.0 / _gatedIntervals).ToString("F2") : "0.00") +
					" per gated interval");

				AppendGateCheck(sb, gatedPercent);
				AppendClosure(sb, intervalMs);

				var categories = Categories();
				for (var i = 0; i < CategoryCount; i++)
				{
					if (categories[i].Intervals != 0)
						AppendCategory(sb, categories[i]);
				}

				AppendDefs(sb);
				AppendStages(sb);
				AppendMoodOffsetStats(sb);
				AppendGppMood(sb);
				AppendDelta(sb);

				if (_worstInterval > 0)
				{
					sb.AppendLine("[YaOpt-NeedProbe] WORST INTERVAL: tick " + _worstIntervalAt + ", " +
						Ms(_worstInterval) + " ms, " +
						(_worstIntervalPawnDef != null ? _worstIntervalPawnDef.defName : "?") + " (" +
						categories[_worstIntervalCategory].Name + "), " +
						_worstIntervalNeedCalls + " need calls");
				}
				if (_worstCall > 0)
				{
					sb.AppendLine("[YaOpt-NeedProbe] WORST NEED CALL: " +
						(_worstCallDef != null ? _worstCallDef.defName : "?") + ", " +
						(_worstCall / PerUs).ToString("F1") + " us");
				}
				if (_worstFrozenCall > 0)
				{
					sb.AppendLine("[YaOpt-NeedProbe] WORST FROZEN CALL: " +
						(_worstFrozenCallDef != null ? _worstFrozenCallDef.defName : "?") + ", " +
						(_worstFrozenCall / PerUs).ToString("F1") + " us");
				}
				if (_worstTick > 0)
				{
					sb.AppendLine("[YaOpt-NeedProbe] WORST TICK: tick " + _worstTickAt + ", " +
						Ms(_worstTick) + " ms of need intervals");
				}

				YaOptMod.Log(sb.ToString());
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("[YaOpt-NeedProbe] dump failed: " + ex);
			}
		}

		private static void AppendConfig(StringBuilder sb)
		{
			var settings = YaOptGlobal.Settings;
			sb.AppendLine("[YaOpt-NeedProbe] CONFIG: fastEcology=" +
				(DebugSettings.fastEcology ? "on" : "off") +
				"; beautyFastPath=" + On(settings?.OptBeautyFastPath) +
				"; moodThoughtDedup=" + On(settings?.OptMoodThoughtDedup) +
				"; moodTotalOffsetFastPath=" + On(settings?.OptMoodTotalOffsetFastPath) +
				"; foodNeedLocalHoist=" + On(settings?.OptFoodNeedLocalHoist) +
				"; statCache=" + On(settings?.OptStatCache) +
				"; nutritionStatCache=" + On(settings?.OptNutritionStatCache) +
				"; sleepHediffCache=" + On(settings?.OptSleepHediffCache) +
				"; terrorPrefilter=" + On(settings?.OptTerrorSourcePrefilter) +
				"; cameraUpdateRate=" + On(settings?.OptCameraUpdateRate) +
				"; fastTickInterval=" + On(settings?.OptFastTickInterval) +
				"; fastThingPhase=" + On(settings?.OptFastThingPhase));
		}

		private static void AppendMoodOffsetStats(StringBuilder sb)
		{
			if (_moodOffsetCalls == 0)
				return;

			sb.AppendLine("[YaOpt-NeedProbe] MOOD OFFSET SCAN: " + _moodOffsetCalls + " calls, " +
				Ms(_moodOffsetTicks) + " ms, " + Us(_moodOffsetTicks, _moodOffsetCalls) +
				" us/call, " + (_moodOffsetMax / PerUs).ToString("F1") + " us max" +
				(_moodOffsetNoDefCalls > 0
					? "; no-def " + _moodOffsetNoDefCalls + " calls, " + Ms(_moodOffsetNoDefTicks) + " ms"
					: ""));

			var rows = _moodOffsetRows;
			if (rows != null)
			{
				var order = new List<int>();
				for (var i = 0; i < rows.Length; i++)
				{
					if (rows[i].Calls != 0)
						order.Add(i);
				}
				if (order.Count > 0)
				{
					order.Sort((a, b) => rows[b].Ticks.CompareTo(rows[a].Ticks));
					sb.AppendLine("[YaOpt-NeedProbe] MOOD OFFSET BY THOUGHT (ranked by total time):");
					sb.AppendLine("[YaOpt-NeedProbe]   " + "def".PadRight(24) + " " +
						"thought".PadRight(22) + "   calls      ms   us/call   max_us");
					for (var i = 0; i < order.Count && i < 12; i++)
					{
						var row = rows[order[i]];
						sb.AppendLine("[YaOpt-NeedProbe]   " +
							Pad(row.Name, 24) + " " + Pad(row.TypeName, 22) + " " +
							row.Calls.ToString().PadLeft(7) + " " +
							Ms(row.Ticks).PadLeft(7) + " " +
							Us(row.Ticks, row.Calls).PadLeft(8) + " " +
							(row.Max / PerUs).ToString("F1").PadLeft(8));
					}
				}
			}

			var hasSlow = false;
			for (var i = 0; i < _slowMoodOffsets.Length; i++)
			{
				if (_slowMoodOffsets[i].Ticks > 0)
				{
					hasSlow = true;
					break;
				}
			}
			if (hasSlow)
			{
				sb.AppendLine("[YaOpt-NeedProbe] MOOD OFFSET SLOWEST:");
				for (var i = 0; i < _slowMoodOffsets.Length; i++)
				{
					var slow = _slowMoodOffsets[i];
					if (slow.Ticks <= 0)
						continue;
					sb.AppendLine("[YaOpt-NeedProbe]   " +
						(slow.Ticks / PerUs).ToString("F1") + " us  def=" +
						(slow.Def != null ? slow.Def.defName : "?") + "  type=" +
						(slow.TypeName ?? "?"));
				}
			}
		}

		/// <summary>
		/// GPP's own GppMoodDefIndex17 counters, read by reflection only when that mod is loaded.
		/// This separates GPP's fast body from its periodic original-body verification samples,
		/// which a Harmony prefix on the vanilla callees cannot see. Deltas are per window; if GPP
		/// resets its counters between dumps a non-negative delta still reports the current window.
		/// </summary>
		private static void AppendGppMood(StringBuilder sb)
		{
			var type = GppMoodType();
			if (type == null)
				return;

			var values = new long[GppMoodFields.Length];
			for (var i = 0; i < values.Length; i++)
				values[i] = ReadStaticLong(type, GppMoodFields[i]);

			if (_gppPrev == null || _gppPrev.Length != values.Length)
				_gppPrev = new long[values.Length];
			var delta = new long[values.Length];
			for (var i = 0; i < values.Length; i++)
			{
				delta[i] = values[i] >= _gppPrev[i] ? values[i] - _gppPrev[i] : values[i];
				_gppPrev[i] = values[i];
			}

			long calls = delta[0], ours = delta[1], samples = delta[2], origTicks = delta[3];
			long ourTimed = delta[4], ourTicks = delta[5], defs = delta[6], cached = delta[7];
			long created = delta[8], linear = delta[9], check = delta[10], mismatch = delta[11];
			long foreign = delta[12];
			if (calls == 0 && ours == 0 && samples == 0)
				return;

			var origAvg = samples > 0 ? origTicks / PerUs / samples : 0.0;
			var ourAvg = ourTimed > 0 ? ourTicks / PerUs / ourTimed : 0.0;
			var defsAvg = ours > 0 ? defs * 1.0 / ours : 0.0;
			var cachedAvg = ours > 0 ? cached * 1.0 / ours : 0.0;
			sb.AppendLine("[YaOpt-NeedProbe] GPP MOOD: calls=" + calls + " ours=" + ours +
				" samples=" + samples + " foreign=" + foreign +
				" orig_avg_us=" + origAvg.ToString("F1") +
				" our_avg_us=" + ourAvg.ToString("F1") +
				" timed=" + ourTimed +
				" defs=" + defsAvg.ToString("F1") +
				" cached=" + cachedAvg.ToString("F1") +
				" created=" + created +
				" linear=" + linear +
				" check=" + check + "/" + mismatch);
		}

		private static Type GppMoodType()
		{
			if (_gppLookupDone)
				return _gppMoodType;
			try
			{
				var assemblies = AppDomain.CurrentDomain.GetAssemblies();
				for (var i = 0; i < assemblies.Length; i++)
				{
					var type = assemblies[i].GetType("GUIPerformancePatch.GppMoodDefIndex17", false);
					if (type != null)
					{
						_gppMoodType = type;
						_gppLookupDone = true;
						break;
					}
				}
			}
			catch (Exception)
			{
				_gppMoodType = null;
			}
			return _gppMoodType;
		}

		private static long ReadStaticLong(Type type, string name)
		{
			try
			{
				var field = type.GetField(name, BindingFlags.Public | BindingFlags.Static);
				var value = field != null ? field.GetValue(null) : null;
				return value is long ticks ? ticks : 0;
			}
			catch (Exception)
			{
				return 0;
			}
		}

		private static string On(OptimizationOption option)
		{
			return option != null && option.Enabled ? "on" : "off";
		}

		/// <summary>
		/// Prints the observed gated fraction against the identity that ties it to the mean delta, so
		/// a cadence change is visible instead of being averaged away.
		/// </summary>
		private static void AppendGateCheck(StringBuilder sb, double gatedPercent)
		{
			var meanDelta = _intervalCalls > 0 ? _deltaSum * 1.0 / _intervalCalls : 0.0;
			var expected = meanDelta / 150.0 * 100.0;
			var tolerance = Math.Max(1.0, expected * 0.2);
			var ok = Math.Abs(expected - gatedPercent) <= tolerance;

			sb.AppendLine("[YaOpt-NeedProbe] GATE: observed " + gatedPercent.ToString("F1") +
				"%, predicted from mean delta " + expected.ToString("F2") + "% (" +
				(ok ? "ok" : "MISMATCH") + "); negative deltas " + _negativeDeltas +
				"; nested intervals " + _nestedIntervals);
		}

		private static void AppendClosure(StringBuilder sb, double intervalMs)
		{
			var bodyMs = _needTicksInside / PerMs;
			var unaccounted = intervalMs - bodyMs;
			if (unaccounted < 0)
				unaccounted = 0;

			sb.AppendLine("[YaOpt-NeedProbe] CLOSURE: interval " + intervalMs.ToString("F2") +
				" ms, need bodies " + bodyMs.ToString("F2") + " ms (" +
				(intervalMs > 0 ? (bodyMs * 100.0 / intervalMs).ToString("F1") : "0.0") +
				"%), unaccounted " + unaccounted.ToString("F2") +
				" ms (gate + loop + IsFrozen pre-read + probe)");

			var strayMs = _strayTicks / PerMs;
			var unkeyedMs = _unkeyedTicks / PerMs;
			sb.AppendLine("[YaOpt-NeedProbe] OUTSIDE: stray need calls " + _strayCalls + " (" +
				strayMs.ToString("F2") + " ms, no open interval); unkeyed " + _unkeyedCalls + " (" +
				unkeyedMs.ToString("F2") + " ms, no NeedDef); nested need frames " +
				_nestedNeedCalls);
		}

		private static void AppendCategory(StringBuilder sb, CategoryRow row)
		{
			var intervalMs = row.IntervalTicks / PerMs;
			sb.AppendLine("[YaOpt-NeedProbe]   " + Pad(row.Name, 10) + " " +
				row.Intervals.ToString().PadLeft(8) + " intervals " +
				(row.Intervals > 0 ? (row.Gated * 100.0 / row.Intervals).ToString("F1") : "0.0")
					.PadLeft(5) + "% gated " +
				row.NeedCalls.ToString().PadLeft(8) + " calls " +
				intervalMs.ToString("F2").PadLeft(8) + " ms " +
				(row.Intervals > 0 ? (intervalMs * 1000.0 / row.Intervals).ToString("F2") : "0.00")
					.PadLeft(7) + " us/interval " +
				(row.MaxInterval / PerUs).ToString("F1").PadLeft(8) + " us max");
		}

		private static void AppendDefs(StringBuilder sb)
		{
			var rows = _rows;
			if (rows == null)
				return;

			var order = new List<int>();
			for (var i = 0; i < rows.Length; i++)
			{
				if (rows[i].Calls != 0)
					order.Add(i);
			}
			if (order.Count == 0)
				return;
			order.Sort((a, b) => rows[b].Ticks.CompareTo(rows[a].Ticks));

			// Stray calls are outside any interval but still sit in a row, so the share denominator
			// has to include them or the table can add up to more than 100%.
			var shareBase = _needTicksInside + _strayTicks;

			sb.AppendLine("[YaOpt-NeedProbe] BY NEED DEF (ranked by total body time):");
			sb.AppendLine("[YaOpt-NeedProbe]   " + "def".PadRight(20) +
				"     ms  share   calls  us/call   max_us  frozen%  frozen_ms");
			for (var i = 0; i < order.Count && i < MaxRows; i++)
			{
				var index = order[i];
				var row = rows[index];
				var name = row.Name ?? (row.Def != null ? row.Def.defName : "index" + index);
				sb.AppendLine("[YaOpt-NeedProbe]   " + Pad(name, 20) + " " +
					Ms(row.Ticks).PadLeft(7) + " " +
					(shareBase > 0
						? (row.Ticks * 100.0 / shareBase).ToString("F1") : "0.0").PadLeft(5) + "% " +
					row.Calls.ToString().PadLeft(7) + " " +
					Us(row.Ticks, row.Calls).PadLeft(8) + " " +
					(row.Max / PerUs).ToString("F1").PadLeft(8) + " " +
					(row.Calls > 0 ? (row.FrozenCalls * 100.0 / row.Calls).ToString("F1") : "0.0")
						.PadLeft(6) + "% " +
					Ms(row.FrozenTicks).PadLeft(9));
			}
			if (order.Count > MaxRows)
				sb.AppendLine("[YaOpt-NeedProbe]   ... " + (order.Count - MaxRows) + " more def(s)");
		}

		private static void AppendStages(StringBuilder sb)
		{
			var stages = _stages;
			if (stages == null)
				return;
			var infos = StageInfos();
			var printedHeader = false;
			for (var k = 0; k < 3; k++)
			{
				var kind = k == 0 ? NeedKind.Food : k == 1 ? NeedKind.Rest : NeedKind.Mood;
				var body = BodyTicks(kind);
				var hasStages = false;
				for (var i = 0; i < infos.Length; i++)
				{
					if (infos[i].Owner == kind && (stages[i].Calls != 0 || stages[i].Ticks != 0))
					{
						hasStages = true;
						break;
					}
				}
				if (body == 0 && !hasStages)
					continue;

				if (!printedHeader)
				{
					sb.AppendLine("[YaOpt-NeedProbe] STAGES (inclusive; indented rows nest inside the row above; " +
						"top-level rows partition the need body; \"other\" is body minus top-level rows):");
					printedHeader = true;
				}

				sb.AppendLine("[YaOpt-NeedProbe] " + KindName(kind) + " body " + Ms(body) + " ms:");
				long topTicks = 0;
				for (var i = 0; i < infos.Length; i++)
				{
					var info = infos[i];
					if (info.Owner != kind)
						continue;
					ref var row = ref stages[i];
					if (row.Calls == 0 && row.Ticks == 0)
						continue;
					if (info.Parent == NeedStage.None)
						topTicks += row.Ticks;

					var line = new StringBuilder();
					line.Append("[YaOpt-NeedProbe] ");
					line.Append(' ', 2 + info.Indent * 2);
					line.Append(info.Name.PadRight(Math.Max(4, 26 - info.Indent * 2)));
					line.Append(' ');
					line.Append(Ms(row.Ticks).PadLeft(8));
					line.Append(' ');
					line.Append((body > 0 ? (row.Ticks * 100.0 / body).ToString("F1") : "0.0").PadLeft(5));
					line.Append("% ");
					line.Append(row.Calls.ToString().PadLeft(7));
					line.Append(" calls ");
					line.Append(Us(row.Ticks, row.Calls).PadLeft(8));
					line.Append(" us/call ");
					line.Append((row.Max / PerUs).ToString("F1").PadLeft(8));
					line.Append(" us max");
					sb.AppendLine(line.ToString());
				}

				var other = body - topTicks;
				if (other < 0)
					other = 0;
				sb.AppendLine("[YaOpt-NeedProbe]     " + "other".PadRight(26) + " " +
					Ms(other).PadLeft(8) + " " +
					(body > 0 ? (other * 100.0 / body).ToString("F1") : "0.0").PadLeft(5) + "%");
			}
		}

		private static string KindName(NeedKind kind)
		{
			switch (kind)
			{
				case NeedKind.Food: return "Food";
				case NeedKind.Rest: return "Rest";
				case NeedKind.Mood: return "Mood";
				default: return "Other";
			}
		}

		private static long BodyTicks(NeedKind kind)
		{
			var rows = _rows;
			if (rows == null)
				return 0;
			long total = 0;
			for (var i = 0; i < rows.Length; i++)
			{
				if (rows[i].Calls != 0 && rows[i].Kind == kind)
					total += rows[i].Ticks;
			}
			return total;
		}

		private static void AppendDelta(StringBuilder sb)
		{
			var histogram = _deltaHistogram;
			if (histogram == null)
				return;

			sb.Append("[YaOpt-NeedProbe] DELTA:");
			for (var i = 0; i < DeltaBuckets; i++)
			{
				if (histogram[i] == 0)
					continue;
				var label = i == DeltaBuckets - 1 ? "16+" : i.ToString();
				sb.Append(" " + label + "=" + histogram[i]);
			}
			sb.AppendLine();
		}

		private static string Ms(long ticks)
		{
			return (ticks / PerMs).ToString("F2");
		}

		private static string Us(long ticks, long calls)
		{
			return calls > 0 ? (ticks / PerUs / calls).ToString("F1") : "0";
		}

		private static string Pad(string value, int width)
		{
			if (value == null)
				value = "?";
			return value.Length >= width ? value : value.PadRight(width);
		}

		private static void Reset()
		{
			_windowTicks = 0;
			_frameTicks = 0;
			_intervalTicks = 0;
			_intervalCalls = 0;
			_gatedIntervals = 0;
			_needCalls = 0;
			_needTicksInside = 0;
			_deltaSum = 0;
			_negativeDeltas = 0;
			_nestedIntervals = 0;
			_nestedNeedCalls = 0;
			_strayCalls = 0;
			_strayTicks = 0;
			_unkeyedCalls = 0;
			_unkeyedTicks = 0;
			_intervalDepth = 0;
			_intervalOpen = false;
			_intervalNeedCalls = 0;
			_needDepth = 0;
			_needKind = NeedKind.Other;
			_frozenDepth = 0;
			_suppressFrozen = false;
			_updateAllDepth = 0;
			_tryCreateDepth = 0;
			_appendSituationalDepth = 0;
			_tickIntervalTicks = 0;
			_worstTick = 0;
			_worstTickAt = 0;
			_worstInterval = 0;
			_worstIntervalAt = 0;
			_worstIntervalPawnDef = null;
			_worstIntervalCategory = 0;
			_worstIntervalNeedCalls = 0;
			_worstCall = 0;
			_worstCallDef = null;
			_worstFrozenCall = 0;
			_worstFrozenCallDef = null;

			_moodOffsetCalls = 0;
			_moodOffsetTicks = 0;
			_moodOffsetMax = 0;
			_moodOffsetNoDefCalls = 0;
			_moodOffsetNoDefTicks = 0;
			for (var i = 0; i < _slowMoodOffsets.Length; i++)
			{
				_slowMoodOffsets[i].Ticks = 0;
				_slowMoodOffsets[i].Def = null;
				_slowMoodOffsets[i].TypeName = null;
			}
			var moodRows = _moodOffsetRows;
			if (moodRows != null)
			{
				for (var i = 0; i < moodRows.Length; i++)
				{
					moodRows[i].Ticks = 0;
					moodRows[i].Calls = 0;
					moodRows[i].Max = 0;
				}
			}

			var rows = _rows;
			if (rows != null)
			{
				// A row is a struct: Array.Clear would wipe Def and Name too. Only counters restart,
				// so the next window reuses the keys instead of re-resolving them.
				for (var i = 0; i < rows.Length; i++)
				{
					rows[i].Ticks = 0;
					rows[i].Calls = 0;
					rows[i].Max = 0;
					rows[i].FrozenTicks = 0;
					rows[i].FrozenCalls = 0;
				}
			}

			var categories = _categories;
			if (categories != null)
			{
				for (var i = 0; i < categories.Length; i++)
				{
					categories[i].Intervals = 0;
					categories[i].Gated = 0;
					categories[i].NeedCalls = 0;
					categories[i].IntervalTicks = 0;
					categories[i].NeedTicks = 0;
					categories[i].MaxInterval = 0;
				}
			}

			if (_deltaHistogram != null)
				Array.Clear(_deltaHistogram, 0, _deltaHistogram.Length);

			var stages = _stages;
			if (stages != null)
			{
				for (var i = 0; i < stages.Length; i++)
				{
					stages[i].Ticks = 0;
					stages[i].Calls = 0;
					stages[i].Max = 0;
				}
			}
		}
	}
}
#endif
