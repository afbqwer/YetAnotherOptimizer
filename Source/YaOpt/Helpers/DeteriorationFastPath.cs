using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Computes the <see cref="StatDefOf.DeteriorationRate"/> value
	/// <see cref="SteadyEnvironmentEffects.TryDoDeteriorate"/> asks for from per-def tables instead of
	/// running the full stat pipeline for every item on every steady-effects cell visit.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Steady effects visit each cell once every ~1667 ticks (about 36 times per game day), and every
	/// visit calls <c>TryDoDeteriorate</c> on each non-filth thing in the cell. That calls
	/// <c>GetStatValue(DeteriorationRate)</c>, and <c>DeteriorationRate</c> is neither immutable nor
	/// cacheable, so <c>cacheStaleAfterTicks = -1</c> bypasses every vanilla cache: each call rebuilds a
	/// <c>StatRequest</c>, scans <c>statBases</c>, walks the comp list twice and runs all seven
	/// <c>StatPart</c>s (repeating roof, room, terrain, weather, pollution and game-condition lookups).
	/// </para>
	/// <para>
	/// The stat is a pure function of the def's base value, the thing's stuff and quality, the thing's
	/// comps, the cell context the caller already has (roofed, outdoor-temperature room, terrain) and a
	/// handful of DLC-gated map/cell conditions. The def-level parts (base value, stuff factors, multicell
	/// flag, comp-scan gate, harbinger-comp gate) are folded into flat arrays indexed by
	/// <see cref="Def.index"/>; the environment part is computed from the caller's cell arguments; the
	/// remaining vanilla parts are evaluated inline in their declared order with the same conditions and
	/// multipliers read from the live part instances. Nothing here is a per-thing cache: the arithmetic
	/// below reproduces vanilla term by term, including the order of every multiplication, so the result
	/// is bit-identical and the RNG draw in <c>TryDoDeteriorate</c> stays where it was.
	/// </para>
	/// <para>
	/// The common case - a spawned item under a roof, in a room with indoor temperature, on terrain
	/// without an extra deterioration factor - multiplies the value by zero in the environment part and
	/// every later vanilla part is a multiplier, so it returns zero before touching any table.
	/// </para>
	/// <para>
	/// Parts declared after the modelled vanilla sequence, and the uncommon cases (multi-cell defs,
	/// pawns), are replayed or deferred to vanilla so modded stat parts still work in their declared
	/// order. A part list that does not start with
	/// <c>[StatPart_Quality, StatPart_EnvironmentalEffects]</c>, or a stat that enables post-processing
	/// this rewrite does not reproduce, is refused once per process and reported through
	/// <see cref="FailReason"/>.
	/// </para>
	/// </remarks>
	/// <seealso cref="Patches.RimWorld_SteadyEnvironmentEffects_TryDoDeteriorate"/>
	/// <seealso cref="YaOptSettings.OptDeteriorationFastPath"/>
	internal static class DeteriorationFastPath
	{
		/// <summary>Slots per stuff in the quality tables: one per <see cref="QualityCategory"/>.</summary>
		private const int QualityStride = 7;

		/// <summary><c>StatPart_Quality</c> multipliers per quality category.</summary>
		private static readonly float[] QualityMultiplier = new float[QualityStride];

		/// <summary><c>StatPart_Quality</c> gain caps per quality category.</summary>
		private static readonly float[] QualityMaxGain = new float[QualityStride];

		/// <summary>Base <c>DeteriorationRate</c> per <see cref="ThingDef"/>, before stuff, comps and parts.</summary>
		private static float[] _base;

		/// <summary>
		/// Whether the def can occupy more than one cell. The environment part reads
		/// <c>thing.Position</c> while the caller's arguments describe the iterated cell, which only
		/// differs for multi-cell things; those defer to vanilla.
		/// </summary>
		private static bool[] _multiCell;

		/// <summary>
		/// Whether the def owns a comp that can change a stat, so the two comp loops can be skipped for
		/// every other def (the default hooks return the identity).
		/// </summary>
		private static bool[] _needsCompScan;

		/// <summary>
		/// Whether the def can carry <see cref="CompHarbingerTreeConsumable"/>. The near-harbinger-tree
		/// part probes every thing with <c>TryGetComp</c>; for defs without the comp this gate answers
		/// without a comp walk.
		/// </summary>
		private static bool[] _hasHarbingerComp;

		/// <summary>Stuff stat factor per stuff def, before quality variants.</summary>
		private static float[] _stuffFactor;

		/// <summary>Stuff stat offset per stuff def, before quality variants.</summary>
		private static float[] _stuffOffset;

		/// <summary>Quality-variant stuff factors, <c>[stuffIndex * 7 + quality]</c>, or null when unused.</summary>
		private static float[] _stuffFactorQuality;

		/// <summary>Quality-variant stuff offsets, <c>[stuffIndex * 7 + quality]</c>, or null when unused.</summary>
		private static float[] _stuffOffsetQuality;

		/// <summary>
		/// Parts declared after the modelled vanilla sequence, replayed in order with their own
		/// <c>TransformValue</c>. Null when the stat declares none, which keeps the vanilla case free of
		/// any per-thing request object.
		/// </summary>
		private static StatPart[] _tail;

		private static StatDef _stat;

		/// <summary>Set once the layout has been read; the def part list never changes after that.</summary>
		private static bool _layoutResolved;

		/// <summary>
		/// Why the layout was refused, or null. Surfaced in the settings window, so a player who sees the
		/// option checked but inactive gets the reason instead of a silent fallback.
		/// </summary>
		private static string _failReason;

		/// <summary><c>StatPart_Quality.applyToNegativeValues</c>.</summary>
		private static bool _qualityNegative;

		/// <summary><see cref="StatDef.applyFactorsIfNegative"/>: stuff factors also apply to a non-positive value.</summary>
		private static bool _applyFactorsIfNegative;

		private static float _envUnroofed;

		private static float _envOutdoors;

		private static float _envEdifice;

		private static bool _hasPollution;

		private static float _pollutionMultiplier;

		private static bool _hasNoxiousHaze;

		private static float _noxiousHazeMultiplier;

		private static bool _hasToxicFallout;

		private static float _toxicFalloutMultiplier;

		private static bool _hasHarbingerTree;

		private static float _harbingerTreeMultiplier;

		private static bool _hasShamblerCorpse;

		private static float _shamblerCorpseMultiplier;

		private static float _min;

		private static float _max;

		private static float _roundToFiveOver;

		private static bool _roundValue;

		/// <summary>Scenario the cached factor was read from, checked by reference each call.</summary>
		private static Scenario _scenario;

		private static float _scenarioFactor = 1f;

		private static int _thingCount = -1;

		/// <summary>
		/// Set when the loaded defs do not match what this rewrite assumes. The patch then defers to
		/// vanilla for the rest of the session instead of producing different numbers.
		/// </summary>
		private static bool _disabled;

		/// <summary>
		/// Comp type to "can change a stat". Method resolution is static, so the answer is cached for
		/// the process rather than per def, and cleared on load only because that is when the mod list
		/// may have changed underneath us.
		/// </summary>
		private static readonly Dictionary<Type, bool> CompStatContributors = new Dictionary<Type, bool>();

		static DeteriorationFastPath()
		{
			UpdateCallbackHelper.RegisterClearCacheCallback(Invalidate);
		}

		/// <summary>
		/// Drops every table so the next call rebuilds from the current defs.
		/// </summary>
		internal static void Invalidate()
		{
			_base = null;
			_multiCell = null;
			_needsCompScan = null;
			_hasHarbingerComp = null;
			_stuffFactor = null;
			_stuffOffset = null;
			_stuffFactorQuality = null;
			_stuffOffsetQuality = null;
			_thingCount = -1;
			_scenario = null;
			_scenarioFactor = 1f;
			_disabled = false;
			// The layout verdict survives: stat.parts is built while the defs load and never rebuilt,
			// so re-reading it after a reload would only repeat the same comparison.
			CompStatContributors.Clear();
		}

		/// <summary>
		/// Implements <c>SteadyEnvironmentEffects.TryDoDeteriorate</c>, including the corpse's worn
		/// apparel recursion.
		/// </summary>
		/// <returns>
		/// False when the fast path cannot run and the caller must fall through to vanilla.
		/// </returns>
		internal static bool TryDoDeteriorate(Thing t, bool roofed, bool roomUsesOutdoorTemperature,
			TerrainDef terrain)
		{
			if (!EnsureReady())
				return false;

			if (t is Corpse corpse && corpse.InnerPawn.apparel != null)
			{
				var wornApparel = corpse.InnerPawn.apparel.WornApparel;
				for (var i = 0; i < wornApparel.Count; i++)
					DeteriorateOne(wornApparel[i], roofed, roomUsesOutdoorTemperature, terrain);
			}

			DeteriorateOne(t, roofed, roomUsesOutdoorTemperature, terrain);
			return true;
		}

		/// <summary>
		/// Computes the rate for the five-argument <c>FinalDeteriorationRate</c> overload. Used by the
		/// prefix on that overload so callers that ask for the rate alone - for example Vanilla
		/// Furniture Expanded - Factory, which deteriorates the contents of an unroofed conveyor - get
		/// the table calculation instead of the full stat pipeline.
		/// </summary>
		internal static bool TryGetRate(Thing t, bool roofed, bool roomUsesOutdoorTemperature,
			TerrainDef terrain, out float rate)
		{
			rate = 0f;
			if (!EnsureReady())
				return false;
			if (!TryComputeRate(t, roofed, roomUsesOutdoorTemperature, terrain, out rate))
				return false;
#if DEBUG
			VerifyFinalRate(t, rate);
#endif
			return true;
		}

		/// <summary>
		/// Mirrors the body of <c>TryDoDeteriorate</c> for one thing: get the rate, draw with it, apply
		/// one point of damage.
		/// </summary>
		private static void DeteriorateOne(Thing t, bool roofed, bool roomUsesOutdoorTemperature,
			TerrainDef terrain)
		{
			float num;
			if (!TryComputeRate(t, roofed, roomUsesOutdoorTemperature, terrain, out num))
			{
				num = SteadyEnvironmentEffects.FinalDeteriorationRate(t, roofed,
					roomUsesOutdoorTemperature, terrain);
			}
#if DEBUG
			else
			{
				VerifyRate(t, roofed, roomUsesOutdoorTemperature, terrain, num);
			}
#endif
			if (!(num < 0.001f) && Rand.Chance(num / 36f))
			{
				SteadyEnvironmentEffects.DoDeteriorationDamage(t, t.Position, t.Map, t.IsInAnyStorage());
			}
		}

		/// <summary>
		/// Computes <c>FinalDeteriorationRate(thing, roofed, roomUsesOutdoorTemperature, terrain)</c>.
		/// </summary>
		/// <returns>
		/// False when this thing must go through vanilla instead (pawn, multi-cell def); the caller then
		/// computes the rate through vanilla as well. On true the rate is written to
		/// <paramref name="rate"/>.
		/// </returns>
		private static bool TryComputeRate(Thing t, bool roofed, bool roomUsesOutdoorTemperature,
			TerrainDef terrain, out float rate)
		{
			rate = 0f;
			var def = t.def;

			// FinalDeteriorationRate returns zero before it evaluates the stat at all.
			if (!def.CanEverDeteriorate)
				return true;

			if (t is Pawn)
				return false;

			var defIndex = def.index;
			if (_multiCell[defIndex])
				return false;

			// Spawned, roofed, indoor temperature, plain terrain: the environmental part multiplies the
			// value by zero, every later vanilla part is a multiplier, and the scenario factor, rounding
			// and clamp all keep zero at zero. With no appended part nothing else can change it.
			if (_tail == null && t.Spawned && def.deteriorateFromEnvironmentalEffects
				&& roofed && !roomUsesOutdoorTemperature
				&& (terrain == null || terrain.extraDeteriorationFactor == 0f))
				return true;

			var value = _base[defIndex];

			var hasQuality = t.TryGetQuality(out var quality);
			var qualityIndex = (int)quality;

			// StatWorker.GetValueUnfinalized, stuff branch.
			var stuff = t.Stuff;
			if (stuff != null)
			{
				var stuffIndex = stuff.index;
				if (value > 0f || _applyFactorsIfNegative)
				{
					value *= _stuffFactor[stuffIndex];
					if (hasQuality && _stuffFactorQuality != null)
						value *= _stuffFactorQuality[stuffIndex * QualityStride + qualityIndex];
				}

				value += _stuffOffset[stuffIndex];
				if (hasQuality && _stuffOffsetQuality != null)
					value += _stuffOffsetQuality[stuffIndex * QualityStride + qualityIndex];
			}

			// StatWorker.GetValueUnfinalized, comp branch: every offset first, then every factor.
			if (_needsCompScan[defIndex] && t is ThingWithComps thingWithComps)
			{
				var comps = thingWithComps.AllComps;
				for (var i = 0; i < comps.Count; i++)
					value += comps[i].GetStatOffset(_stat);
				for (var i = 0; i < comps.Count; i++)
					value *= comps[i].GetStatFactor(_stat);
			}

			// StatPart_Quality. Vanilla tests `!(val <= 0f)`, not `val > 0f`; the two differ for NaN.
			if (_qualityNegative || !(value <= 0f))
			{
				var delta = value * QualityMultiplier[qualityIndex] - value;
				delta = Mathf.Min(delta, QualityMaxGain[qualityIndex]);
				value += delta;
			}

			// StatPart_EnvironmentalEffects. ActiveFor requires Spawned and
			// deteriorateFromEnvironmentalEffects. The cell arguments describe this thing's cell for
			// single-cell defs, which is all that reaches this point.
			if (t.Spawned && def.deteriorateFromEnvironmentalEffects)
			{
				var map = t.Map;
				var env = 0f;
				if (!roofed)
					env += _envUnroofed;
				if (roomUsesOutdoorTemperature)
					env += _envOutdoors;
				if (terrain != null && terrain.extraDeteriorationFactor != 0f)
					env += terrain.extraDeteriorationFactor;
				if (!roofed)
					env *= Mathf.Lerp(1f, 5f, map.weatherManager.RainRate);
				if (SteadyEnvironmentEffects.ProtectedByEdifice(t.Position, map))
					env *= _envEdifice;

				value *= env;
				if (value == 0f && _tail == null)
					return true;
			}

			// StatPart_Pollution.
			if (_hasPollution && ModsConfig.BiotechActive && t.Spawned
				&& def.deteriorateFromEnvironmentalEffects && t.Position.IsPolluted(t.Map))
				value *= _pollutionMultiplier;

			// StatPart_NoxiousHaze.
			if (_hasNoxiousHaze && ModsConfig.BiotechActive && def.deteriorateFromEnvironmentalEffects
				&& NoxiousHazeUtility.IsExposedToNoxiousHaze(t))
				value *= _noxiousHazeMultiplier;

			// StatPart_ToxicFallout.
			if (_hasToxicFallout && def.deteriorateFromEnvironmentalEffects)
			{
				var mapHeld = t.MapHeld;
				if (mapHeld != null
					&& mapHeld.gameConditionManager.ConditionIsActive(GameConditionDefOf.ToxicFallout))
				{
					var positionHeld = t.PositionHeld;
					if (positionHeld.IsValid && !positionHeld.Roofed(mapHeld))
						value *= _toxicFalloutMultiplier;
				}
			}

			// StatPart_NearHarbingerTree.
			if (_hasHarbingerTree && _hasHarbingerComp[defIndex])
			{
				var consumable = t.TryGetComp<CompHarbingerTreeConsumable>();
				if (consumable != null && consumable.BeingConsumed)
					value *= _harbingerTreeMultiplier;
			}

			// StatPart_ShamblerCorpse.
			if (_hasShamblerCorpse && ModsConfig.AnomalyActive && t is Corpse shamblerCorpse
				&& shamblerCorpse.InnerPawn.health.hediffSet.HasHediff(HediffDefOf.ShamblerCorpse))
				value *= _shamblerCorpseMultiplier;

			// Everything a mod appended after the modelled sequence runs here, in declaration order and
			// with its own TransformValue, so its semantics are honoured without this code knowing it.
			if (_tail != null)
			{
				var request = StatRequest.For(t);
				for (var i = 0; i < _tail.Length; i++)
					_tail[i].TransformValue(request, ref value);
			}

			// StatWorker.FinalizeValue: scenario factor, five-point snap, integer snap, clamp.
			var scenario = Find.Scenario;
			if (!ReferenceEquals(scenario, _scenario))
			{
				_scenario = scenario;
				_scenarioFactor = scenario == null ? 1f : scenario.GetStatFactor(_stat);
			}

			value *= _scenarioFactor;
			if (Mathf.Abs(value) > _roundToFiveOver)
				value = Mathf.Round(value / 5f) * 5f;
			if (_roundValue)
				value = Mathf.RoundToInt(value);
			value = Mathf.Clamp(value, _min, _max);

			// FinalDeteriorationRate's genepack override, then its `num <= 0` gate.
			if (ModsConfig.BiotechActive && t is Genepack genepack && !genepack.Deteriorating)
				value = 0f;

			if (value > 0f)
				rate = value;
			return true;
		}

		private static bool EnsureReady()
		{
			if (_disabled)
				return false;

			var thingCount = DefDatabase<ThingDef>.DefCount;
			if (thingCount == 0)
				return false;

			// Before a game exists the def list is still being edited, so caching here would freeze
			// intermediate values.
			if (Current.Game == null)
				return false;

			if (_base != null && _thingCount == thingCount)
				return true;

			if (!Build(thingCount))
			{
				// A layout the fast path cannot reproduce is fixed for the process; retrying would only
				// repeat the same conclusion on every tick. A partially loaded def list leaves the
				// layout unresolved, so Build is simply tried again.
				if (_layoutResolved)
					_disabled = true;
				return false;
			}

			_thingCount = thingCount;
			return true;
		}

		private static bool Build(int thingCount)
		{
			if (!EnsureLayout())
				return false;

			var baseValues = new float[thingCount];
			var multiCell = new bool[thingCount];
			var needsCompScan = new bool[thingCount];
			var hasHarbingerComp = new bool[thingCount];
			var stuffFactor = new float[thingCount];
			var stuffOffset = new float[thingCount];
			for (var i = 0; i < stuffFactor.Length; i++)
				stuffFactor[i] = 1f;

			// A foreign patch on the base comp hooks would make the per-def gate wrong for every def,
			// because the contribution would no longer come from an override.
			var compsPatchedEverywhere = CompStatHooksPatched();
			var thingDefs = DefDatabase<ThingDef>.AllDefsListForReading;
			for (var i = 0; i < thingDefs.Count; i++)
			{
				var def = thingDefs[i];
				var index = def.index;
				if (index >= thingCount)
					continue;

				baseValues[index] = BaseValue(def.statBases, _stat);
				multiCell[index] = def.size.x > 1 || def.size.z > 1;
				needsCompScan[index] = compsPatchedEverywhere || DefHasStatComp(def);
				hasHarbingerComp[index] = _hasHarbingerTree
					&& def.HasComp<CompHarbingerTreeConsumable>();

				var stuff = def.stuffProps;
				if (stuff == null)
					continue;

				stuffFactor[index] = StatFactor(stuff.statFactors, _stat);
				stuffOffset[index] = StatOffset(stuff.statOffsets, _stat);
			}

			var stuffFactorQuality = BuildStuffQuality(thingDefs, thingCount, true, _stat);
			var stuffOffsetQuality = BuildStuffQuality(thingDefs, thingCount, false, _stat);

			// Publish the leaf arrays first: a reader that sees a non-null _base also sees every table
			// the hot path indexes alongside it.
			_stuffFactorQuality = stuffFactorQuality;
			_stuffOffsetQuality = stuffOffsetQuality;
			_stuffFactor = stuffFactor;
			_stuffOffset = stuffOffset;
			_hasHarbingerComp = hasHarbingerComp;
			_needsCompScan = needsCompScan;
			_multiCell = multiCell;
			_base = baseValues;
			return true;
		}

		/// <summary>
		/// Why the layout was refused, or null when the fast path is usable. Displayed next to the option
		/// so a player is not left guessing why an enabled patch does nothing.
		/// </summary>
		internal static string FailReason
		{
			get
			{
				EnsureLayout();
				return _failReason;
			}
		}

		/// <summary>
		/// Validates the stat once and caches the verdict for the rest of the process.
		/// </summary>
		/// <remarks>
		/// Vanilla builds <c>stat.parts</c> while the defs load and never rebuilds it afterwards; the
		/// entries are instances, so a mod cannot legitimately change the list once the game is
		/// running. Re-checking on every table rebuild would repeat the same comparison and the same log
		/// line for no benefit.
		/// </remarks>
		private static bool EnsureLayout()
		{
			if (_layoutResolved)
				return _failReason == null;

			// Defs are still loading. Leave the layout unresolved so the next call retries instead of
			// freezing a verdict derived from a half-populated database.
			if (StatDefOf.DeteriorationRate == null)
				return false;

			_layoutResolved = true;
			_stat = StatDefOf.DeteriorationRate;
			var stat = _stat;
			var parts = stat.parts;

			// A custom worker overrides GetValueUnfinalized / FinalizeValue / GetBaseValueFor. This rewrite
			// reproduces only the stock StatWorker pipeline.
			if (stat.workerClass != typeof(StatWorker))
				return Reject("uses a custom workerClass", parts);

			// The stat-level and post-processing hooks would need the full StatWorker walk this rewrite
			// replaces. minifiedThingInherits would redirect the value to a different thing entirely.
			if (stat.minifiedThingInherits
				|| stat.postProcessCurve != null
				|| (stat.postProcessStatFactors != null && stat.postProcessStatFactors.Count > 0)
				|| (stat.statFactors != null && stat.statFactors.Count > 0))
				return Reject("enables post-processing the fast path does not reproduce", parts);

			// The zero shortcuts rely on a clamped zero staying zero. A positive minValue would turn
			// zero into damage.
			if (stat.minValue > 0f)
				return Reject("has a positive minValue", parts);

			// The two modelled parts must be first: the arithmetic below computes them from tables, so
			// a part that has to see the value before them would change the result.
			if (parts == null || parts.Count < 2
				|| !(parts[0] is StatPart_Quality quality)
				|| !(parts[1] is StatPart_EnvironmentalEffects environment))
				return Reject("parts do not start with [StatPart_Quality, StatPart_EnvironmentalEffects]",
					parts);

			_qualityNegative = quality.applyToNegativeValues;
			QualityMultiplier[0] = quality.factorAwful;
			QualityMultiplier[1] = quality.factorPoor;
			QualityMultiplier[2] = quality.factorNormal;
			QualityMultiplier[3] = quality.factorGood;
			QualityMultiplier[4] = quality.factorExcellent;
			QualityMultiplier[5] = quality.factorMasterwork;
			QualityMultiplier[6] = quality.factorLegendary;
			QualityMaxGain[0] = quality.maxGainAwful;
			QualityMaxGain[1] = quality.maxGainPoor;
			QualityMaxGain[2] = quality.maxGainNormal;
			QualityMaxGain[3] = quality.maxGainGood;
			QualityMaxGain[4] = quality.maxGainExcellent;
			QualityMaxGain[5] = quality.maxGainMasterwork;
			QualityMaxGain[6] = quality.maxGainLegendary;

			_envUnroofed = environment.factorOffsetUnroofed;
			_envOutdoors = environment.factorOffsetOutdoors;
			_envEdifice = environment.protectedByEdificeFactor;

			_min = stat.minValue;
			_max = stat.maxValue;
			_roundToFiveOver = stat.roundToFiveOver;
			_roundValue = stat.roundValue;
			_applyFactorsIfNegative = stat.applyFactorsIfNegative;

			// Known optional parts are matched in their vanilla order. The order of the `is` tests is
			// what enforces it: once a part does not match the expected type at this position the index
			// stops advancing for the later types and everything from here is replayed as the tail.
			var index = 2;
			if (index < parts.Count && parts[index] is StatPart_Pollution pollution)
			{
				_hasPollution = true;
				_pollutionMultiplier = pollution.multiplier;
				index++;
			}

			if (index < parts.Count && parts[index] is StatPart_NoxiousHaze noxiousHaze)
			{
				_hasNoxiousHaze = true;
				_noxiousHazeMultiplier = noxiousHaze.multiplier;
				index++;
			}

			if (index < parts.Count && parts[index] is StatPart_ToxicFallout toxicFallout)
			{
				_hasToxicFallout = true;
				_toxicFalloutMultiplier = toxicFallout.multiplier;
				index++;
			}

			if (index < parts.Count && parts[index] is StatPart_NearHarbingerTree harbingerTree)
			{
				_hasHarbingerTree = true;
				_harbingerTreeMultiplier = harbingerTree.multiplier;
				index++;
			}

			if (index < parts.Count && parts[index] is StatPart_ShamblerCorpse shamblerCorpse)
			{
				_hasShamblerCorpse = true;
				_shamblerCorpseMultiplier = shamblerCorpse.multiplier;
				index++;
			}

			if (index < parts.Count)
			{
				_tail = new StatPart[parts.Count - index];
				for (var i = 0; i < _tail.Length; i++)
					_tail[i] = parts[i + index];
			}

			YaOptMod.Debug($"Deterioration stat layout: tail={_tail?.Length ?? 0} " +
				$"qualityNegative={_qualityNegative} pollution={_hasPollution} " +
				$"noxiousHaze={_hasNoxiousHaze} toxicFallout={_hasToxicFallout} " +
				$"harbingerTree={_hasHarbingerTree} shamblerCorpse={_hasShamblerCorpse} " +
				$"min={_min} max={_max} roundValue={_roundValue}");
			return true;
		}

		/// <summary>
		/// Records why the layout cannot be reproduced and reports it once.
		/// </summary>
		private static bool Reject(string reason, List<StatPart> parts)
		{
			_failReason = $"{nameof(StatDefOf.DeteriorationRate)}: {reason}. Parts: {DescribeParts(parts)}";
			YaOptMod.Error($"Deterioration fast path is unavailable, checked once at load. {_failReason}. " +
				"The option stays on but falls back to vanilla; nothing is recomputed for this session.");
			return false;
		}

		/// <summary>
		/// Dumps the runtime type and defining assembly of every part. A part that is declared with the
		/// expected <c>Class</c> name in XML but defined by a different assembly still loads, and then
		/// fails the <c>is</c> test, so the assembly name is what tells the two cases apart.
		/// </summary>
		private static string DescribeParts(List<StatPart> parts)
		{
			if (parts == null)
				return "<null>";

			var builder = new StringBuilder();
			builder.Append('[');
			for (var i = 0; i < parts.Count; i++)
			{
				if (i > 0)
					builder.Append(", ");

				var part = parts[i];
				if (part == null)
				{
					builder.Append("<null>");
					continue;
				}

				var type = part.GetType();
				var assembly = type.Assembly.GetName();
				builder.Append(type.FullName ?? type.Name);
				builder.Append(" @ ");
				builder.Append(assembly.Name);
				builder.Append(' ');
				builder.Append(assembly.Version);
			}

			return builder.Append(']').ToString();
		}

		/// <summary>
		/// Reproduces <c>StatWorker.GetBaseValueFor</c> for a def-level request.
		/// </summary>
		private static float BaseValue(List<StatModifier> statBases, StatDef stat)
		{
			if (statBases != null)
			{
				for (var i = 0; i < statBases.Count; i++)
				{
					if (statBases[i].stat == stat)
						return statBases[i].value;
				}
			}

			return stat.defaultBaseValue;
		}

		private static float StatFactor(List<StatModifier> modifiers, StatDef stat)
		{
			return modifiers == null ? 1f : modifiers.GetStatValueFromList(stat, 1f);
		}

		private static float StatOffset(List<StatModifier> modifiers, StatDef stat)
		{
			return modifiers == null ? 0f : modifiers.GetStatValueFromList(stat, 0f);
		}

		/// <summary>
		/// Whether any of the def's comps can change a stat. <c>ThingWithComps.InitializeComps</c>
		/// instantiates exactly one comp per <c>def.comps</c> entry and nothing else adds comps, so the
		/// comp list of a thing is a pure function of its def and this answer is exact.
		/// </summary>
		private static bool DefHasStatComp(ThingDef def)
		{
			var comps = def.comps;
			if (comps == null || comps.Count == 0)
				return false;

			for (var i = 0; i < comps.Count; i++)
			{
				if (CompCanChangeStat(comps[i]?.compClass))
					return true;
			}

			return false;
		}

		private static bool CompCanChangeStat(Type compClass)
		{
			// A def we cannot inspect keeps the vanilla scan.
			if (compClass == null)
				return true;

			if (CompStatContributors.TryGetValue(compClass, out var known))
				return known;

			var contributes = OverridesCompStatHook(compClass, nameof(ThingComp.GetStatOffset))
				|| OverridesCompStatHook(compClass, nameof(ThingComp.GetStatFactor));
			CompStatContributors[compClass] = contributes;
			return contributes;
		}

		private static bool OverridesCompStatHook(Type compClass, string methodName)
		{
			try
			{
				var method = compClass.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance, null,
					new[] { typeof(StatDef) }, null);
				return method != null && method.DeclaringType != typeof(ThingComp);
			}
			catch (AmbiguousMatchException)
			{
				return true;
			}
		}

		/// <summary>
		/// A foreign patch on the base comp hooks contributes stats without an override, which the
		/// per-def gate cannot see. Treated as "every def needs the scan".
		/// </summary>
		private static bool CompStatHooksPatched()
		{
			return PatchConflictGuard.HasForeignPatch(
					AccessTools.Method(typeof(ThingComp), nameof(ThingComp.GetStatOffset)))
				|| PatchConflictGuard.HasForeignPatch(
					AccessTools.Method(typeof(ThingComp), nameof(ThingComp.GetStatFactor)));
		}

		/// <summary>
		/// Expands a quality-variant stuff list into <c>[stuffIndex * 7 + quality]</c>, or returns
		/// null when no stuff def declares one for the stat.
		/// </summary>
		private static float[] BuildStuffQuality(List<ThingDef> thingDefs, int thingCount, bool factors,
			StatDef stat)
		{
			var any = false;
			for (var i = 0; i < thingDefs.Count; i++)
			{
				var stuff = thingDefs[i].stuffProps;
				if (stuff == null)
					continue;

				var list = factors ? stuff.statFactorsQuality : stuff.statOffsetsQuality;
				if (list != null && list.Count > 0)
				{
					any = true;
					break;
				}
			}

			if (!any)
				return null;

			var table = new float[thingCount * QualityStride];
			var fallback = factors ? 1f : 0f;
			for (var i = 0; i < table.Length; i++)
				table[i] = fallback;

			for (var i = 0; i < thingDefs.Count; i++)
			{
				var def = thingDefs[i];
				var index = def.index;
				var stuff = def.stuffProps;
				if (stuff == null || index >= thingCount)
					continue;

				var list = factors ? stuff.statFactorsQuality : stuff.statOffsetsQuality;
				if (list == null || list.Count == 0)
					continue;

				var start = index * QualityStride;
				for (var quality = 0; quality < QualityStride; quality++)
					table[start + quality] = list.GetStatValueFromList(stat, (QualityCategory)quality, fallback);
			}

			return table;
		}

