using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using RimWorld;
using Verse;
using YaOpt.Prepatch;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Per-<see cref="HediffSet"/> structural index over body parts: which parts are missing, which are
	/// injured, which carry a directly added part, and which stages affect a part's efficiency.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Every entry here is a <b>structural fact</b> that changes only when a hediff is added or removed,
	/// never when a severity drifts inside a stage. That is the same coverage <c>HediffSet.DirtyCache</c>
	/// gives vanilla's own <c>cachedHasHead</c> and <c>cachedMissingPartsCommonAncestors</c>, so the
	/// index is rebuilt from the <c>DirtyCache</c> prefix and nowhere else. The prefix matters: the vanilla
	/// body itself reads the index through <c>CacheMissingPartsCommonAncestors</c>, so the rebuild has to
	/// finish before that body runs, not after it returns.
	/// </para>
	/// <para>
	/// <b>One writer.</b> <see cref="Rebuild"/> runs on the main thread, or on the loading thread before
	/// any rendering exists. Readers such as the render worker that calls <c>GetNotMissingParts</c> and
	/// <c>PartIsMissing</c> never write: a stamp mismatch means "run the vanilla path", never "rebuild
	/// here". The stamp is the hediff count, so a zero stamp is the correct answer for an empty set and a
	/// loaded set is rebuilt by <c>HediffSet.ExposeData</c>'s own <c>DirtyCache</c> call.
	/// </para>
	/// <para>
	/// <b>Part indices are 1-based and injected.</b> Zero means "not numbered" and every query that sees
	/// it falls back. <c>BodyDef.AllParts</c> is a depth-first pre-order, so a zero default would silently
	/// mean the core part; 1-based numbering removes that ambiguity. Numbering is assigned lazily on the
	/// first rebuild that needs a body, which also catches bodies created by mods after def resolution.
	/// </para>
	/// <para>
	/// <b>Publish is stamp-last.</b> <see cref="State.Stamp"/> is set to -1 while the arrays are being
	/// rewritten and to the new hediff count at the very end, so a concurrent reader either falls back or
	/// sees a finished generation. Arrays are bounds-checked on every read, so a reader can never index
	/// past a body that shrank.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMissingPartsIndex"/>
	/// <seealso cref="Patches.Verse_HediffSet_DirtyCache"/>
	public static class MissingPartsIndex
	{
		private const int InProgress = -1;

		private const BindingFlags PropertyFlags = BindingFlags.Instance | BindingFlags.Public |
			BindingFlags.NonPublic;

		/// <summary>How a hediff type replaces the stage lookup. Cached per type, reflection runs once.</summary>
		private enum CurStageKind : byte
		{
			/// <summary>Neither <c>CurStage</c> nor <c>CurStageIndex</c> is overridden.</summary>
			None,

			/// <summary>Only <c>CurStageIndex</c> is overridden, so every stage still comes from the def.</summary>
			IndexOnly,

			/// <summary><c>CurStage</c> is overridden, so the stage can come from anywhere.</summary>
			Any
		}

		private static readonly Dictionary<Type, CurStageKind> CurStageKinds =
			new Dictionary<Type, CurStageKind>();

		/// <summary>
		/// Whether any stage of a def can move <c>partEfficiencyOffset</c> or <c>partIgnoreMissingHP</c>.
		/// Keyed by def, so a def hot reload leaves only unreachable entries behind, never a wrong answer.
		/// </summary>
		private static readonly Dictionary<HediffDef, bool> DefPartEffects =
			new Dictionary<HediffDef, bool>();

		/// <summary>The optional per-life-stage <c>body</c> field, by life-stage type. Null value = none.</summary>
		private static readonly Dictionary<Type, FieldInfo> LifeStageBodyFields =
			new Dictionary<Type, FieldInfo>();

		private static bool LifeStageFailureLogged;

		/// <summary>
		/// Per-hediff-set index state, injected by the Prepatcher. Reference fields stay null until the
		/// set actually needs them, so a healthy pawn carries only the scalars.
		/// </summary>
		public struct State
		{
			/// <summary>Hediff count this generation was built from, or -1 while rebuilding.</summary>
			public int Stamp;

			/// <summary>
			/// The body this generation was indexed against, as the game sees it. Null until the first
			/// successful rebuild, which makes every reader fall back.
			/// </summary>
			public BodyDef Body;

			/// <summary>Number of entries in the body's <c>AllParts</c> list.</summary>
			public int PartCount;

			/// <summary>Number of <see cref="Hediff_MissingPart"/> instances, including unindexed ones.</summary>
			public int MissingCount;

			public ulong[] MissingBits;
			public ulong[] InjuryBits;
			public Hediff_AddedPart[] AddedParts;
			public float[] PartEfficiencyOffset;
			public bool[] PartIgnoreMissingHP;

			/// <summary>Two added parts share one part; the per-part accumulation needs vanilla.</summary>
			public bool DuplicateAddedPart;

			/// <summary>
			/// A hediff can produce a part-affecting stage that the rebuild may not have seen, so the
			/// per-part stage aggregate must not be used.
			/// </summary>
			public bool DynamicPartStage;

			/// <summary>The index cannot represent this set; every reader must run vanilla.</summary>
			public bool Unusable;
		}

		/// <summary>True when <paramref name="state"/> matches the current hediff list and validation passed.</summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool IsUsable(HediffSet set, ref State state)
		{
			return !state.Unusable && state.Stamp == set.hediffs.Count;
		}

		/// <summary>
		/// Resolves a body part to its zero-based index in this set's body. False means the caller must fall
		/// back to vanilla: null part, another body, an unnumbered part, or a stale entry. The body comes
		/// from <paramref name="state"/> rather than from the pawn, so a reader can never index one body's
		/// arrays with a part of another.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool TryGetPartIndex(ref State state, BodyPartRecord part, out int index)
		{
			index = -1;
			if (part == null)
				return false;
			var body = state.Body;
			if (body == null || part.body != body)
				return false;
			var raw = part.PartIndex();
			if ((uint)(raw - 1) >= (uint)state.PartCount)
				return false;

			// A stale number after a hot reloaded body or a mod-edited list must not address another
			// part's bits; the same check runs for every hediff part during the rebuild.
			if (body.GetPartAtIndex(raw - 1) != part)
				return false;

			index = raw - 1;
			return true;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool HasBit(ulong[] bits, int index)
		{
			return bits != null && (uint)index < (uint)(bits.Length << 6) &&
				(bits[index >> 6] & (1UL << (index & 63))) != 0;
		}

		/// <summary>
		/// The first <see cref="Hediff_MissingPart"/> whose <c>Part</c> is <paramref name="part"/>, exactly as
		/// <c>HediffSet.GetFirstHediffMatchingPart&lt;Hediff_MissingPart&gt;</c> returns it.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Called from the rewritten call site inside <c>HediffSet.CacheMissingPartsCommonAncestors</c>, which
		/// visits every part of the body. Only the negative answer is accelerated: a clear bit is exact and
		/// needs no scan, while a set bit still has to find the instance because the caller consumes the hediff,
		/// not a bool.
		/// </para>
		/// <para>
		/// Cannot be a patch on the callee. <c>GetFirstHediffMatchingPart&lt;T&gt;</c> is constrained to a
		/// reference type, so both of its instantiations share one native body and a patch on either of them
		/// replaces the other for every caller. Keep this in sync with the vanilla predicate below: a false
		/// negative here is a missing part the health system stops seeing.
		/// </para>
		/// </remarks>
		public static Hediff_MissingPart GetFirstMissingPart(HediffSet set, BodyPartRecord part)
		{
			ref var state = ref set.MissingPartState();
			if (IsUsable(set, ref state) && TryGetPartIndex(ref state, part, out var index) &&
				!HasBit(state.MissingBits, index))
			{
				return null;
			}

			// Unusable index, or the bitmap says a missing part sits on this part: run the vanilla scan.
			var hediffs = set.hediffs;
			for (var i = 0; i < hediffs.Count; i++)
			{
				if (hediffs[i] is Hediff_MissingPart missingPart && missingPart.Part == part)
					return missingPart;
			}

			return null;
		}

		/// <summary>
		/// Rebuilds the whole index from the current hediff list. This is the only writer, called from the
		/// <c>DirtyCache</c> prefix.
		/// </summary>
		public static void Rebuild(HediffSet set)
		{
			var hediffs = set.hediffs;
			ref var state = ref set.MissingPartState();

			// Reader-visible fallback window: nothing below is valid until the final stamp write.
			state.Stamp = InProgress;

			var body = ResolveBody(set.pawn);
			if (body == null || body.AllParts == null || body.AllParts.Count == 0)
			{
				state.Body = null;
				state.MissingBits = null;
				state.InjuryBits = null;
				state.AddedParts = null;
				state.PartEfficiencyOffset = null;
				state.PartIgnoreMissingHP = null;
				state.MissingCount = CountMissingParts(hediffs);
				state.PartCount = 0;
				state.DuplicateAddedPart = false;
				state.DynamicPartStage = false;
				state.Unusable = true;
				state.Stamp = hediffs.Count;
				return;
			}

			EnsurePartIndices(body);

			var partCount = body.AllParts.Count;
			var wordCount = (partCount + 63) >> 6;

			var missingBits = ResetBits(state.MissingBits, wordCount);
			var injuryBits = ResetBits(state.InjuryBits, wordCount);
			var addedParts = ResetArray(state.AddedParts, partCount);
			var offsets = ResetArray(state.PartEfficiencyOffset, partCount);
			var ignoreMissingHp = ResetArray(state.PartIgnoreMissingHP, partCount);

			var missingCount = 0;
			var duplicateAddedPart = false;
			var dynamicPartStage = false;
			var unusable = false;

			for (var i = 0; i < hediffs.Count; i++)
			{
				var hediff = hediffs[i];
				var part = hediff.Part;
				var raw = part?.PartIndex() ?? 0;
				var inBody = (uint)(raw - 1) < (uint)partCount;

				// A hediff that points at a body part other than the one stored at that index means the
				// numbering and the list disagree (bad save, mod body, hot-reloaded def). Stop indexing
				// this set rather than writing a wrong bit.
				if (inBody && body.GetPartAtIndex(raw - 1) != part)
				{
					unusable = true;
					break;
				}

				if (hediff is Hediff_MissingPart)
				{
					missingCount++;
					if (!inBody)
						continue;
					if (missingBits == null)
						missingBits = new ulong[wordCount];
					missingBits[(raw - 1) >> 6] |= 1UL << ((raw - 1) & 63);
				}
				else
				{
					if (!inBody)
						continue;

					if (hediff is Hediff_Injury)
					{
						if (injuryBits == null)
							injuryBits = new ulong[wordCount];
						injuryBits[(raw - 1) >> 6] |= 1UL << ((raw - 1) & 63);
					}
					else if (hediff is Hediff_AddedPart addedPart)
					{
						if (addedParts == null)
							addedParts = new Hediff_AddedPart[partCount];
						var slot = raw - 1;
						if (addedParts[slot] != null)
							duplicateAddedPart = true;
						else
							addedParts[slot] = addedPart;
					}
				}

				// A stale aggregate only matters when the hediff can reach a stage that touches a part.
				// CurStage overrides can return a stage from anywhere; an index-only override always
				// indexes def.stages, so the def decides.
				switch (ClassifyCurStage(hediff.GetType()))
				{
					case CurStageKind.Any:
						dynamicPartStage = true;
						break;
					case CurStageKind.IndexOnly:
						dynamicPartStage |= DefHasPartEffects(hediff.def);
						break;
				}

				var stage = hediff.CurStage;
				if (stage != null && (stage.partEfficiencyOffset != 0f || stage.partIgnoreMissingHP))
				{
					if (offsets == null)
						offsets = new float[partCount];
					if (ignoreMissingHp == null)
						ignoreMissingHp = new bool[partCount];
					offsets[raw - 1] += stage.partEfficiencyOffset;
					ignoreMissingHp[raw - 1] |= stage.partIgnoreMissingHP;
				}
			}

			state.MissingBits = missingBits;
			state.InjuryBits = injuryBits;
			state.AddedParts = addedParts;
			state.PartEfficiencyOffset = offsets;
			state.PartIgnoreMissingHP = ignoreMissingHp;
			state.MissingCount = missingCount;
			state.DuplicateAddedPart = duplicateAddedPart;
			state.DynamicPartStage = dynamicPartStage;
			state.PartCount = partCount;
			state.Body = body;
			state.Unusable = unusable;
			state.Stamp = hediffs.Count;
		}

		/// <summary>
		/// The body the game actually uses for <paramref name="pawn"/>. <c>Pawn.def.race.body</c> is not
		/// enough: a mod may replace <c>Pawn.RaceProps</c>, and a race may give its current life stage its
		/// own body. Both only rewrite Assembly-CSharp call sites, so a patch of our own would keep seeing
		/// the def body while the game walks a different tree. Resolving the same value here keeps every
		/// reader on one body; null means "no usable body" and turns the whole set back to vanilla.
		/// </summary>
		private static BodyDef ResolveBody(Pawn pawn)
		{
			if (pawn == null)
				return null;

			var body = pawn.RaceProps?.body;
			var lifeStage = LifeStageOf(pawn);
			if (lifeStage != null)
			{
				var field = LifeStageBodyField(lifeStage.GetType());
				if (field != null && field.GetValue(lifeStage) is BodyDef stageBody)
					body = stageBody;
			}

			return body;
		}

		/// <summary>
		/// The life stage the game is using right now, or null when the pawn has no age tracker yet (a
		/// hediff set built mid-generation) or the race's stage list cannot answer. Vanilla tolerates the
		/// second case until something else reads the age tracker; a rebuild runs inside
		/// <c>DirtyCache</c>, which also runs while a save loads, so it must not be the first caller to
		/// turn a bad def into an exception. The caller then keeps the def body.
		/// </summary>
		private static LifeStageAge LifeStageOf(Pawn pawn)
		{
			var tracker = pawn.ageTracker;
			if (tracker == null)
				return null;

			try
			{
				return tracker.CurLifeStageRace;
			}
			catch (Exception)
			{
				if (!LifeStageFailureLogged)
				{
					LifeStageFailureLogged = true;
					YaOptMod.Warning("Life stage lookup failed while resolving the missing-parts body; " +
						"falling back to the def body for this and later pawns of the same race. Pawn: " +
						pawn.def?.defName);
				}

				return null;
			}
		}

		/// <summary>
		/// Cached per life-stage type: the optional <c>body</c> field a life stage may declare to swap the
		/// body (HAR's <c>LifeStageAgeAlien</c> is the only vanilla-shaped instance, and its
		/// <c>ReplacedBody</c> reads exactly this field). The field name is the contract, the type is not, so
		/// a mod renaming its patch method cannot silently leave us on the wrong body.
		/// </summary>
		private static FieldInfo LifeStageBodyField(Type type)
		{
			if (LifeStageBodyFields.TryGetValue(type, out var field))
				return field;

			field = type.GetField("body", BindingFlags.Instance | BindingFlags.Public);
			if (field != null && field.FieldType != typeof(BodyDef))
				field = null;
			LifeStageBodyFields[type] = field;
			return field;
		}

		/// <summary>
		/// Assigns 1-based indices to every part of a body once. <c>AllParts</c> is appending during
		/// <c>BodyDef.ResolveReferences</c>, so this runs lazily at the first rebuild instead of at def
		/// load, which also covers bodies created by mods after resolution.
		/// </summary>
		private static void EnsurePartIndices(BodyDef body)
		{
			var parts = body.AllParts;
			if (parts[0].PartIndex() == 1)
				return;
			for (var i = 0; i < parts.Count; i++)
				parts[i].PartIndex() = i + 1;
		}

		private static int CountMissingParts(List<Hediff> hediffs)
		{
			var count = 0;
			for (var i = 0; i < hediffs.Count; i++)
			{
				if (hediffs[i] is Hediff_MissingPart)
					count++;
			}

			return count;
		}

		private static ulong[] ResetBits(ulong[] array, int wordCount)
		{
			if (array == null || array.Length != wordCount)
				return null;
			Array.Clear(array, 0, wordCount);
			return array;
		}

		private static T[] ResetArray<T>(T[] array, int length)
		{
			if (array == null || array.Length != length)
				return null;
			Array.Clear(array, 0, length);
			return array;
		}

		/// <summary>
		/// How <paramref name="type"/> replaces the stage lookup, cached per type. Only an index-only
		/// override still draws every stage from <c>def.stages</c>, which is what makes a def-level check
		/// sound; a <c>CurStage</c> override can return a stage the def never declared, so it has to stay
		/// dynamic whatever the def says.
		/// </summary>
		private static CurStageKind ClassifyCurStage(Type type)
		{
			if (CurStageKinds.TryGetValue(type, out var kind))
				return kind;
			kind = ComputeCurStageKind(type);
			CurStageKinds[type] = kind;
			return kind;
		}

		private static CurStageKind ComputeCurStageKind(Type type)
		{
			try
			{
				// No DeclaredOnly: a type that inherits the getter from a mod base class still replaces
				// the lookup. Verse.Hediff's own declaration is the "not overridden" baseline.
				var getter = type.GetMethod("get_CurStage", PropertyFlags);
				if (getter != null && getter.DeclaringType != typeof(Hediff))
					return CurStageKind.Any;
				getter = type.GetMethod("get_CurStageIndex", PropertyFlags);
				if (getter != null && getter.DeclaringType != typeof(Hediff))
					return CurStageKind.IndexOnly;
				return CurStageKind.None;
			}
			catch (AmbiguousMatchException)
			{
				// A property that both hides and shadows leaves the lookup undecidable; stay dynamic.
				return CurStageKind.Any;
			}
		}

		/// <summary>
		/// True when any stage of <paramref name="def"/> carries a part efficiency offset or the
		/// ignore-missing-hp flag. A def with none can never contribute to the per-part aggregate, so a
		/// stale aggregate is harmless for it.
		/// </summary>
		private static bool DefHasPartEffects(HediffDef def)
		{
			if (def == null)
				return true;
			if (DefPartEffects.TryGetValue(def, out var result))
				return result;

			result = false;
			var stages = def.stages;
			if (stages != null)
			{
				for (var i = 0; i < stages.Count; i++)
				{
					var stage = stages[i];
					if (stage != null && (stage.partEfficiencyOffset != 0f || stage.partIgnoreMissingHP))
					{
						result = true;
						break;
					}
				}
			}

			DefPartEffects[def] = result;
			return result;
		}
	}
}
