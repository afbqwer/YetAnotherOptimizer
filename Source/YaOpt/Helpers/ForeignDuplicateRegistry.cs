using YaOpt.Settings;

namespace YaOpt.Helpers
{
	/// <summary>
	/// How a capability shared with another mod relates to it.
	/// </summary>
	internal enum DuplicateRelation
	{
		/// <summary>The same feature implemented twice; exactly one side may run.</summary>
		Duplicate,

		/// <summary>Different features that happen to patch the same method; never checked for conflict.</summary>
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

		/// <summary>
		/// Short translation suffix: the dialog looks up <c>YaOpt.Duplicate.Row.&lt;Key&gt;.Foreign</c>
		/// and <c>YaOpt.Duplicate.Row.&lt;Key&gt;.Tip</c>.
		/// </summary>
		internal string Key;

		/// <summary>YaOpt setting id, or empty when YaOpt has no patch for this capability.</summary>
		internal string SelfSettingId;

		/// <summary>
		/// Badge category for rows without an option, so the row still sits in the right tab. Hidden
		/// means the dialog should read <see cref="OptimizationOption.Category"/> instead.
		/// </summary>
		internal OptimizationCategory Category;

		/// <summary>Internal evidence: patch class used by the survival snapshot; never shown to players.</summary>
		internal string SelfPatch;

		/// <summary>Internal evidence: target method, used in logs and read-only notes; never shown to players.</summary>
		internal string Target;

		/// <summary>Foreign settings field, or empty when the foreign side has no single switch.</summary>
		internal string ForeignField;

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

