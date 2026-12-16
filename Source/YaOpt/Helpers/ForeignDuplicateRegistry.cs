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
		Yielded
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

		/// <summary>
		/// Internal evidence: patch class used by the survival snapshot; never shown to players.
		/// </summary>
		internal string SelfPatch;

		/// <summary>
		/// Additional YaOpt options whose patches the same foreign switch removes, so the row's answer
		/// covers all of them and the survival check watches every patch class.
		/// </summary>
		internal DuplicateSelfSide[] ExtraSelfSides;

		/// <summary>Internal evidence: target method, used in logs and read-only notes; never shown to players.</summary>
		internal string Target;

		/// <summary>Foreign settings switches behind this capability; empty when there is no field.</summary>
		internal string[] ForeignFields;

		/// <summary>
		/// Translation key of the foreign mod's own label for the switch, when the row has one. The key is
		/// resolved at runtime so the player reads the name in the same language and the same wording the
		/// other mod's settings page shows; <see cref="Key"/>'s <c>Foreign</c> entry is only the fallback
		/// for a mod that renames or drops it.
		/// </summary>
		internal string ForeignLabelKey;

		/// <summary>
		/// True for a row whose install has to wait for the other side's switch to go off, because the
		/// duplicate answer is only written on the next launch.
		/// </summary>
		/// <remarks>
		/// Distinct from <see cref="Surgical"/>: that one says a write-off sticks, this one says the two
		/// features cannot coexist for even one session. The install gate reads it, and so does the runtime
		/// note that explains an enabled row with nothing attached.
		/// </remarks>
		internal bool InstallWaitsForForeignOff;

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
		/// True for rows with no implementation of ours whose whole action is turning the foreign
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
	/// One additional YaOpt option and patch class covered by the same shared capability.
	/// </summary>
	internal sealed class DuplicateSelfSide
	{
		internal string SettingId;
		internal string Patch;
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
				ExtraSelfSides = new[]
				{
					new DuplicateSelfSide
					{
						SettingId = "OptLayDownSleepGate",
						Patch = "Patches/RimWorld_Toils_LayDown_LayDownSleepGate"
					}
				},
				Target = "Toils_LayDown.LayDown(...) compiler-generated tickAction",
				ForeignFields = new[] { "layDownOverrideRate" },
				// Their transpiler strips every YaOpt patch on this lambda while their switch is on
				// (GppLayDownOverrideRate.cs:165 TakeOver(target, "YetAnotherOptimizer"...)), including
				// OptLayDownSleepGate. The stripping is driven by that switch: writing it off keeps
				// their install gate shut and both of our patches come back on the next launch.
				// So this is an answerable duplicate covering both options, not a report.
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
				// The tail swap lives in this patch; naming it lets the survival check hold the method it
				// installed against a later strip.
				SelfPatch = "Patches/Verse_ListerThings_Remove",
				Target = "Verse.ListerThings.Remove",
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
			},
			// 25. portrait.bake: the same GPU wait-and-submit round trip, spent differently.
			//
			// Their option keeps the submit on the main thread and only moves the fence wait to the next
			// entry into the baker (GppBakeWaitDefer17 patches CameraTextureBaker.Render's six entry
			// points and rewrites the tail of RecordAndSubmit). Ours records the frame's bakes into its own
			// command buffer and submits them from the render thread. Both touch the same render target, the
			// same per-frame encoder state and the same retirement counter, so only one may run.
			//
			// ParallelAxis stays None: this entry point is only ever reached from the UI build and the
			// render-tree build on the main thread (PortraitsCache.Get -> Camera.Render -> Render), and the
			// batcher refuses to queue anything else - TryQueue bails out on a non-main-thread call. None of
			// their parallel axes moves a camera render onto a worker, so claiming one would report a
			// blocking relation that does not exist.
			new DuplicateCapability
			{
				Name = "portrait.bake",
				Key = "PortraitBake",
				ParallelAxis = GppParallelAxis.None,
				SelfSettingId = "OptPortraitBakeBatching",
				SelfPatch = "Patches/RimWorldWaylith_CameraTextureBaker_Render",
				Target = "RimWorldWaylith.Rendering.CameraTextureBaker.Render (5-arg)",
				ForeignFields = new[] { "bakeWaitDefer" },
				ForeignLabelKey = "Gpp_Set_BakeWaitDefer",
				Relation = DuplicateRelation.Duplicate,
				DefaultOwner = DuplicateOwner.Self,
				Surgical = true,
				WritesField = true,
				// Both sides drive the same render target and the same in-flight bookkeeping, so unlike
				// every other row they cannot share a single session: ours holds the install until the
				// restart that applies the answer, while the switch stays as the player left it.
				InstallWaitsForForeignOff = true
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
