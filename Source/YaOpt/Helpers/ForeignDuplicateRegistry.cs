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
		Render = 3,

		/// <summary>
		/// Pawn component ticking on their own worker pool, driven by <c>parPawnComps</c>. A separate
		/// switch from <c>parPawnTick</c>, and only a capability that patches comp ticking has this axis.
		/// </summary>
		PawnComp = 4,

		/// <summary>Their parallel map post-processing, driven by <c>parMapPost</c>.</summary>
		MapPost = 5
	}

	/// <summary>
	/// Who holds a capability. <see cref="DuplicateOwner"/> means both sides run and we do not pretend
	/// otherwise.
	/// </summary>
	internal enum DuplicateOwner
	{
		Self = 0,
		Foreign = 1,
		Contested = 2
	}

	/// <summary>
	/// One shared capability: our option, the foreign switches behind it, and the verdict that decides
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

		/// <summary>Foreign settings switches behind this capability; empty when there is no field.</summary>
		internal string[] ForeignFields;

		internal DuplicateRelation Relation;

		internal DuplicateOwner DefaultOwner;

		/// <summary>
		/// Which parallel axis of the foreign mod makes our side unsafe. <see cref="GppParallelAxis.None"/>
		/// means the capability is not affected by their parallel ticking.
		/// </summary>
		internal GppParallelAxis ParallelAxis;

		/// <summary>
		/// True only when the foreign switch set drives this capability and nothing else. A field
		/// that gates several features can never be switched off automatically.
		/// </summary>
		internal bool Surgical;

		/// <summary>
		/// True for rows whose ownership is settled by an existing hard ban rather than by a choice. The
		/// row is read-only: no dialog, no write, and the ban in <see cref="GppCompatibility"/> stays the
		/// single authority, so the table can never claim an ownership the checkbox cannot deliver.
		/// </summary>
		internal bool LockedByCounterpart = false;

		/// <summary>
		/// True for a row with no implementation of ours whose whole action is turning the foreign
		/// switch off.
		/// </summary>
		/// <remarks>
		/// The row therefore carries no <see cref="SelfSettingId"/>, is queued whenever the switch it
		/// retires is on, and is presented in the summary window as "turn theirs off" rather than as a
		/// choice between two implementations.
		/// </remarks>
		internal bool RetireForeign;

		/// <summary>
		/// True when this capability can be settled by writing the foreign field(s) off. A multi-field row
		/// writes every listed field together, and one field may drive several of the other mod's features
		/// when those features are the same stage of the same pipeline.
		/// </summary>
		internal bool WritesField;
	}

	/// <summary>
	/// The shared-capability table. Order is the order the dialog lists in.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A row enters this list only when its foreign field is explicitly <c>False</c> in the saved GPP
	/// settings and is not one of the Apply17 forced-off items; a name that merely looks similar is
	/// not evidence.
	/// </para>
	/// <para>
	/// Default is <see cref="DuplicateOwner.Self"/> - our implementation runs - except where the other
	/// side takes over or its switch cannot be written.
	/// </para>
	/// </remarks>
	internal static class ForeignDuplicateRegistry
	{
		internal static readonly DuplicateCapability[] Capabilities =
		{
			// 1. bed.usable-check
			new DuplicateCapability
			{
				Name = "bed.usable-check",
				Key = "BedUsable",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptBedThrottle",
				SelfPatch = "Patches/RimWorld_Toils_Bed_BedNoLongerUsable.Prefix",
				Target = "RimWorld.Toils_Bed.BedNoLongerUsable",
				ForeignFields = new[] { "bedUsableRate" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
			},
			// 2. meditation.tick
			new DuplicateCapability
			{
				Name = "meditation.tick",
				Key = "MeditationTick",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptMeditationTick",
				SelfPatch = "Patches/RimWorld_JobDriver_Meditate_MeditationTick",
				Target = "RimWorld.JobDriver_Meditate.MeditationTick",
				ForeignFields = new[] { "meditationRate" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
			},
			// 3. laydown.override-check
			new DuplicateCapability
			{
				Name = "laydown.override-check",
				Key = "LayDownCheck",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptIdleThrottle",
				SelfPatch = "Patches/RimWorld_Toils_LayDown_LayDown.Transpiler",
				Target = "Toils_LayDown.LayDown(...) compiler-generated tickAction",
				ForeignFields = new[] { "layDownOverrideRate" },
				// Their transplier strips ours while their switch is on (GppLayDownOverrideRate.cs:165
				// TakeOver(target, "YetAnotherOptimizer"...)), but the stripping is driven by that switch:
				// writing it off keeps their install gate shut and ours comes back on the next launch.
				// So this is an answerable duplicate, not a report.
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
			},
			// 4. wander.expiry
			new DuplicateCapability
			{
				Name = "wander.expiry",
				Key = "WanderExpiry",
				ParallelAxis = GppParallelAxis.WorkScan,
				SelfSettingId = "OptIdleThrottle",
				SelfPatch = "Patches/Verse_AI_JobGiver_Wander_TryGiveJob",
				Target = "RimWorld.JobGiver_Wander.TryGiveJob",
				ForeignFields = new[] { "wanderExpiryExtend" },
				// Both sides hang a Postfix on TryGiveJob and neither backs off (GppWanderExtend.cs:192
				// patches it unconditionally), so the later postfix decides how long a wander job lives.
				Relation = DuplicateRelation.Duplicate,
				WritesField = true,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true
			},
			// 5. render.recache: built into YaOpt, no separate setting toggle.
			new DuplicateCapability
			{
				Name = "render.recache",
				Key = "RenderRecache",
				ParallelAxis = GppParallelAxis.Render,
				SelfSettingId = string.Empty,
				Category = OptimizationCategory.Fps,
				SelfPatch = "Helpers/ParallelPreDrawHelper (fast recache path)",
				Target = "Verse.PawnRenderNode.EnsureInitialized",
				ForeignFields = new[] { "reuseRecacheCheck" },
				Relation = DuplicateRelation.Yielded,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true
			},
			// 6. worldmap.submesh
			new DuplicateCapability
			{
				Name = "worldmap.submesh",
				Key = "WorldSubMesh",
				ParallelAxis = GppParallelAxis.None,
				SelfSettingId = "OptWorldMapSubMeshCache",
				SelfPatch = "Patches/WorldMap/Verse_WorldDrawLayerBase_GetSubMesh",
				Target = "RimWorld.Planet.WorldDrawLayerBase.GetSubMesh",
				ForeignFields = new[] { "parWorldTerrainElev" },
				Relation = DuplicateRelation.Yielded,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = false
			},
			// 7. silhouette.cache
			new DuplicateCapability
			{
				Name = "silhouette.cache",
				Key = "SilhouetteCache",
				ParallelAxis = GppParallelAxis.Render,
				SelfSettingId = "OptSilhouette",
				SelfPatch = "Patches/Verse_SilhouetteUtility_GetCachedSilhouetteData",
				Target = "Verse.SilhouetteUtility.GetCachedSilhouetteData",
				ForeignFields = new[] { "reuseSilhouette" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
			},
			// 8. corpse.render-reuse
			new DuplicateCapability
			{
				Name = "corpse.render-reuse",
				Key = "CorpseRenderReuse",
				ParallelAxis = GppParallelAxis.Render,
				SelfSettingId = "OptReuseCorpseRender",
				SelfPatch = "Patches/Verse_PawnRenderTree_ParallelPreDraw_CorpseCache",
				Target = "Verse.PawnRenderTree.ParallelPreDraw",
				ForeignFields = new[] { "reuseCorpseRender" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
			},
			// 9. thing.idle-tick: retirement row, no YaOpt side.
			new DuplicateCapability
			{
				Name = "thing.idle-tick",
				Key = "ThingIdleTick",
				ParallelAxis = GppParallelAxis.None,
				SelfSettingId = string.Empty,
				Category = OptimizationCategory.Tps,
				SelfPatch = string.Empty,
				Target = "Verse.Thing.DoTick / Verse.ThingOwner.DoTick / Verse.TickList.Tick",
				ForeignFields = new[] { "skipIdleFrameTick" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Foreign,
				Surgical = false,
				RetireForeign = true,
				WritesField = true
			},
			// 10. comp.empty-tick: both foreign fields belong to this one capability.
			new DuplicateCapability
			{
				Name = "comp.empty-tick",
				Key = "EmptyCompTick",
				// Comp ticking has its own parallel pool in the other mod (parPawnComps); parPawnTick
				// covers pawns and things, and either one being on is reason enough to yield this row.
				ParallelAxis = GppParallelAxis.PawnComp,
				SelfSettingId = "OptSkipEmptyCompTick",
				SelfPatch = "Helpers/ThingCompTickCache + Prepatch/ThingCompTickGate",
				Target = "Verse.ThingWithComps.CompTick / CompTickInterval / CompTickRare / CompTickLong",
				ForeignFields = new[] { "skipThingEmptyCompTick", "skipPawnEmptyCompTick" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
			},
			// 11. hediff.portrait.skip
			new DuplicateCapability
			{
				Name = "hediff.portrait.skip",
				Key = "HediffPortraitSkip",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptHediffPortraitSkip",
				SelfPatch = "Patches/Verse_HediffSet_DirtyCache_PortraitGate.Transpiler",
				Target = "Verse.PortraitsCache.SetDirty",
				ForeignFields = new[] { "skipHediffPortraitDirty" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
			},
			// 12. wind.sway
			new DuplicateCapability
			{
				Name = "wind.sway",
				Key = "WindSway",
				ParallelAxis = GppParallelAxis.Render,
				SelfSettingId = "OptWindUpdate",
				SelfPatch = "Patches/MultiTargets_WindMaterialDeferral + WindHelper.UpdateFor",
				Target = "Verse.WindManager.WindManagerTick",
				ForeignFields = new[] { "windSwayPerFrame" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
			},
			// 13. comp.empty-tick.worldobj
			new DuplicateCapability
			{
				Name = "comp.empty-tick.worldobj",
				Key = "EmptyWorldObjCompTick",
				// Same reason as worldobj.idle-buckets: world-object comp ticks never run on a pawn worker.
				ParallelAxis = GppParallelAxis.None,
				SelfSettingId = "OptSkipEmptyWorldObjectTick",
				ForeignFields = new[] { "skipWorldObjEmptyCompTick" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
			},
			// 14. worldobj.idle-buckets
			new DuplicateCapability
			{
				Name = "worldobj.idle-buckets",
				Key = "WorldObjIdleBuckets",
				// World-object ticking is not on either pawn axis: parPawnTick only covers thing and comp
				// ticks, and parWork only covers the work scan. A pawn axis here would hide this row as
				// "parallel yield" while nothing about it is actually parallel.
				ParallelAxis = GppParallelAxis.None,
				SelfSettingId = "OptWorldObjectTickBuckets",
				ForeignFields = new[] { "skipIdleWorldObjTick" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
			},
			// 15. worldobj.slow-tick
			new DuplicateCapability
			{
				Name = "worldobj.slow-tick",
				Key = "WorldObjSlowTick",
				// The interval itself is expWorldObjectRate (int, default 60, 15..600). It is not written:
				// GppExperimental only reads it behind expSlowWorldObjectTick (GppExperimental.cs:1316,
				// :1322-1335), so turning the bool off makes the value unreachable. Writing an int would also
				// need a second reflection path; the bool gate is the single authority.
				ParallelAxis = GppParallelAxis.None,
				SelfSettingId = "OptSlowWorldObjectTick",
				ForeignFields = new[] { "expSlowWorldObjectTick" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
			},
			// 16. gene.empty-tick
			new DuplicateCapability
			{
				Name = "gene.empty-tick",
				Key = "EmptyGeneTick",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptSkipEmptyGeneTick",
				ForeignFields = new[] { "skipEmptyGeneTick" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
			},
			// 18. lister.remove-tail
			new DuplicateCapability
			{
				Name = "lister.remove-tail",
				Key = "ListerRemoveTail",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptFastListerRemove",
				ForeignFields = new[] { "listerRemoveFromTail" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
			},
			// 19. connectivity.dedup
			new DuplicateCapability
			{
				Name = "connectivity.dedup",
				Key = "ConnectivityDedup",
				ParallelAxis = GppParallelAxis.None,
				SelfSettingId = "OptConnectivityUpdate",
				ForeignFields = new[] { "dedupConnectivity" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
			},
			// 20. invisibility.cache
			new DuplicateCapability
			{
				Name = "invisibility.cache",
				Key = "InvisibilityCache",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptInvisibilityCache",
				ForeignFields = new[] { "cacheInvisibility" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
			},
			// 21. stat.tick-cache
			new DuplicateCapability
			{
				Name = "stat.tick-cache",
				Key = "StatTickCache",
				ParallelAxis = GppParallelAxis.None,
				SelfSettingId = "OptStatCache",
				ForeignFields = new[] { "statTickCache" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
			},
			// 22. gas-grid.rate
			new DuplicateCapability
			{
				Name = "gas-grid.rate",
				Key = "GasGridRate",
				ParallelAxis = GppParallelAxis.None,
				SelfSettingId = "OptGasGridTick",
				ForeignFields = new[] { "gasGridRate" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
			},
			// 23. fight-target.reuse
			new DuplicateCapability
			{
				Name = "fight-target.reuse",
				Key = "FightTargetReuse",
				ParallelAxis = GppParallelAxis.PawnTick,
				SelfSettingId = "OptFightTargetReuse",
				ForeignFields = new[] { "expFightTargetReuse" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
			},
			// 24. render.pawn-material: one capability of ours, three switches of theirs. Their
			// GppMatFacts, GppMatColorId and GppPreDrawSkip transpilers all land on the two methods our
			// parallel material update rewrites (PawnRenderNodeWorker.GetMaterialPropertyBlock and
			// .PreDraw), and any one of them is enough to make GppCompatibility ban the option. All three
			// gate the same stage - the material and colour preparation of pawn render nodes - so they are
			// written off together; no single field describes the conflict.
			new DuplicateCapability
			{
				Name = "render.pawn-material",
				Key = "PawnMaterial",
				ParallelAxis = GppParallelAxis.Render,
				SelfSettingId = "OptParallelMaterialUpdate",
				Category = OptimizationCategory.Fps,
				SelfPatch = "Patches/Verse_PawnRenderNodeWorker_GetMaterialPropertyBlock + _PreDraw",
				Target = "Verse.PawnRenderNodeWorker.GetMaterialPropertyBlock / .PreDraw",
				ForeignFields = new[] { "reuseMatFacts", "reuseMatColorId", "skipPreDrawColor" },
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true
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
