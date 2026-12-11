namespace YaOpt.Helpers
{
	/// <summary>
	/// How a capability shared with another mod relates to it.
	/// </summary>
	internal enum DuplicateRelation
	{
		/// <summary>The same feature implemented twice; exactly one side may run.</summary>
		Duplicate,

		/// <summary>Different features that happen to patch the same method; never arbitrated.</summary>
		Trample,

		/// <summary>The foreign mod already steps aside at runtime; nothing to switch off.</summary>
		Yielded
	}

	/// <summary>
	/// Who holds a capability. <see cref="Contested"/> means both sides run and we do not pretend
	/// otherwise.
	/// </summary>
	internal enum DuplicateOwner
	{
		Self = 0,
		Foreign = 1,
		Contested = 2
	}

	/// <summary>
	/// One shared capability: our option, the foreign switch behind it, and the verdict that decides
	/// who runs. Every row carries the evidence for the verdict; a row without a reason does not belong
	/// in this table.
	/// </summary>
	internal sealed class DuplicateCapability
	{
		/// <summary>Stable id, also the persistence key for the player's choice.</summary>
		internal string Name;

		/// <summary>YaOpt setting id, or empty when YaOpt has no patch for this capability.</summary>
		internal string SelfSettingId;

		/// <summary>Where our implementation sits, shown in the dialog.</summary>
		internal string SelfPatch;

		/// <summary>Our parameters in words, e.g. tick cadence and what the off-ticks do.</summary>
		internal string SelfParameters;

		/// <summary>Target method both sides touch, shown in the dialog.</summary>
		internal string Target;

		/// <summary>Foreign settings field, or empty when the foreign side has no single switch.</summary>
		internal string ForeignField;

		/// <summary>Foreign feature name, shown in the dialog.</summary>
		internal string ForeignFeature;

		/// <summary>Foreign parameters in words.</summary>
		internal string ForeignParameters;

		internal DuplicateRelation Relation;

		internal DuplicateOwner DefaultOwner;

		/// <summary>
		/// True only when <see cref="ForeignField"/> drives this capability and nothing else. A field
		/// that gates several features can never be switched off automatically.
		/// </summary>
		internal bool Surgical;

		/// <summary>
		/// True for rows that are registered for the record but must never change any state. The two
		/// rows here are paths whose own install-time guards already step aside; touching them would
		/// alter behaviour that is deliberately left alone.
		/// </summary>
		internal bool ReportOnly;

		/// <summary>Why the default owner was chosen; quoted in the dialog and in this file's table.</summary>
		internal string Rationale;
	}

	/// <summary>
	/// The shared-capability table. Order is the order the dialog asks in.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Default is <see cref="DuplicateOwner.Self"/> - our implementation runs - except for two classes:
	/// E1, where the foreign mod unpatchs us at runtime, and E2, where its switch cannot be turned off
	/// surgically. Reading a row: the verdict is justified by a concrete difference in coverage,
	/// parameters or invalidation, never by "ours is better".
	/// </para>
	/// <para>
	/// GPP line references are to the 1.7 decompile kept under
	/// <c>.analysis/conflict-auto-resolve-2026-12-11/gpp-decomp</c>.
	/// </para>
	/// </remarks>
	internal static class ForeignDuplicateRegistry
	{
		internal static readonly DuplicateCapability[] Capabilities =
		{
			new DuplicateCapability
			{
				Name = "bed.usable-check",
				SelfSettingId = "OptBedThrottle",
				SelfPatch = "Patches/RimWorld_Toils_Bed_BedNoLongerUsable.Prefix",
				SelfParameters = "every 15 ticks the vanilla body runs; the other 14 ticks answer from CanUseBedNowLight",
				Target = "RimWorld.Toils_Bed.BedNoLongerUsable",
				ForeignField = "bedUsableRate",
				ForeignFeature = "bed usable-rate throttle (60 ticks)",
				ForeignParameters = "every 60 ticks; seven state setters invalidate it immediately",
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Foreign,
				Surgical = true,
				Rationale = "E1: GPP strips our patch at load and every 250 ticks (GppBedUsableRate.cs:301). " +
					"Its 60-tick answer is never stale because ForceAddPawn, ForceRemovePawn, Medical, " +
					"ForOwnerType, ForPrisoners, Forbidden and SetGuestStatus all invalidate it " +
					"(GppBedUsableRate.cs:239-245), while our 14 off-ticks return an approximation " +
					"(CanUseBedNowLight) instead of the vanilla answer."
			},
			new DuplicateCapability
			{
				Name = "meditation.tick",
				SelfSettingId = "OptMeditationTick",
				SelfPatch = "Patches/RimWorld_JobDriver_Meditate_MeditationTick",
				SelfParameters = "every 100 ticks, with 0.018, comfort and psyfocus scaled by RATIO=100",
				Target = "RimWorld.JobDriver_Meditate.MeditationTick",
				ForeignField = "meditationRate",
				ForeignFeature = "meditation rate throttle (60 ticks)",
				ForeignParameters = "every 60 ticks, scaling the same values",
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Foreign,
				Surgical = true,
				Rationale = "E1: GPP strips our patch at load and every 250 ticks (GppMeditationRate.cs:440). " +
					"Same scaling technique on both sides, but 60 < 100, so an interrupted meditation " +
					"loses less progress under GPP."
			},
			new DuplicateCapability
			{
				Name = "laydown.override-check",
				SelfSettingId = string.Empty,
				SelfPatch = string.Empty,
				SelfParameters = string.Empty,
				Target = "RimWorld.Toils_LayDown (laying-down toil)",
				ForeignField = "layDownOverrideRate",
				ForeignFeature = "laying-down override check (60 ticks)",
				ForeignParameters = "every 60 ticks",
				Relation = DuplicateRelation.Trample,
				DefaultOwner = DuplicateOwner.Foreign,
				Surgical = true,
				Rationale = "YaOpt patches ApplyBedRelatedEffects, not this toil, so GPP's TakeOver on the " +
					"toil lambda finds nothing. Registered so a future patch here cannot be stripped silently."
			},
			new DuplicateCapability
			{
				Name = "wander.expiry",
				SelfSettingId = "OptIdleThrottle",
				SelfPatch = "Patches/Verse_AI_JobGiver_Wander_TryGiveJob",
				SelfParameters = "our idle throttle owns the wander expiry check",
				Target = "RimWorld.JobGiver_Wander.TryGiveJob",
				ForeignField = "wanderExpiryExtend",
				ForeignFeature = "wander expiry extension",
				ForeignParameters = "detects our owner and steps aside",
				Relation = DuplicateRelation.Yielded,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				Rationale = "GPP sets YieldToYaOpt when it sees our owner (GppWanderExtend.cs:221) and returns " +
					"from its postfix (GppWanderExtend.cs:274); it never calls TakeOver here."
			},
			new DuplicateCapability
			{
				Name = "render.recache",
				SelfSettingId = string.Empty,
				SelfPatch = "Helpers/ParallelPreDrawHelper (fast recache path)",
				SelfParameters = "fast RecacheRequested path",
				Target = "Verse.PawnRenderNode.EnsureInitialized",
				ForeignField = "reuseRecacheCheck",
				ForeignFeature = "recache-request reuse",
				ForeignParameters = "detects our transpiler and yields",
				Relation = DuplicateRelation.Yielded,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				Rationale = "GPP yields through its supported channel GppRecache.YieldToOther (GppRecache.cs:291)."
			},
			new DuplicateCapability
			{
				Name = "worldmap.submesh",
				SelfSettingId = "OptWorldMapSubMeshCache",
				SelfPatch = "Patches/WorldMap/Verse_WorldDrawLayerBase_GetSubMesh",
				SelfParameters = "per-layer material to submesh index cache, invalidated by ClearSubMeshes and Dispose",
				Target = "RimWorld.Planet.WorldDrawLayerBase.GetSubMesh",
				ForeignField = "parWorldTerrainElev",
				ForeignFeature = "parallel world terrain mesh fill",
				ForeignParameters = "patches CalculateInterpolatedVerticesParams and Regenerate only",
				Relation = DuplicateRelation.Yielded,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = false,
				Rationale = "GPP never patches GetSubMesh; it only reads the MethodInfo to detect foreign work " +
					"(GppWorldTerrainElev.cs:217) and PreRegen returns to vanilla as soon as it sees one " +
					"(GppWorldTerrainElev.cs:624). The old HasMod hard ban was a false positive; the field is " +
					"not surgical because it also drives the terrain mesh fill."
			},
			new DuplicateCapability
			{
				Name = "silhouette.cache",
				SelfSettingId = "OptSilhouette",
				SelfPatch = "Patches/Verse_SilhouetteUtility_GetCachedSilhouetteData",
				SelfParameters = "prefix returns the cached Mesh+Material through an IEquatable key (no ValueTuple boxing)",
				Target = "Verse.SilhouetteUtility.GetCachedSilhouetteData",
				ForeignField = "reuseSilhouette",
				ForeignFeature = "silhouette cache reuse",
				ForeignParameters = "one entry, one target",
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				Rationale = "Both cache the same Mesh+Material with their own invalidation; coverage is " +
					"equivalent and our key avoids the tuple boxing, so the default keeps ours. The field " +
					"drives only GppSilhouette (GppPatchToggle.cs:1485), so switching it off costs nothing else."
			},
			new DuplicateCapability
			{
				Name = "corpse.render-reuse",
				SelfSettingId = "OptReuseCorpseRender",
				SelfPatch = "Patches/Verse_PawnRenderTree_ParallelPreDraw_CorpseCache",
				SelfParameters = "reuses corpse render data inside the existing pre-draw pass",
				Target = "Verse.PawnRenderTree.ParallelPreDraw",
				ForeignField = "reuseCorpseRender",
				ForeignFeature = "corpse render reuse",
				ForeignParameters = "one entry, one target",
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				Rationale = "Same semantics on both sides; the field drives only GppRenderOpt " +
					"(GppPatchToggle.cs:886) and Apply17 does not reset it, so it can be switched off " +
					"without collateral loss."
			},
			new DuplicateCapability
			{
				Name = "thing.idle-tick",
				SelfSettingId = "OptSkipEmptyContainedTick",
				SelfPatch = "Patches/Verse_ThingOwner_DoTick.Transpiler",
				SelfParameters = "skips Never, non-holder, non-destroyed entries at the ThingOwner.DoTick call site",
				Target = "Verse.Thing.DoTick",
				ForeignField = "skipIdleFrameTick",
				ForeignFeature = "idle held-thing tick skip",
				ForeignParameters = "transpiles Thing.DoTick itself; Never plus sampled Rare/Long",
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Foreign,
				Surgical = false,
				ReportOnly = true,
				Rationale = "E2: GPP covers more (GppHeldTick.cs:218-264 also samples unspawned Rare/Long and " +
					"sits one level up), and the same field also drives GppFrameTick " +
					"(GppPatchToggle.cs:1028 and :1357), so switching it off would silently disable the " +
					"TickList frame skip. Our transpiler already declines at install when GPP is attached; " +
					"that path is left exactly as it is."
			},
			new DuplicateCapability
			{
				Name = "hediff.dirtycache",
				SelfSettingId = "OptPawnGenerationIndex",
				SelfPatch = "Patches/MultiTargets_GeneNotificationBatch + PawnGenerationIndexCompat.CheckGeneBatch",
				SelfParameters = "batches the per-gene DirtyCache/worker/graphics calls into one each during generation",
				Target = "Verse.HediffSet.DirtyCache",
				ForeignField = string.Empty,
				ForeignFeature = "generation bumps and portrait-dirty skip",
				ForeignParameters = "GppThought.BumpHediff, GppPawnGen.PostHealth, GppPortraitHediffSkip.Transpile",
				Relation = DuplicateRelation.Trample,
				DefaultOwner = DuplicateOwner.Contested,
				Surgical = false,
				ReportOnly = true,
				Rationale = "Not the same feature: GPP bumps monotonic generation counters and skips portrait " +
					"dirtying on the invalidation hub we batch. GppPawnGen has no switch of its own (it is " +
					"installed from GppBedUsableRate.cs:253 and GppNeedCache.cs:425). The existing " +
					"install-time retreat stays unchanged."
			},
			new DuplicateCapability
			{
				Name = "portrait.set-dirty",
				SelfSettingId = "OptPortraitSetDirtyDedup",
				SelfPatch = "Patches/RimWorld_PortraitsCache_SetDirty",
				SelfParameters = "collapses repeats inside one frame",
				Target = "Verse.PortraitsCache.SetDirty",
				ForeignField = "skipHediffPortraitDirty",
				ForeignFeature = "portrait dirty skip",
				ForeignParameters = "skips redraws for appearance-neutral hediff changes",
				Relation = DuplicateRelation.Trample,
				DefaultOwner = DuplicateOwner.Contested,
				Surgical = true,
				Rationale = "Same direction, different work: dropping either side only saves less, so no " +
					"arbitration is worth the risk."
			},
			new DuplicateCapability
			{
				Name = "stat-utility.list",
				SelfSettingId = "OptFrameWorkToBuildCache",
				SelfPatch = "Patches/RimWorld_StatUtility_SetStatValueInList",
				SelfParameters = "caches the work-to-build stat lookup per frame",
				Target = "Verse.StatUtility.SetStatValueInList",
				ForeignField = "cacheDefStat",
				ForeignFeature = "def stat cache",
				ForeignParameters = "caches the def-level stat value",
				Relation = DuplicateRelation.Trample,
				DefaultOwner = DuplicateOwner.Contested,
				Surgical = true,
				Rationale = "Different links of one chain (frame-level work cache versus def-level value cache); " +
					"they compose instead of duplicating."
			},
			new DuplicateCapability
			{
				Name = "grower.sow-scan",
				SelfSettingId = "OptGrowerScanThrottle",
				SelfPatch = "Patches/RimWorld_JobGiver_Work_TryIssueJobPackage",
				SelfParameters = "throttles how often the whole work scan reprioritizes, which is what bounds sow scans",
				Target = "RimWorld.JobGiver_Work.TryIssueJobPackage",
				ForeignField = "sowPlantedSkip",
				ForeignFeature = "planted-cell prefilter",
				ForeignParameters = "skips cells that already hold a plant inside WorkGiver_GrowerSow",
				Relation = DuplicateRelation.Trample,
				DefaultOwner = DuplicateOwner.Contested,
				Surgical = true,
				Rationale = "Not the same method and not the same technique: our throttle widens the interval " +
					"between work scans, GPP removes planted cells from one work giver. They stack, and " +
					"together only lengthen the effective period."
			},
			new DuplicateCapability
			{
				Name = "wind.sway",
				SelfSettingId = "OptWindUpdate",
				SelfPatch = "Patches/Verse_WindManager_WindManagerTick + WindHelper.UpdateWindForMaterials",
				SelfParameters = "cuts the tick's SetFloat loop and re-applies sway from DrawDynamicThings " +
					"(Verse_DynamicDrawManager_DrawDynamicThings.cs:26 -> WindHelper.cs:47-49)",
				Target = "Verse.WindManager.WindManagerTick",
				ForeignField = "windSwayPerFrame",
				ForeignFeature = "per-frame sway refresh",
				ForeignParameters = "defers sway to the draw phase, covering WindManagerTick and DrawMapMesh",
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				Rationale = "Verified on our side: the sway value is written from the draw path, not just dropped. " +
					"GPP adds DrawMapMesh coverage but the material update is the same one. The field drives " +
					"only GppWindSway (GppPatchToggle.cs:1437-1441)."
			},
			new DuplicateCapability
			{
				Name = "draw.dynamic",
				SelfSettingId = "OptParallelMaterialUpdate",
				SelfPatch = "Patches/Verse_DynamicDrawManager_DrawDynamicThings_ParallelMaterialUpdate",
				SelfParameters = "parallel material property updates",
				Target = "Verse.DynamicDrawManager.DrawDynamicThings",
				ForeignField = "drawPosFrameReuse",
				ForeignFeature = "per-frame draw position reuse",
				ForeignParameters = "reuses the position computed earlier in the frame",
				Relation = DuplicateRelation.Trample,
				DefaultOwner = DuplicateOwner.Contested,
				Surgical = true,
				Rationale = "Position reuse and material updates are separate work in the same loop; neither " +
					"duplicates the other."
			}
		};

		internal static DuplicateCapability Find(string name)
		{
			var all = Capabilities;
			for (var i = 0; i < all.Length; i++)
			{
				if (all[i].Name == name)
					return all[i];
			}
			return null;
		}
	}
}