		/// <summary>
		/// True for a row with no implementation of ours whose whole action is turning the foreign switch off.
		/// </summary>
		/// <remarks>
		/// <see cref="Surgical"/> cannot express this: it asks whether the switch drives one capability and
		/// nothing else, and these switches drive several layers of the same capability. Here all of those
		/// layers are wanted gone, so a whole-field write is the point of the row, not a collateral cost. The
		/// row therefore carries no <see cref="SelfSettingId"/>, is queued whenever the switch it retires is
		/// on, and is presented in the summary window as "turn theirs off" rather than as a choice between
		/// two implementations.
		/// </remarks>
		internal bool RetireForeign;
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
	/// The English block comment above each row preserves the audit evidence (cadence, invalidation,
	/// decompile references). That evidence is maintenance record, not dialog text: the dialog shows only
	/// the localized short label and tooltip looked up from <see cref="DuplicateCapability.Key"/>.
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
			// Evidence:
			// Self: every 15 ticks the vanilla body runs; the other 14 ticks answer from CanUseBedNowLight.
			// Foreign: every 60 ticks; seven state setters invalidate it immediately.
			// Rationale: E1: GPP strips our patch at load and every 250 ticks (GppBedUsableRate.cs:301).
			// Its 60-tick answer is never stale because ForceAddPawn, ForceRemovePawn, Medical,
			// ForOwnerType, ForPrisoners, Forbidden and SetGuestStatus all invalidate it
			// (GppBedUsableRate.cs:239-245), while our 14 off-ticks return an approximation
			// (CanUseBedNowLight) instead of the vanilla answer.
			new DuplicateCapability
			{
				Name = "bed.usable-check",
				Key = "BedUsable",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptBedThrottle",
				SelfPatch = "Patches/RimWorld_Toils_Bed_BedNoLongerUsable.Prefix",
				Target = "RimWorld.Toils_Bed.BedNoLongerUsable",
				ForeignField = "bedUsableRate",
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Foreign,
				Surgical = true
			},
			// Evidence:
			// Self: every 100 ticks, with 0.018, comfort and psyfocus scaled by RATIO=100.
			// Foreign: every 60 ticks, scaling the same values.
			// Rationale: E1: GPP strips our patch at load and every 250 ticks (GppMeditationRate.cs:440).
			// Same scaling technique on both sides, but 60 < 100, so an interrupted meditation
			// loses less progress under GPP.
			new DuplicateCapability
			{
				Name = "meditation.tick",
				Key = "MeditationTick",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptMeditationTick",
				SelfPatch = "Patches/RimWorld_JobDriver_Meditate_MeditationTick",
				Target = "RimWorld.JobDriver_Meditate.MeditationTick",
				ForeignField = "meditationRate",
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Foreign,
				Surgical = true
			},
			// Evidence:
			// Self: replaces the laying-down toil's 211-tick get-up check with IdleHelper.GetUpInterval().
			// Foreign: resolves the same tickAction delegate and ticks it every 60 ticks.
			// Rationale: Not a lookalike on a different method: GPP resolves the very lambda this transpiler
			// rewrites - FindTarget() unwraps Toils_LayDown.LayDown(...).tickAction, VanillaInterval is 211
			// (GppLayDownOverrideRate.cs:77, :187-199) - and then calls TakeOver(target,
			// "YetAnotherOptimizer", "YetAnotherOptimizer.Early") (:165 and :336), which strips our
			// transpiler from that lambda while layDownOverrideRate is on. Our get-up throttle therefore
			// does not run at all, and the OptIdleThrottle settings row has to say so instead of showing
			// an ordinary tick.
			new DuplicateCapability
			{
				Name = "laydown.override-check",
				Key = "LayDownCheck",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptIdleThrottle",
				SelfPatch = "Patches/RimWorld_Toils_LayDown_LayDown.Transpiler",
				Target = "Toils_LayDown.LayDown(...) compiler-generated tickAction",
				ForeignField = "layDownOverrideRate",
				Relation = DuplicateRelation.TakenOver,
				DefaultOwner = DuplicateOwner.Foreign,
				Surgical = true
			},
			// Evidence:
			// Self: our idle throttle owns the wander expiry check.
			// Foreign: detects our owner and steps aside.
			// Rationale: GPP sets YieldToYaOpt when it sees our owner (GppWanderExtend.cs:221) and returns
			// from its postfix (GppWanderExtend.cs:274); it never calls TakeOver here.
			new DuplicateCapability
			{
				Name = "wander.expiry",
				Key = "WanderExpiry",
				ParallelAxis = GppParallelAxis.WorkScan,
				SelfSettingId = "OptIdleThrottle",
				SelfPatch = "Patches/Verse_AI_JobGiver_Wander_TryGiveJob",
				Target = "RimWorld.JobGiver_Wander.TryGiveJob",
				ForeignField = "wanderExpiryExtend",
				Relation = DuplicateRelation.Yielded,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true
			},
			// Evidence:
			// Self: fast RecacheRequested path.
			// Foreign: detects our transpiler and yields.
			// Rationale: GPP yields through its supported channel GppRecache.YieldToOther (GppRecache.cs:291).
			new DuplicateCapability
			{
				Name = "render.recache",
				Key = "RenderRecache",
				ParallelAxis = GppParallelAxis.Render,
				SelfSettingId = string.Empty,
				Category = OptimizationCategory.Fps,
				SelfPatch = "Helpers/ParallelPreDrawHelper (fast recache path)",
				Target = "Verse.PawnRenderNode.EnsureInitialized",
				ForeignField = "reuseRecacheCheck",
				Relation = DuplicateRelation.Yielded,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true
			},
			// Evidence:
			// Self: per-layer material to submesh index cache, invalidated by ClearSubMeshes and Dispose.
			// Foreign: patches CalculateInterpolatedVerticesParams and Regenerate only.
			// Rationale: GPP never patches GetSubMesh; it only reads the MethodInfo to detect foreign work
			// (GppWorldTerrainElev.cs:217) and PreRegen returns to vanilla as soon as it sees one
			// (GppWorldTerrainElev.cs:624). The old HasMod hard ban was a false positive; the field is
			// not surgical because it also drives the terrain mesh fill.
			new DuplicateCapability
			{
				Name = "worldmap.submesh",
				Key = "WorldSubMesh",
				ParallelAxis = GppParallelAxis.None,
				SelfSettingId = "OptWorldMapSubMeshCache",
				SelfPatch = "Patches/WorldMap/Verse_WorldDrawLayerBase_GetSubMesh",
				Target = "RimWorld.Planet.WorldDrawLayerBase.GetSubMesh",
				ForeignField = "parWorldTerrainElev",
				Relation = DuplicateRelation.Yielded,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = false
			},
			// Evidence:
			// Self: prefix returns the cached Mesh+Material through an IEquatable key (no ValueTuple boxing).
			// Foreign: one entry, one target.
			// Rationale: Both cache the same Mesh+Material with their own invalidation; coverage is
			// equivalent and our key avoids the tuple boxing, so the default keeps ours. The field
			// drives only GppSilhouette (GppPatchToggle.cs:1485), so switching it off costs nothing else.
			new DuplicateCapability
			{
				Name = "silhouette.cache",
				Key = "SilhouetteCache",
				ParallelAxis = GppParallelAxis.Render,
				SelfSettingId = "OptSilhouette",
				SelfPatch = "Patches/Verse_SilhouetteUtility_GetCachedSilhouetteData",
				Target = "Verse.SilhouetteUtility.GetCachedSilhouetteData",
				ForeignField = "reuseSilhouette",
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true
			},
			// Evidence:
			// Self: reuses corpse render data inside the existing pre-draw pass.
			// Foreign: one entry, one target.
			// Rationale: Read-only row: the ownership is already settled by the hard ban, so this table
			// offers no choice that the checkbox could not honour. GppCompatibility.Refresh bans
			// OptReuseCorpseRender while GppRenderOpt is attached to PawnRenderTree.ParallelPreDraw,
			// and the ban is the only authority (the tooltip says the same sentence). With GPP's
			// reuseCorpseRender off, nothing attaches, the ban clears and our option runs on its
			// shipped default; with it on, theirs runs alone. Same semantics on both sides, so no
			// coverage is lost either way; the field drives only GppRenderOpt (GppPatchToggle.cs:886).
			new DuplicateCapability
			{
				Name = "corpse.render-reuse",
				Key = "CorpseRenderReuse",
				ParallelAxis = GppParallelAxis.Render,
				SelfSettingId = "OptReuseCorpseRender",
				SelfPatch = "Patches/Verse_PawnRenderTree_ParallelPreDraw_CorpseCache",
				Target = "Verse.PawnRenderTree.ParallelPreDraw",
				ForeignField = "reuseCorpseRender",
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Foreign,
				Surgical = true,
				LockedByCounterpart = true
			},
			// Evidence:
			// Self: none - this row retires the foreign switch rather than parking a patch in front of
			// their method.
			// Foreign: transpiles Thing.DoTick (Never plus a hash-sampled Rare/Long test) and
			// replaces ThingOwner.DoTick; the same field also drives its TickList construction-frame skip.
			// Rationale: Retire by writing the setting, not by parking a patch in front of their method. Two
			// reasons, kept apart. First, the feature is negative on its own. Their container half replaces
			// ThingOwner.DoTick with a loop whose Rare/Long test goes through Gen.HashOffset(int) - an
			// overload the Prepatcher never replaces, it free-patches only HashOffsetTicks(Thing) - so every
			// Rare/Long entry recomputes HashCombineInt; our own version of that same layer, a vanilla
			// IsHashIntervalTick at the call site, measured -2 to +6 ns per tick because it swaps one
			// equivalent phase decision for another, and their version pays more than that for the same
			// decision. Their frame half taxes every entry of TickList's Normal list with a tickerType test
			// to skip 1 frame in 1024, which is negative for everyone. Second, the field occupies
			// Thing.DoTick, so any per-entry decision that wants that route has to decline while it is on:
			// the container skip shipped in the previous commit declined exactly there ("Empty contained
			// tick skip declined, ... is attached to Thing.DoTick") and that is why it was removed. That
			// decline left with the patch, so nothing is lost today; retiring the field removes a fuse that
			// would burn the next time a per-entry test is written on that method. One field drives their
			// container layer and their frame layer, so one write retires both at once, which is the result
			// this row wants. This field raises no ban and lowers no option: our other Thing.DoTick patches
			// are unaffected either way, since Verse_Thing_DoTick and Verse_Thing_DoTick_TickDue restore the
			// vanilla instructions when the shape differs, and PatchConflictDetector.CheckFastThingPhase
			// deliberately watches only Gen.HashOffset(Thing) and Gen.HashOffsetTicks(Thing), never
			// Thing.DoTick itself.
			new DuplicateCapability
			{
				Name = "thing.idle-tick",
				Key = "ThingIdleTick",
				ParallelAxis = GppParallelAxis.None,
				SelfSettingId = string.Empty,
				Category = OptimizationCategory.Tps,
				SelfPatch = string.Empty,
				Target = "Verse.Thing.DoTick / Verse.ThingOwner.DoTick / Verse.TickList.Tick",
				ForeignField = "skipIdleFrameTick",
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Foreign,
				Surgical = false,
				RetireForeign = true
			},
			// Evidence:
			// Self: walks only the comps that override the phase, behind a three-word (list, _version,
			// stamp) check.
			// Foreign: a bool prefix owns all four phases and runs its own loop.
			// Rationale: Parallel-safety class, not a speed contest. Their prefix is a bool prefix on the four
			// phase methods, so it takes the loop over wholesale; ours writes a per-thing stamp without
			// synchronization, which is only safe on the serial tick. When their parallel pawn tick puts
			// comp ticks on worker threads our walk must stay off, and ThingCompTickCache.FindConflict
			// bans OptSkipEmptyCompTick while their prefix is attached. Read-only row: it never offers a
			// choice the ban could not honour. With their field off nothing attaches, the ban clears, and
			// our option runs on its shipped default. The field has other readers
			// (GppFluffyList17, GppRefuelLazy17, GppSpaceportsSettings17) that only compensate for the
			// skip, so switching it off leaves them consistent.
			new DuplicateCapability
			{
				Name = "comp.empty-tick",
				Key = "EmptyCompTick",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptSkipEmptyCompTick",
				SelfPatch = "Helpers/ThingCompTickCache + Prepatch/ThingCompTickGate",
				Target = "Verse.ThingWithComps.CompTick / CompTickInterval / CompTickRare / CompTickLong",
				ForeignField = "skipThingEmptyCompTick",
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Foreign,
				Surgical = true,
				LockedByCounterpart = true
			},
			// Evidence:
			// Self: batches the per-gene DirtyCache/worker/graphics calls into one each during
			// generation (gene pass and hediff pass); portrait gate: replaces PortraitsCache.SetDirty with a
			// static test that skips it only while every hediff on the pawn is cosmetic-neutral
			// (OptHediffPortraitSkip).
			// Foreign: GppThought.BumpHediff, GppPawnGen.PostHealth, GppPortraitHediffSkip.Transpile.
			// Rationale: Not the same feature: GPP bumps monotonic generation counters and skips portrait
			// dirtying on the invalidation hub we batch. GppPawnGen has no switch of its own (it is
			// installed from GppBedUsableRate.cs:253 and GppNeedCache.cs:425). Our portrait gate rewrites
			// the same SetDirty instruction their Transpile does, so it retreats at install time when a
			// foreign transpiler or skipping prefix is on this method; that retreat is the only case where
			// this row costs us coverage, and it is exactly the case where two owners would rewrite one
			// instruction.
			new DuplicateCapability
			{
				Name = "hediff.dirtycache",
				Key = "HediffDirtyCache",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptPawnGenerationIndex",
				SelfPatch = "Patches/MultiTargets_GeneNotificationBatch + PawnGenerationIndexCompat.CheckGeneBatch " +
					"+ Patches/Verse_HediffSet_DirtyCache_PortraitGate.Transpiler",
				Target = "Verse.HediffSet.DirtyCache",
				ForeignField = string.Empty,
				Relation = DuplicateRelation.Trample,
				DefaultOwner = DuplicateOwner.Contested,
				Surgical = false,
				ReportOnly = true
			},
			// Evidence:
			// Self: collapses repeats inside one frame on the mark side; caps rebuilds of one pawn to
			// one per window on the read side (OptPortraitRebuildThrottle, suppressed rebuilds keep the entry
			// dirty so the update is only delayed).
			// Foreign: skips redraws for appearance-neutral hediff changes.
			// Rationale: Same direction, different work: dropping either side only saves less, so no
			// conflict check is worth the risk. Our read-side throttle sits on PortraitsCache.Get and only
			// spaces out rebuilds, so it composes with a mark-side skip rather than competing with one.
			new DuplicateCapability
			{
				Name = "portrait.set-dirty",
				Key = "PortraitDirty",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptPortraitSetDirtyDedup",
				SelfPatch = "Patches/RimWorld_PortraitsCache_SetDirty + Patches/RimWorld_PortraitsCache_Get_RebuildThrottle",
				Target = "Verse.PortraitsCache.SetDirty",
				ForeignField = "skipHediffPortraitDirty",
				Relation = DuplicateRelation.Trample,
				DefaultOwner = DuplicateOwner.Contested,
				Surgical = true
			},
			// Evidence:
			// Self: caches the work-to-build stat lookup per frame.
			// Foreign: caches the def-level stat value.
			// Rationale: Different links of one chain (frame-level work cache versus def-level value cache);
			// they compose instead of duplicating.
			new DuplicateCapability
			{
				Name = "stat-utility.list",
				Key = "StatUtilityList",
				ParallelAxis = GppParallelAxis.None,
				SelfSettingId = "OptFrameWorkToBuildCache",
				SelfPatch = "Patches/RimWorld_StatUtility_SetStatValueInList",
				Target = "Verse.StatUtility.SetStatValueInList",
				ForeignField = "cacheDefStat",
				Relation = DuplicateRelation.Trample,
				DefaultOwner = DuplicateOwner.Contested,
				Surgical = true
			},
			// Evidence:
			// Self: throttles how often the whole work scan reprioritizes, which is what bounds sow scans.
			// Foreign: skips cells that already hold a plant inside WorkGiver_GrowerSow.
			// Rationale: Not the same method and not the same technique: our throttle widens the interval
			// between work scans, GPP removes planted cells from one work giver. They stack, and
			// together only lengthen the effective period.
			new DuplicateCapability
			{
				Name = "grower.sow-scan",
				Key = "GrowerSowScan",
				ParallelAxis = GppParallelAxis.WorkScan,
				SelfSettingId = "OptGrowerScanThrottle",
				SelfPatch = "Patches/RimWorld_JobGiver_Work_TryIssueJobPackage",
				Target = "RimWorld.JobGiver_Work.TryIssueJobPackage",
				ForeignField = "sowPlantedSkip",
				Relation = DuplicateRelation.Trample,
				DefaultOwner = DuplicateOwner.Contested,
				Surgical = true
			},
			// Evidence:
			// Self: cuts the tick's SetFloat loop and re-applies sway from DrawDynamicThings
			// (Verse_DynamicDrawManager_DrawDynamicThings.cs:26 -> WindHelper.cs:47-49).
			// Foreign: defers sway to the draw phase, covering WindManagerTick and DrawMapMesh.
			// Rationale: Verified on our side: the sway value is written from the draw path, not just dropped.
			// GPP adds DrawMapMesh coverage but the material update is the same one. The field drives
			// only GppWindSway (GppPatchToggle.cs:1437-1441).
			new DuplicateCapability
			{
				Name = "wind.sway",
				Key = "WindSway",
				ParallelAxis = GppParallelAxis.Render,
				SelfSettingId = "OptWindUpdate",
				SelfPatch = "Patches/Verse_WindManager_WindManagerTick + WindHelper.UpdateWindForMaterials",
				Target = "Verse.WindManager.WindManagerTick",
				ForeignField = "windSwayPerFrame",
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true
			},
			// Evidence:
			// Self: parallel material property updates.
			// Foreign: reuses the position computed earlier in the frame.
			// Rationale: Position reuse and material updates are separate work in the same loop; neither
			// duplicates the other.
			new DuplicateCapability
			{
				Name = "draw.dynamic",
				Key = "DynamicDraw",
				ParallelAxis = GppParallelAxis.Render,
				SelfSettingId = "OptParallelMaterialUpdate",
				SelfPatch = "Patches/Verse_DynamicDrawManager_DrawDynamicThings_ParallelMaterialUpdate",
				Target = "Verse.DynamicDrawManager.DrawDynamicThings",
				ForeignField = "drawPosFrameReuse",
				Relation = DuplicateRelation.Trample,
				DefaultOwner = DuplicateOwner.Contested,
				Surgical = true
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