#if DEBUG
		private static int _mismatches;

		/// <summary>
		/// Debug-only: recomputes the rate the way the untouched
		/// <c>SteadyEnvironmentEffects.FinalDeteriorationRate(Thing, bool, bool, TerrainDef, List&lt;string&gt;)</c>
		/// does for a null reasons list (stat value, genepack override, non-positive gate) and reports
		/// any difference.
		/// </summary>
		private static void VerifyFinalRate(Thing t, float fastRate)
		{
			try
			{
				var vanillaRate = 0f;
				if (t.def.CanEverDeteriorate)
				{
					vanillaRate = t.GetStatValue(StatDefOf.DeteriorationRate);
					if (ModsConfig.BiotechActive && t is Genepack genepack && !genepack.Deteriorating)
						vanillaRate = 0f;
					if (vanillaRate <= 0f)
						vanillaRate = 0f;
				}

				if (vanillaRate.Equals(fastRate))
					return;

				if (_mismatches++ < 20)
				{
					YaOptMod.Error($"Deterioration fast path rate mismatch for {t} ({t.def.defName}): " +
						$"fast={fastRate} vanilla={vanillaRate}");
				}
			}
			catch (Exception ex)
			{
				YaOptMod.Error($"Deterioration fast path rate verification threw: {ex}");
			}
		}

		/// <summary>
		/// Debug-only: recomputes the rate through the untouched
		/// <see cref="SteadyEnvironmentEffects.FinalDeteriorationRate(Thing, bool, bool, TerrainDef, List{string})"/>
		/// and reports any difference, so a broken equivalence shows up instead of silently changing
		/// deterioration.
		/// </summary>
		private static void VerifyRate(Thing t, bool roofed, bool roomUsesOutdoorTemperature,
			TerrainDef terrain, float fastRate)
		{
			try
			{
				var vanillaRate = SteadyEnvironmentEffects.FinalDeteriorationRate(t, roofed,
					roomUsesOutdoorTemperature, terrain);
				if (vanillaRate.Equals(fastRate))
					return;

				if (_mismatches++ < 20)
				{
					YaOptMod.Error($"Deterioration fast path mismatch for {t} ({t.def.defName}): " +
						$"fast={fastRate} vanilla={vanillaRate}");
				}
			}
			catch (Exception ex)
			{
				YaOptMod.Error($"Deterioration fast path verification threw: {ex}");
			}
		}
#endif
	}
}