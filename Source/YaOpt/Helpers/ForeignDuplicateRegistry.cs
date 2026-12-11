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
		Yielded,

		/// <summary>
		/// The foreign mod takes this method over and strips our patch from it at runtime. Nothing of ours
		/// runs there while its switch is on, so the row is a report: it must be visible without pretending
		/// we are the owner.
		/// </summary>
		TakenOver
	}

	/// <summary>
	/// Which of GPP's parallel features would put our implementation of a capability on a worker thread.
	/// When that axis is on, the foreign side keeps the capability: its implementation was written for its
	/// own concurrency model, ours assumes the serial single-threaded tick.
	/// </summary>
	internal enum GppParallelAxis
	{
		/// <summary>Not affected by any parallel axis.</summary>
		None = 0,

		/// <summary>Pawn / thing / comp ticking, driven by <c>parPawnTick</c>.</summary>
		PawnTick = 1,

		/// <summary>The work scan, driven by <c>parWork</c>.</summary>
		WorkScan = 2,

		/// <summary>
		/// Render state that ticked code writes into (render trees, silhouettes, portraits, draw caches).
		/// Unsafe as soon as ticks run on worker threads, which is <c>parPawnTick</c>.
		/// </summary>
		Render = 3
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
		/// Which parallel axis of the foreign mod makes our side unsafe. <see cref="GppParallelAxis.None"/>
		/// means the capability is not affected by their parallel ticking.
		/// </summary>
		internal GppParallelAxis ParallelAxis;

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

		/// <summary>
		/// True for rows whose ownership is settled by an existing hard ban rather than by a choice. The
		/// row is read-only: no dialog, no write, and the ban in <see cref="GppCompatibility"/> stays the
		/// single authority, so the table can never claim an ownership the checkbox cannot deliver.
		/// </summary>
		internal bool LockedByCounterpart;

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
				ParallelAxis = GppParallelAxis.PawnTick,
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
				ParallelAxis = GppParallelAxis.PawnTick,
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
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptIdleThrottle",
				SelfPatch = "Patches/RimWorld_Toils_LayDown_LayDown.Transpiler",
				SelfParameters = "replaces the laying-down toil's 211-tick get-up check with IdleHelper.GetUpInterval()",
				Target = "Toils_LayDown.LayDown(...) compiler-generated tickAction",
				ForeignField = "layDownOverrideRate",
				ForeignFeature = "laying-down override check (60 ticks)",
				ForeignParameters = "resolves the same tickAction delegate and ticks it every 60 ticks",
				Relation = DuplicateRelation.TakenOver,
				DefaultOwner = DuplicateOwner.Foreign,
				Surgical = true,
				Rationale = "Not a lookalike on a different method: GPP resolves the very lambda this transpiler " +
					"rewrites - FindTarget() unwraps Toils_LayDown.LayDown(...).tickAction, VanillaInterval is 211 " +
					"(GppLayDownOverrideRate.cs:77, :187-199) - and then calls TakeOver(target, " +
					"\"YetAnotherOptimizer\", \"YetAnotherOptimizer.Early\") (:165 and :336), which strips our " +
					"transpiler from that lambda while layDownOverrideRate is on. Our get-up throttle therefore " +
					"does not run at all, and the OptIdleThrottle settings row has to say so instead of showing " +
					"an ordinary tick."
			},
			new DuplicateCapability
			{
				Name = "wander.expiry",
				ParallelAxis = GppParallelAxis.WorkScan,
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
				ParallelAxis = GppParallelAxis.Render,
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
				ParallelAxis = GppParallelAxis.None,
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
				ParallelAxis = GppParallelAxis.Render,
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
				ParallelAxis = GppParallelAxis.Render,
				SelfSettingId = "OptReuseCorpseRender",
				SelfPatch = "Patches/Verse_PawnRenderTree_ParallelPreDraw_CorpseCache",
				SelfParameters = "reuses corpse render data inside the existing pre-draw pass",
				Target = "Verse.PawnRenderTree.ParallelPreDraw",
				ForeignField = "reuseCorpseRender",
				ForeignFeature = "corpse render reuse",
				ForeignParameters = "one entry, one target",
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Foreign,
				Surgical = true,
				LockedByCounterpart = true,
				Rationale = "Read-only row: the ownership is already settled by the hard ban, so this table " +
					"offers no choice that the checkbox could not honour. GppCompatibility.Refresh bans " +
					"OptReuseCorpseRender while GppRenderOpt is attached to PawnRenderTree.ParallelPreDraw, " +
					"and the ban is the only authority (the tooltip says the same sentence). With GPP's " +
					"reuseCorpseRender off, nothing attaches, the ban clears and our option runs on its " +
					"shipped default; with it on, theirs runs alone. Same semantics on both sides, so no " +
					"coverage is lost either way; the field drives only GppRenderOpt (GppPatchToggle.cs:886)."
			},
			new DuplicateCapability
			{
				Name = "thing.idle-tick",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptSkipEmptyContainedTick",
				SelfPatch = "Patches/Verse_ThingOwner_DoTick.Transpiler",
				SelfParameters = "container half only: at the ThingOwner.DoTick call site, skips a Never non-holder " +
					"entry and a Rare/Long entry that is not on its hash phase. The frame half - a Never holder whose " +
					"directly held things are all empty - is not implemented on this branch.",
				Target = "Verse.Thing.DoTick",
				ForeignField = "skipIdleFrameTick",
				ForeignFeature = "idle held-thing tick skip",
				ForeignParameters = "transpiles Thing.DoTick itself; Never plus sampled Rare/Long",
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Foreign,
				Surgical = false,
				ReportOnly = true,
				Rationale = "Read-only row, and the ownership claim it used to carry is withdrawn. Our half is the " +
					"container half: it skips the entries vanilla only phase-tests, through vanilla's own " +
					"IsHashIntervalTick so the phase stays theirs and cannot drift. The frame half is deliberately not " +
					"built: it is a per-entry tax on the whole normal list against a saving that shows only on idle " +
					"frames, so its net is no better than flat - same tax, same price - and paying that price is not " +
					"worth the code. GPP's skipIdleFrameTick is a single field that drives both of their layers, their " +
					"Thing.DoTick rewrite for the container layer and their Never-holder skip for the frame layer; " +
					"asking for ownership would retire both of their layers at once and we would be unable to put the " +
					"frame half back. Since neither half is worth a claim, this row reports the overlap and writes " +
					"nothing: with their field on, their transpiler owns Thing.DoTick, our install-time check sees it " +
					"and our container skip declines - which is the correct outcome now, not a coverage loss, because " +
					"both routes do the same work for the same benefit. The empty-owner skip that does pay is a " +
					"separate row (thing.empty-owner-skip), because it lives on ThingOwner.DoTick and composes with " +
					"their rewrite instead of competing for it."
			},
			new DuplicateCapability
			{
				Name = "thing.empty-owner-skip",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptSkipEmptyThingOwnerTick",
				SelfPatch = "Patches/Verse_ThingOwner_DoTick_Empty",
				SelfParameters = "bool prefix on ThingOwner.DoTick: an owner whose Count is zero returns before the " +
					"body, which has no entry for its loop to visit. No state, no invalidation, no entry-type test.",
				Target = "Verse.ThingOwner.DoTick",
				ForeignField = "skipIdleFrameTick",
				ForeignFeature = "idle held-thing tick skip (their GPP container layer)",
				ForeignParameters = "their field swaps ThingOwner.DoTick for ContentsTick",
				Relation = DuplicateRelation.Trample,
				DefaultOwner = DuplicateOwner.Contested,
				Surgical = false,
				ReportOnly = true,
				Rationale = "Report row, no claim. GPP's skipIdleFrameTick drives their replacement of " +
					"ThingOwner.DoTick, so both sides leave an empty owner unticked. They do not conflict: their " +
					"replacement is a body rewrite or a transpiler on the same method, and a Harmony prefix still runs " +
					"around a rewritten body, so our early return composes with theirs and stays correct - an empty " +
					"owner has nothing for either body to visit. That composition is the reason this row needs no " +
					"ownership question and no install-time retreat: if their field goes away, our prefix keeps " +
					"covering empty owners; if it stays, the same call is skipped once by us and would have been a " +
					"no-op for them. The one caveat recorded here rather than in code: a bool prefix also suppresses " +
					"foreign postfixes on ThingOwner.DoTick for empty owners, and vanilla's own body for an empty " +
					"owner is a field read plus a Count read, so nothing observable is lost."
			},
			new DuplicateCapability
			{
				Name = "comp.empty-tick",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptSkipEmptyCompTick",
				SelfPatch = "Helpers/ThingCompTickCache + Prepatch/ThingCompTickGate",
				SelfParameters = "walks only the comps that override the phase, behind a three-word (list, _version, stamp) check",
				Target = "Verse.ThingWithComps.CompTick / CompTickInterval / CompTickRare / CompTickLong",
				ForeignField = "skipThingEmptyCompTick",
				ForeignFeature = "empty comp-tick skip",
				ForeignParameters = "a bool prefix owns all four phases and runs its own loop",
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Foreign,
				Surgical = true,
				LockedByCounterpart = true,
				Rationale = "Parallel-safety class, not a speed contest. Their prefix is a bool prefix on the four " +
					"phase methods, so it takes the loop over wholesale; ours writes a per-thing stamp without " +
					"synchronization, which is only safe on the serial tick. When their parallel pawn tick puts " +
					"comp ticks on worker threads our walk must stay off, and ThingCompTickCache.FindConflict " +
					"bans OptSkipEmptyCompTick while their prefix is attached. Read-only row: it never offers a " +
					"choice the ban could not honour. With their field off nothing attaches, the ban clears, and " +
					"our option runs on its shipped default. The field has other readers " +
					"(GppFluffyList17, GppRefuelLazy17, GppSpaceportsSettings17) that only compensate for the " +
					"skip, so switching it off leaves them consistent."
			},
			new DuplicateCapability
			{
				Name = "hediff.dirtycache",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptPawnGenerationIndex",
				SelfPatch = "Patches/MultiTargets_GeneNotificationBatch + PawnGenerationIndexCompat.CheckGeneBatch " +
					"+ Patches/Verse_HediffSet_DirtyCache_PortraitGate.Transpiler",
				SelfParameters = "batches the per-gene DirtyCache/worker/graphics calls into one each during " +
					"generation (gene pass and hediff pass); portrait gate: replaces PortraitsCache.SetDirty with a " +
					"static test that skips it only while every hediff on the pawn is cosmetic-neutral " +
					"(OptHediffPortraitSkip)",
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
					"installed from GppBedUsableRate.cs:253 and GppNeedCache.cs:425). Our portrait gate rewrites " +
					"the same SetDirty instruction their Transpile does, so it retreats at install time when a " +
					"foreign transpiler or skipping prefix is on this method; that retreat is the only case where " +
					"this row costs us coverage, and it is exactly the case where two owners would rewrite one " +
					"instruction."
			},
			new DuplicateCapability
			{
				Name = "portrait.set-dirty",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptPortraitSetDirtyDedup",
				SelfPatch = "Patches/RimWorld_PortraitsCache_SetDirty + Patches/RimWorld_PortraitsCache_Get_RebuildThrottle",
				SelfParameters = "collapses repeats inside one frame on the mark side; caps rebuilds of one pawn to " +
					"one per window on the read side (OptPortraitRebuildThrottle, suppressed rebuilds keep the entry " +
					"dirty so the update is only delayed)",
				Target = "Verse.PortraitsCache.SetDirty",
				ForeignField = "skipHediffPortraitDirty",
				ForeignFeature = "portrait dirty skip",
				ForeignParameters = "skips redraws for appearance-neutral hediff changes",
				Relation = DuplicateRelation.Trample,
				DefaultOwner = DuplicateOwner.Contested,
				Surgical = true,
				Rationale = "Same direction, different work: dropping either side only saves less, so no " +
					"arbitration is worth the risk. Our read-side throttle sits on PortraitsCache.Get and only " +
					"spaces out rebuilds, so it composes with a mark-side skip rather than competing with one."
			},
			new DuplicateCapability
			{
				Name = "stat-utility.list",
				ParallelAxis = GppParallelAxis.None,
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
				ParallelAxis = GppParallelAxis.WorkScan,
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
				ParallelAxis = GppParallelAxis.Render,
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
				ParallelAxis = GppParallelAxis.Render,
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
