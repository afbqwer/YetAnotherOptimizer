using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Answers Vanilla Expanded Framework's per-pawn scaling cache with the values a clean pawn would
	/// recompute, instead of running eight stat aggregations to arrive at the same numbers.
	/// </summary>
	/// <remarks>
	/// <para>
	/// VEF keeps one <c>CachedPawnData</c> per pawn and rebuilds it whenever it is marked dirty or the
	/// slow queue reaches it. The rebuild reads eight VEF stat defs, and each read walks the pawn's
	/// traits, hediffs, precepts, genes, life stage and gear through
	/// <c>StatWorker.GetValueUnfinalized</c>. For a pawn that carries no scaling content at all the
	/// result is the neutral set: every field a consumer reads ends up <c>0</c>, <c>1</c>,
	/// <c>false</c> or <see cref="Vector3.one" />, and the two render-curve fields end up <c>0.04</c>.
	/// </para>
	/// <para>
	/// Those eight stats have no <c>workerClass</c>, no <c>parts</c>, no <c>capacityOffsets</c> and no
	/// <c>skillNeedOffsets</c> - checked once at install, and the whole patch refuses itself when a
	/// mod adds any of them - so their value for a pawn is a closed function of the def data below.
	/// That makes "does this pawn carry scaling content" answerable with one short membership scan
	/// per list, instead of eight full stat evaluations. The tables are rebuilt when the def database
	/// changes, because a defs reload renumbers every <see cref="Def.index" />.
	/// </para>
	/// <para>
	/// The skip writes the neutral set, it never leaves a stale scaled value behind. A pawn that just
	/// lost its scaling gene is clean by this test but still carries the previous values, and the
	/// write replaces them - which is exactly what VEF's own rebuild would have produced. Vanilla's
	/// three entry guards are mirrored before the write, so a pawn that VEF would have left
	/// uncomputed stays uncomputed.
	/// </para>
	/// </remarks>
	/// <seealso cref="Patches.Compatibility.VEF.VEF_CachedPawnData_RegenerateCache"/>
	/// <seealso cref="YaOptSettings.OptVEFCleanPawnCache"/>
	internal static class VEFScalingCleanPawn
	{
		private const string CacheTypeName = "VEF.AestheticScaling.CachedPawnData";

		private const string GeneExtensionTypeName = "VEF.Genes.GeneExtension";

		/// <summary>
		/// The VEF stats <c>CachedPawnData.RegenerateCache</c> reads. VRE_HealthFromGenesScale is
		/// deliberately absent: it is only consulted when <c>percentChange</c> already exceeds 1, which
		/// a clean pawn can never produce.
		/// </summary>
		private static readonly string[] ScalingStatNames =
		{
			"VEF_BodySize_Offset",
			"VEF_CosmeticBodySize_Offset",
			"VEF_BodySize_Multiplier",
			"VEF_CosmeticBodySize_Multiplier",
			"VEF_HeadSize_Cosmetic",
			"VEF_PawnRenderPosOffset",
			"VEF_FoodCapacityMultiplier",
			"VEF_GrowthPointMultiplier"
		};

		/// <summary>
		/// The base value each of <see cref="ScalingStatNames" /> must report for a pawn with no
		/// contributions. The neutral write below is only correct while these hold, so a def that
		/// another mod re-bases refuses the patch instead of writing a wrong value.
		/// </summary>
		private static readonly float[] ExpectedNeutralDefaults = { 0f, 0f, 1f, 1f, 1f, 0f, 1f, 1f };

		private const string HarmonyIdPrefix = "YetAnotherOptimizer";

		/// <summary>
		/// Every <c>CachedPawnData</c> member the neutral write touches, in the same order as the field
		/// lookups in <see cref="TryInit" />, so a missing one can be named instead of numbered.
		/// </summary>
		private static readonly string[] CacheFieldNames =
		{
			"pawn",
			"computed",
			"cacheCanBeRecalculated",
			"totalSize",
			"bodySizeOffset",
			"headPositionMultiplier",
			"percentChange",
			"quadraticChange",
			"cubicChange",
			"renderCacheOff",
			"bodyRenderSize",
			"headRenderSize",
			"renderPosOffset",
			"vCosmeticScale",
			"isHumanlike",
			"scalesRender",
			"healthMultiplier",
			"foodCapacityMult",
			"growthPointMultiplier"
		};

		private static readonly string[] GeneExtensionFieldNames =
		{
			"bodyScaleFactorsPerLifestages",
			"sizeByAge",
			"renderCacheOff"
		};

		private static Type _geneExtensionType;

		private static StatDef[] _stats;

		/// <summary>Reads VEF's <c>pawn</c> field. Compiled once, because the type is resolved by name.</summary>
		private static Func<object, Pawn> _getPawn;

		private static Func<bool> _canRecalculate;

		/// <summary>
		/// Writes the whole neutral set in one compiled block. One call instead of seventeen reflected
		/// field writes, which is what makes the short circuit cheaper than the rebuild it replaces.
		/// </summary>
		private static Action<object, float, bool> _writeNeutral;

		private static FieldInfo _geneScalePerLifestageField;

		private static FieldInfo _geneSizeByAgeField;

		private static FieldInfo _geneRenderCacheOffField;

		/// <summary>True once the type, the delegates and the stat defs are resolved.</summary>
		private static bool _ready;

		/// <summary>
		/// True when the closed-source assumption does not hold for this install. It latches
		/// <see cref="TryInit" /> off; a refusal recorded by <see cref="HasCompetingPatches" /> sets it
		/// too, but that refusal is re-evaluated on every patch pass anyway.
		/// </summary>
		private static bool _unsupported;

		private static bool _tablesBuilt;

		/// <summary>Keeps a predicate failure to one log line rather than one per rebuild.</summary>
		private static bool _warnedFailure;

		/// <summary>
		/// Number of rebuilds answered without running VEF's body. Only read for the periodic debug
		/// line, so the increment is the entire cost.
		/// </summary>
		private static int _skipCount;

		private static bool[] _geneTable;

		private static bool[] _hediffTable;

		private static bool[] _preceptTable;

		private static bool[] _traitTable;

		/// <summary>ThingDefs that are races with scaling stat bases, or gear with scaling equipment offsets.</summary>
		private static bool[] _thingTable;

		private static bool[] _lifeStageTable;

		/// <summary>InspirationDefs whose stat offsets or factors name a scaling stat.</summary>
		private static bool[] _inspirationTable;

		private static bool[] _weaponTraitTable;

		static VEFScalingCleanPawn()
		{
			UpdateCallbackHelper.RegisterClearCacheCallback(ClearTables);
		}

		/// <summary>
		/// Resolves the VEF members and compiles the accessors. Idempotent; returns false when VEF is
		/// absent or its cache shape changed, in which case the patch must not install.
		/// </summary>
		internal static bool TryInit()
		{
			if (_ready)
				return true;
			if (_unsupported)
				return false;

			var type = TypeLookup.Get(CacheTypeName);
			if (type == null)
			{
				// Enabled already implies ModLister reports VEF as active, so a miss here is either a
				// renamed type or VEF's assembly not being visible, not "VEF is not installed".
				Refuse("VEF.Genes.CachedPawnData cannot be resolved even though VEF is active");
				return false;
			}

			var pawn = AccessTools.Field(type, "pawn");
			var computed = AccessTools.Field(type, "computed");
			var canRecalculate = AccessTools.Field(type, "cacheCanBeRecalculated");
			var totalSize = AccessTools.Field(type, "totalSize");
			var bodySizeOffset = AccessTools.Field(type, "bodySizeOffset");
			var headPositionMultiplier = AccessTools.Field(type, "headPositionMultiplier");
			var percentChange = AccessTools.Field(type, "percentChange");
			var quadraticChange = AccessTools.Field(type, "quadraticChange");
			var cubicChange = AccessTools.Field(type, "cubicChange");
			var renderCacheOff = AccessTools.Field(type, "renderCacheOff");
			var bodyRenderSize = AccessTools.Field(type, "bodyRenderSize");
			var headRenderSize = AccessTools.Field(type, "headRenderSize");
			var renderPosOffset = AccessTools.Field(type, "renderPosOffset");
			var vCosmeticScale = AccessTools.Field(type, "vCosmeticScale");
			var isHumanlike = AccessTools.Field(type, "isHumanlike");
			var scalesRender = AccessTools.Field(type, "scalesRender");
			var healthMultiplier = AccessTools.Field(type, "healthMultiplier");
			var foodCapacityMult = AccessTools.Field(type, "foodCapacityMult");
			var growthPointMultiplier = AccessTools.Field(type, "growthPointMultiplier");

			var requiredFields = new List<FieldInfo>(19)
			{
				pawn, computed, canRecalculate, totalSize, bodySizeOffset, headPositionMultiplier,
				percentChange, quadraticChange, cubicChange, renderCacheOff, bodyRenderSize, headRenderSize,
				renderPosOffset, vCosmeticScale, isHumanlike, scalesRender, healthMultiplier,
				foodCapacityMult, growthPointMultiplier
			};
			var missing = MissingNames(CacheFieldNames, requiredFields);
			if (missing != null)
			{
				Refuse("CachedPawnData lost " + missing);
				return false;
			}

			var statProblems = new List<string>(8);
			var stats = ResolveStats(statProblems);
			if (stats == null)
			{
				Refuse(string.Join("; ", statProblems));
				return false;
			}

			_geneExtensionType = TypeLookup.Get(GeneExtensionTypeName);
			if (_geneExtensionType == null)
			{
				Refuse("VEF.Genes.GeneExtension is missing, so the gene-authored scaling paths cannot be " +
					"covered");
				return false;
			}

			_geneScalePerLifestageField = AccessTools.Field(_geneExtensionType, "bodyScaleFactorsPerLifestages");
			_geneSizeByAgeField = AccessTools.Field(_geneExtensionType, "sizeByAge");
			_geneRenderCacheOffField = AccessTools.Field(_geneExtensionType, "renderCacheOff");
			var missingExtensionFields = MissingNames(GeneExtensionFieldNames, new List<FieldInfo>(3)
			{
				_geneScalePerLifestageField, _geneSizeByAgeField, _geneRenderCacheOffField
			});
			if (missingExtensionFields != null)
			{
				Refuse("GeneExtension lost " + missingExtensionFields);
				return false;
			}

			_stats = stats;

			try
			{
				_getPawn = BuildPawnReader(type, pawn);
				_canRecalculate = BuildStaticBoolReader(canRecalculate);
				_writeNeutral = BuildNeutralWriter(type, computed, totalSize, bodySizeOffset,
					headPositionMultiplier, percentChange, quadraticChange, cubicChange, renderCacheOff,
					bodyRenderSize, headRenderSize, renderPosOffset, vCosmeticScale, isHumanlike, scalesRender,
					healthMultiplier, foodCapacityMult, growthPointMultiplier);
			}
			catch (Exception ex)
			{
				Refuse("the field accessors could not be compiled (" + ex.GetType().Name + ": " +
					ex.Message + ")");
				return false;
			}

			if (_getPawn == null || _canRecalculate == null || _writeNeutral == null)
			{
				Refuse("the field accessors came out empty");
				return false;
			}

			_ready = true;

			// One line on success too: without it a wrong type name or a changed shape is only
			// noticeable by the absence of a warning.
			YaOptMod.Log("VEF clean-pawn short circuit installed; clean pawns skip the scaling rebuild.");
			EnsureTables();
			return true;
		}

		/// <summary>
		/// Builds the def tables ahead of the first rebuild. Called from the patch pass, where the def
		/// database is loaded, so the first tick never pays for it.
		/// </summary>
		internal static void Prewarm()
		{
			// Gate on Enabled first. Without VEF the option is off, and TryInit would otherwise log a
			// warning that opens with "even though VEF is active" and park a skip reason on a row the
			// settings page never draws.
			if (YaOptGlobal.Settings?.OptVEFCleanPawnCache?.Enabled != true)
				return;
			if (TryInit())
				EnsureTables();
		}

		/// <summary>
		/// Whether VEF's rebuild can be replaced by the neutral write for this cache instance.
		/// </summary>
		/// <remarks>
		/// The three checks VEF runs before its own body are mirrored first. Skipping past one of them
		/// would set <c>computed</c> on a pawn VEF deliberately left uncomputed, which is a state
		/// difference this patch has no reason to introduce.
		/// </remarks>
		internal static bool TryShortCircuit(object cache)
		{
			if (!_ready)
				return false;

			var pawn = _getPawn(cache);
			if (pawn == null)
				return false;
			if (!_canRecalculate())
				return false;
			if (Scribe.mode == LoadSaveMode.LoadingVars)
				return false;

			try
			{
				if ((pawn.needs == null && !pawn.Dead) || !IsClean(pawn))
					return false;

				var race = pawn.RaceProps;
				if (race == null)
					return false;

				var bodySize = race.baseBodySize * pawn.ageTracker.CurLifeStage.bodySizeFactor;
				if (bodySize <= 0f)
					return false;

				// Reproduce the two clamps RegenerateCache applies to totalSize, so the value written here
				// is the value the rebuild would have stored.
				var total = bodySize;
				if ((int)pawn.DevelopmentalStage < 4)
					total = Mathf.Clamp(total, 0.05f, 0.24f);
				else if (total < 0.1f)
					total = 0.1f;

				_writeNeutral(cache, total, race.Humanlike);

				// Reports itself every 1024 skips, and only when debug logging is on, so the counter
				// itself is the whole overhead and a session can still be confirmed to be skipping.
				_skipCount++;
				if ((_skipCount & 1023) == 0)
					YaOptMod.Debug("VEF clean-pawn short circuit skipped " + _skipCount + " rebuilds.");

				return true;
			}
			catch (Exception ex)
			{
				// A failing predicate must cost one vanilla rebuild, never the frame.
				if (!_warnedFailure)
				{
					_warnedFailure = true;
					YaOptMod.Warning("VEF clean-pawn short circuit failed: " + ex.Message +
						" A failing predicate falls back to the vanilla rebuild for that call.");
				}

				return false;
			}
		}

		/// <summary>
		/// Whether the pawn carries no content that could move any of the eight scaling stats.
		/// </summary>
		/// <remarks>
		/// Every list below is one of the sources <c>StatWorker.GetValueUnfinalized</c> reads for a
		/// pawn, plus the three gene-authored paths that skip stats entirely. A source that cannot be
		/// enumerated (an unregistered def, a table that has not been built) answers "not clean".
		/// </remarks>
		private static bool IsClean(Pawn pawn)
		{
			if (!EnsureTables())
				return false;

			if (DefHits(_thingTable, pawn.def))
				return false;

			if (DefHits(_lifeStageTable, pawn.ageTracker.CurLifeStage))
				return false;

			// Not gated on BiotechActive: VEF reads the gene list unconditionally for its own
			// GeneExtension paths, so a gene that is present always has to be looked at.
			if (pawn.genes != null)
			{
				var genes = pawn.genes.GenesListForReading;
				for (var i = 0; i < genes.Count; i++)
				{
					if (genes[i].Active && DefHits(_geneTable, genes[i].def))
						return false;
				}
			}

			var hediffs = pawn.health.hediffSet.hediffs;
			for (var i = 0; i < hediffs.Count; i++)
			{
				if (DefHits(_hediffTable, hediffs[i].def))
					return false;
			}

			if (pawn.story?.traits != null)
			{
				var traits = pawn.story.traits.allTraits;
				for (var i = 0; i < traits.Count; i++)
				{
					if (DefHits(_traitTable, traits[i].def))
						return false;
				}
			}

			if (pawn.apparel != null)
			{
				var worn = pawn.apparel.WornApparel;
				for (var i = 0; i < worn.Count; i++)
				{
					if (DefHits(_thingTable, worn[i].def))
						return false;
				}
			}

			var primary = pawn.equipment?.Primary;
			if (primary != null)
			{
				if (DefHits(_thingTable, primary.def))
					return false;

				// A bladelink weapon's traits add their own equipment offsets on top of the weapon's.
				var linked = primary.TryGetComp<CompBladelinkWeapon>();
				if (linked != null)
				{
					var linkedTraits = linked.TraitsListForReading;
					for (var i = 0; i < linkedTraits.Count; i++)
					{
						if (DefHits(_weaponTraitTable, linkedTraits[i]))
							return false;
					}
				}
			}

			if (pawn.Ideo != null)
			{
				var precepts = pawn.Ideo.PreceptsListForReading;
				for (var i = 0; i < precepts.Count; i++)
				{
					if (DefHits(_preceptTable, precepts[i].def))
						return false;
				}
			}

			// The last pawn source GetValueUnfinalized reads, and the easiest one to forget: an active
			// inspiration adds its own offsets and factors.
			if (pawn.Inspired && DefHits(_inspirationTable, pawn.InspirationDef))
				return false;

			return true;
		}

		private static bool EnsureTables()
		{
			if (_tablesBuilt)
				return true;

			// DefCount is zero before the def database has been loaded, and building then would size
			// every array to zero.
			if (DefDatabase<GeneDef>.DefCount == 0 || DefDatabase<ThingDef>.DefCount == 0)
				return false;

			try
			{
				BuildTables();
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("VEF clean-pawn short circuit could not build its def tables: " + ex.Message);
				_tablesBuilt = false;
				return false;
			}

			return _tablesBuilt;
		}

		private static void BuildTables()
		{
			_geneTable = BuildTable(DefDatabase<GeneDef>.AllDefsListForReading, GeneContributes);
			_hediffTable = BuildTable(DefDatabase<HediffDef>.AllDefsListForReading, HediffContributes);
			_preceptTable = BuildTable(DefDatabase<PreceptDef>.AllDefsListForReading, PreceptContributes);
			_traitTable = BuildTable(DefDatabase<TraitDef>.AllDefsListForReading, TraitContributes);
			_thingTable = BuildTable(DefDatabase<ThingDef>.AllDefsListForReading, ThingContributes);
			_lifeStageTable = BuildTable(DefDatabase<LifeStageDef>.AllDefsListForReading, LifeStageContributes);
			_inspirationTable =
				BuildTable(DefDatabase<InspirationDef>.AllDefsListForReading, InspirationContributes);
			_weaponTraitTable =
				BuildTable(DefDatabase<WeaponTraitDef>.AllDefsListForReading, WeaponTraitContributes);

			_tablesBuilt = true;

			YaOptMod.Debug("VEF clean-pawn tables: genes " + _geneTable.Length + ", hediffs " +
				_hediffTable.Length + ", precepts " + _preceptTable.Length + ", traits " + _traitTable.Length +
				", things " + _thingTable.Length + ", lifestages " + _lifeStageTable.Length +
				", weapon traits " + _weaponTraitTable.Length + ", inspirations " +
				_inspirationTable.Length);
		}

		private static bool[] BuildTable<T>(List<T> defs, Func<T, bool> contributes) where T : Def
		{
			var table = new bool[DefDatabase<T>.DefCount];
			for (var i = 0; i < defs.Count; i++)
			{
				var def = defs[i];
				var index = def.index;
				if (index < table.Length)
					table[index] = contributes(def);
			}

			return table;
		}

		private static bool GeneContributes(GeneDef def)
		{
			if (Mentions(def.statOffsets) || Mentions(def.statFactors))
				return true;

			var affecters = def.conditionalStatAffecters;
			if (affecters != null)
			{
				for (var i = 0; i < affecters.Count; i++)
				{
					if (Mentions(affecters[i].statOffsets) || Mentions(affecters[i].statFactors))
						return true;
				}
			}

			return GeneExtensionContributes(def);
		}

		/// <summary>
		/// The gene-authored paths: per-lifestage body scale, size-by-age growth and the render-cache
		/// opt-out. None of them is expressed as a stat, so none of them shows up in a stat offset list.
		/// </summary>
		private static bool GeneExtensionContributes(GeneDef def)
		{
			var extensions = def.modExtensions;
			if (extensions == null)
				return false;

			for (var i = 0; i < extensions.Count; i++)
			{
				var extension = extensions[i];
				if (extension == null || extension.GetType() != _geneExtensionType)
					continue;

				var perLifestage = _geneScalePerLifestageField.GetValue(extension) as IDictionary;
				if (perLifestage != null && perLifestage.Count > 0)
					return true;

				if (_geneSizeByAgeField.GetValue(extension) != null)
					return true;

				if (_geneRenderCacheOffField.GetValue(extension) is bool off && off)
					return true;
			}

			return false;
		}

		private static bool HediffContributes(HediffDef def)
		{
			var stages = def.stages;
			if (stages == null)
				return false;

			for (var i = 0; i < stages.Count; i++)
			{
				var stage = stages[i];
				if (Mentions(stage.statOffsets) || Mentions(stage.statFactors) ||
					MentionsBySeverity(stage.statOffsetsBySeverity) ||
					MentionsBySeverity(stage.statFactorsBySeverity))
					return true;
			}

			return false;
		}

		private static bool PreceptContributes(PreceptDef def)
		{
			if (Mentions(def.statOffsets) || Mentions(def.statFactors))
				return true;

			var affecters = def.conditionalStatAffecters;
			if (affecters != null)
			{
				for (var i = 0; i < affecters.Count; i++)
				{
					if (Mentions(affecters[i].statOffsets) || Mentions(affecters[i].statFactors))
						return true;
				}
			}

			var effects = def.roleEffects;
			if (effects == null)
				return false;

			for (var i = 0; i < effects.Count; i++)
			{
				if (effects[i] is RoleEffect_PawnStatModifier modifier && IsScalingStat(modifier.statDef))
					return true;
			}

			return false;
		}

		private static bool TraitContributes(TraitDef def)
		{
			var degrees = def.degreeDatas;
			if (degrees == null)
				return false;

			for (var i = 0; i < degrees.Count; i++)
			{
				if (Mentions(degrees[i].statOffsets) || Mentions(degrees[i].statFactors))
					return true;
			}

			return false;
		}

		/// <summary>
		/// A thing contributes either as a race (its <c>statBases</c> feed every pawn stat) or as worn
		/// or held gear (its <c>equippedStatOffsets</c> feed <c>StatWorker.StatOffsetFromGear</c>).
		/// </summary>
		private static bool ThingContributes(ThingDef def)
		{
			return Mentions(def.statBases) || Mentions(def.equippedStatOffsets);
		}

		private static bool LifeStageContributes(LifeStageDef def)
		{
			return Mentions(def.statOffsets) || Mentions(def.statFactors);
		}

		private static bool InspirationContributes(InspirationDef def)
		{
			return Mentions(def.statOffsets) || Mentions(def.statFactors);
		}

		private static bool WeaponTraitContributes(WeaponTraitDef def)
		{
			return Mentions(def.equippedStatOffsets);
		}

		private static bool Mentions(List<StatModifier> mods)
		{
			if (mods == null)
				return false;

			for (var i = 0; i < mods.Count; i++)
			{
				if (IsScalingStat(mods[i].stat))
					return true;
			}

			return false;
		}

		private static bool MentionsBySeverity(List<StatModifierBySeverity> mods)
		{
			if (mods == null)
				return false;

			for (var i = 0; i < mods.Count; i++)
			{
				if (IsScalingStat(mods[i].stat))
					return true;
			}

			return false;
		}

		private static bool IsScalingStat(StatDef stat)
		{
			if (stat == null)
				return false;

			var stats = _stats;
			for (var i = 0; i < stats.Length; i++)
			{
				if (ReferenceEquals(stats[i], stat))
					return true;
			}

			return false;
		}

		private static bool DefHits(bool[] table, Def def)
		{
			if (def == null)
				return true;

			var index = def.index;
			// ushort.MaxValue marks a def that was never registered, which the tables cannot describe.
			if (index == ushort.MaxValue)
				return true;

			// A def that was never registered has no index this table could describe.
			return index >= table.Length || table[index];
		}

		/// <summary>
		/// Resolves the eight stats and refuses the whole patch when a mod has given one of them a stat
		/// part, a worker, a capacity offset or a skill offset - any of which would break the
		/// "closed source" premise this predicate rests on.
		/// </summary>
		private static StatDef[] ResolveStats(List<string> details)
		{
			var stats = new StatDef[ScalingStatNames.Length];
			var failed = false;
			for (var i = 0; i < ScalingStatNames.Length; i++)
			{
				var stat = DefDatabase<StatDef>.GetNamedSilentFail(ScalingStatNames[i]);
				if (stat == null)
				{
					details.Add(ScalingStatNames[i] + " is missing");
					failed = true;
					continue;
				}

				if (stat.workerClass != null && stat.workerClass != typeof(StatWorker))
				{
					details.Add(stat.defName + " uses a custom stat worker");
					failed = true;
					continue;
				}

				if (!stat.parts.NullOrEmpty())
				{
					details.Add(stat.defName + " carries stat parts");
					failed = true;
					continue;
				}

				if (stat.capacityOffsets != null || stat.skillNeedOffsets != null)
				{
					details.Add(stat.defName + " reads capacities or skills");
					failed = true;
					continue;
				}

				// A non-zero noSkillOffset lands on every animal, which has no skill tracker.
				if (stat.noSkillOffset != 0f)
				{
					details.Add(stat.defName + " adds a no-skill offset");
					failed = true;
					continue;
				}

				// Every remaining stat-level field GetValueUnfinalized or FinalizeValue consults for a
				// thing: any of them turns the neutral default into something else, so none may be set.
				if (!stat.statFactors.NullOrEmpty())
				{
					details.Add(stat.defName + " multiplies by other stats");
					failed = true;
					continue;
				}

				if (!stat.skillNeedFactors.NullOrEmpty())
				{
					details.Add(stat.defName + " uses skill-need factors");
					failed = true;
					continue;
				}

				if (stat.noSkillFactor != 1f)
				{
					details.Add(stat.defName + " adds a no-skill factor");
					failed = true;
					continue;
				}

				if (!stat.capacityFactors.NullOrEmpty())
				{
					details.Add(stat.defName + " reads capacity factors");
					failed = true;
					continue;
				}

				if (stat.postProcessCurve != null)
				{
					details.Add(stat.defName + " carries a post-process curve");
					failed = true;
					continue;
				}

				if (!stat.postProcessStatFactors.NullOrEmpty())
				{
					details.Add(stat.defName + " post-processes by other stats");
					failed = true;
					continue;
				}

				if (stat.defaultBaseValue != ExpectedNeutralDefaults[i])
				{
					details.Add(stat.defName + " has base value " + stat.defaultBaseValue + " instead of " +
						ExpectedNeutralDefaults[i]);
					failed = true;
					continue;
				}

				stats[i] = stat;
			}

			return failed ? null : stats;
		}

		/// <summary>
		/// Records why this option cannot run for the session: one warning carrying every reason found,
		/// and the same text stored on the option so the settings page shows it under the toggle.
		/// </summary>
		private static void Refuse(string reason)
		{
			_unsupported = true;
			YaOptMod.Warning("VEF clean-pawn short circuit inactive for this session: " + reason);

			var option = YaOptGlobal.Settings?.OptVEFCleanPawnCache;
			if (option != null)
				option.RuntimeSkipReason = "YaOpt.Setting.Option.VEFCleanPawnCache.Skip".Translate(reason);
		}

		/// <summary>
		/// Refuses when another mod already prefixes or postfixes <c>RegenerateCache</c>.
		/// </summary>
		/// <remarks>
		/// A skipped body still runs every postfix, on the state we just wrote instead of on one VEF
		/// computed. An unrelated postfix therefore reads a cache it did not expect to see, and with two
		/// prefixes the order between them is decided by install order alone. Both features can only be
		/// faithful one at a time, so this one stands down and names the holder.
		/// A transpiler is harmless here: it only rewrites the body, which is either run whole or
		/// skipped whole.
		/// </remarks>
		internal static bool HasCompetingPatches(MethodBase target)
		{
			var info = Harmony.GetPatchInfo(target);
			if (info == null)
				return false;

			var owner = CompetingOwner(info.Prefixes) ?? CompetingOwner(info.Postfixes);
			if (owner == null)
				return false;

			Refuse("another mod already patches RegenerateCache (" + owner + ")");
			return true;
		}

		private static string CompetingOwner(ReadOnlyCollection<Patch> patches)
		{
			if (patches == null)
				return null;

			for (var i = 0; i < patches.Count; i++)
			{
				var owner = patches[i].owner;
				if (owner != null && !owner.StartsWith(HarmonyIdPrefix, StringComparison.Ordinal))
					return owner;
			}

			return null;
		}

		/// <summary>
		/// Names every looked-up member that did not resolve, or null when all of them did.
		/// </summary>
		private static string MissingNames(string[] names, List<FieldInfo> fields)
		{
			var missing = new List<string>(names.Length);
			for (var i = 0; i < names.Length; i++)
			{
				if (fields[i] == null)
					missing.Add(names[i]);
			}

			return missing.Count == 0 ? null : string.Join(", ", missing);
		}

		private static void ClearTables()
		{
			_tablesBuilt = false;
			_geneTable = null;
			_hediffTable = null;
			_preceptTable = null;
			_traitTable = null;
			_thingTable = null;
			_lifeStageTable = null;
			_inspirationTable = null;
			_weaponTraitTable = null;
		}

		private static Func<object, Pawn> BuildPawnReader(Type type, FieldInfo field)
		{
			var instance = Expression.Parameter(typeof(object), "instance");
			var access = Expression.Field(Expression.Convert(instance, type), field);
			return Expression.Lambda<Func<object, Pawn>>(access, instance).Compile();
		}

		private static Func<bool> BuildStaticBoolReader(FieldInfo field)
		{
			return Expression.Lambda<Func<bool>>(Expression.Field(null, field)).Compile();
		}

		private static Action<object, float, bool> BuildNeutralWriter(Type type, FieldInfo computed,
			FieldInfo totalSize,
			FieldInfo bodySizeOffset, FieldInfo headPositionMultiplier, FieldInfo percentChange,
			FieldInfo quadraticChange, FieldInfo cubicChange, FieldInfo renderCacheOff,
			FieldInfo bodyRenderSize, FieldInfo headRenderSize, FieldInfo renderPosOffset,
			FieldInfo vCosmeticScale, FieldInfo isHumanlike, FieldInfo scalesRender,
			FieldInfo healthMultiplier, FieldInfo foodCapacityMult, FieldInfo growthPointMultiplier)
		{
			var instance = Expression.Parameter(typeof(object), "instance");
			var total = Expression.Parameter(typeof(float), "totalSize");
			var humanlike = Expression.Parameter(typeof(bool), "isHumanlike");
			var body = Expression.Convert(instance, type);

			var writes = new List<Expression>(17)
			{
				// totalSize is the clamped base body size, the value RegenerateCache stores there.
				Assign(body, totalSize, total),
				Assign(body, bodySizeOffset, Expression.Constant(0f, typeof(float))),
				Assign(body, headPositionMultiplier, Expression.Constant(1f, typeof(float))),
				Assign(body, percentChange, Expression.Constant(1f, typeof(float))),
				// Both render-curve fields are written by the rebuild even when nothing scaled; they are
				// never read anywhere in VEF, but the stored state stays identical to a real rebuild.
				Assign(body, quadraticChange, Expression.Constant(0.04f, typeof(float))),
				Assign(body, cubicChange, Expression.Constant(0.04f, typeof(float))),
				Assign(body, renderCacheOff, Expression.Constant(false, typeof(bool))),
				Assign(body, bodyRenderSize, Expression.Constant(1f, typeof(float))),
				Assign(body, headRenderSize, Expression.Constant(1f, typeof(float))),
				Assign(body, renderPosOffset, Expression.Constant(0f, typeof(float))),
				Assign(body, vCosmeticScale, Expression.Constant(Vector3.one, typeof(Vector3))),
				Assign(body, isHumanlike, humanlike),
				Assign(body, scalesRender, Expression.Constant(false, typeof(bool))),
				Assign(body, healthMultiplier, Expression.Constant(1f, typeof(float))),
				Assign(body, foodCapacityMult, Expression.Constant(1f, typeof(float))),
				Assign(body, growthPointMultiplier, Expression.Constant(1f, typeof(float)))
			};

			// computed last: every reader sees either the old state or the whole neutral set.
			writes.Add(Assign(body, computed, Expression.Constant(true, typeof(bool))));

			// Explicit void block: the assignments must not be mistaken for a return value.
			return Expression.Lambda<Action<object, float, bool>>(Expression.Block(typeof(void), writes),
				instance, total, humanlike).Compile();
		}

		private static Expression Assign(Expression body, FieldInfo field, Expression value)
		{
			return Expression.Assign(Expression.Field(body, field), value);
		}
	}
}
