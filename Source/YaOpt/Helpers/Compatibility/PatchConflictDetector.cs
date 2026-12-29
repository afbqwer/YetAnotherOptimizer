using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimWorld.Utility;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Detects foreign patches on the methods that the cached, replaced and memoised generation
	/// optimizations rely on, so they can default to off while staying enableable.
	/// </summary>
	/// <remarks>
	/// The guards used to live in each patch's <c>Prepare</c>. They only ran when the patch set was
	/// rebuilt and silently skipped the optimization otherwise. Moving the detection here lets the
	/// settings show a consistent reason and lets the player enable the option anyway. The patches'
	/// <c>Prepare</c> now only honors the option state.
	/// </remarks>
	internal static class PatchConflictDetector
	{
		private const string HarModId = "erdelf.HumanoidAlienRaces";
		private const string VefHarmonyId = "OskarPotocki.VEF";
		private const string MvcfHarmonyId = "legodude17.mvcf";
		private const string CommonSenseHarmonyId = "net.avilmask.rimworld.mod.CommonSense";
		private const string AchtungHarmonyId = "net.pardeike.rimworld.mods.achtung";

		// GPP's bake-wait deferral: the class whose prefix sits on the bake entry point, and the owner
		// prefix its harmony instances use ("wowgag.wpp" and its ".xxx" variants).
		private const string GppHarmonyIdPrefix = "wowgag.wpp";
		private const string GppBakeWaitDeferTypeName = "WPP.WppBakeWaitDefer17";

		private static readonly HashSet<string> WarnedDropOnlyPatches = new HashSet<string>();

		private static readonly MethodInfo WaitAutoAttackTarget =
			AccessTools.Method(typeof(JobDriver_Wait), nameof(JobDriver_Wait.CheckForAutoAttack));

		private static readonly MethodInfo EndCurrentJobTarget =
			AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob));

		private static readonly MethodInfo CameraTextureBakerRenderTarget =
			AccessTools.Method(typeof(RimWorldWaylith.Rendering.CameraTextureBaker), "Render", new[]
			{
				typeof(UnityEngine.RenderTexture),
				typeof(System.Collections.Generic.IReadOnlyList<Waylith.Rendering.MeshDrawCommand>),
				typeof(Waylith.Rendering.CameraView),
				typeof(UnityEngine.Rect),
				typeof(UnityEngine.Color?)
			});

		// Resolved once and kept: the deferral flag lives in another mod's assembly, and the settings
		// window rebuilds this detector on every change.
		private static bool _gppBakeWaitDeferResolved;
		private static Type _gppBakeWaitDeferType;
		private static FieldInfo _gppBakeWaitDeferAttachedField;
		private static PropertyInfo _gppBakeWaitDeferAttachedProperty;

		internal static void Refresh()
		{
			HarTraitCandidates.Configure();
			CheckPawnGearSessionCache();
			CheckGenerationDefCache();
			CheckPawnGearHarFastPath();
			CheckPawnApparelPairCache();
			CheckPawnBackstoryMatchCache();
			CheckPawnTraitsHarFastPath();
			CheckSoundOneShotManager();
			CheckFleckCreateInPlace();
			CheckFleckTickLoop();
			CheckDrugPolicyCache();
			CheckDrugScheduleCache();
			CheckPrioritySorterSnapshot();
			CheckReloadAmmoSearch();
			CheckGravshipJobFastExit();
			CheckOxygenJobFastExit();
			CheckShamblerStateCache();
			CheckWaitAutoAttackShortCircuit();
			CheckEnemyPresenceShortCircuit();
			CheckSkipMaintainPosture();
			CheckSleepHediffCache();
			CheckTerrorSourcePrefilter();
			CheckMissingPartsIndex();
			CheckBleedRateTendedFirst();
			CheckIsSolidFastPath();
			CheckPartEfficiencyFastPath();
			CheckStageAtSeverity();
			CheckMakeDriverFactory();
			CheckWorkSpeedStatCache();
			CheckRegionQueryFast();
			CheckRegionProcessorDistFilter();
			CheckRegionProcessorPriorityDistFilter();
			CheckClosestValidatorFirst();
			CheckClosestEarlyOutIterator();
			CheckBeautyFastPath();
			CheckDeteriorationFastPath();
			CheckTempTerrainMerge();
			CheckPawnComputeMatrix();
			CheckPawnRenderPreparation();
			CheckEarlyRenderPrepare();
			CheckRenderTransformCache();
			CheckPawnRenderNodeWorkerGetter();
			CheckParallelMaterialUpdate();
			CheckGraphicTextureCache();
			CheckSkipBundlelessMods();
			CheckPortraitBakeBatching();
			CheckFastThinkKeyAssign();
			CheckDriverConditionCadence();
			CheckPostInheritanceMerge();
			CheckFastSpawned();
			CheckFastCurToil();
			CheckDriverTickToilReuse();
			CheckFastWorldPawn();
			CheckFastTickInterval();
			CheckSlowWorldObjectTick();
			CheckFastThingPhase();

			// Some of the checks above lower an option's default after PrepatcherState.Refresh has already
			// computed the load-time gates. Re-run it so a conflict detected here also closes the gate in
			// the same pass instead of waiting for the next settings refresh.
			PrepatcherState.Refresh();

			// Latch the fast Spawned gate only after conflicts have settled its option. A static readonly
			// field lets CoreCLR fold the check away, so it must not be read before this point.
			SpawnedGate.Lock();
			CurToilGate.Lock();
			VerbTickGate.Lock();
			AllMeleeVerbGate.Lock();
			ThingCompTickGate.Lock();
			HediffCompTickGate.Lock();
			GeneTickGate.Lock();
			WorldObjectCompTickGate.Lock();
			TickIntervalGate.Lock();
			ThingPhaseGate.Lock();
			WorldObjectPeriodGate.Lock();
		}

		/// <summary>
		/// The <c>GenTicks.IsTickInterval</c> body is replaced at load time, so a foreign transpiler written
		/// against the vanilla expression has nothing left to match. Prefixes and postfixes still run around
		/// the replacement, which is why only transpilers are reported.
		/// </summary>
		/// <remarks>
		/// Detection turns the option off, which makes the replacement answer the vanilla expression; it cannot
		/// undo the replacement, which already happened while mod assemblies loaded, before any mod applied
		/// Harmony. The report is therefore a diagnosis, not a rescue: the foreign transpiler still gets the
		/// replaced body as its input.
		/// </remarks>
		private static void CheckFastTickInterval()
		{
			var reasons = new List<string>();
			var target = AccessTools.Method(typeof(GenTicks), nameof(GenTicks.IsTickInterval),
				new[] { typeof(int), typeof(int) });
			if (target == null)
				reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptFastTickInterval));
			else
				PatchConflictGuard.CollectForeignTranspilers(target, reasons);

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptFastTickInterval), reasons);
		}

		/// <summary>
		/// Nothing foreign may touch the <c>WorldObject.UpdateRateTicks</c> getter, whose body this mod replaces
		/// while mod assemblies load.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Both foreign shapes win over the replacement, and neither multiplies with it. A postfix receives the
		/// answer in <c>__result</c> and overwrites it; a transpiler that rewrites every <c>ret</c> - which is
		/// what GPP's does, rather than matching the vanilla expression - routes the answer through a call of
		/// its own that can overwrite it just the same. Either way the number the game reads is theirs, so this
		/// option would show as enabled while doing nothing. That is why a conflict turns it off rather than
		/// merging the two periods.
		/// </para>
		/// <para>
		/// Replacing the body first does not make them skip it: a Prepatcher body swap is invisible to
		/// <c>Harmony.GetPatchInfo</c>, so a transpiler written for the vanilla getter still installs.
		/// </para>
		/// </remarks>
		private static void CheckSlowWorldObjectTick()
		{
			var reasons = new List<string>();
			var target = AccessTools.Method(typeof(WorldObject),
				"get_" + nameof(WorldObject.UpdateRateTicks));
			if (target == null)
				reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptSlowWorldObjectTick));
			else
			{
				PatchConflictGuard.CollectForeignTranspilers(target, reasons);
				PatchConflictGuard.CollectForeignPostfixConflicts(target, reasons);
			}

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptSlowWorldObjectTick), reasons);
		}

		/// <summary>
		/// The two <c>Gen</c> extensions that answer a thing's tick phase are replaced at load time, so a
		/// foreign transpiler written against their vanilla bodies has nothing left to match.
		/// </summary>
		/// <remarks>
		/// As with the tick interval, turning the option off restores the vanilla answer but not the anchors:
		/// the replacement happened while mod assemblies loaded, before the foreign transpiler ran.
		/// <c>Thing.DoTick</c> is rewritten as well, but its rewrite matches the surrounding instructions
		/// defensively and leaves the method untouched when the shape differs, so a foreign transpiler there
		/// is reported by that patch itself rather than disabling the whole option here.
		/// </remarks>
		private static void CheckFastThingPhase()
		{
			var reasons = new List<string>();
			var offset = AccessTools.Method(typeof(Gen), nameof(Gen.HashOffset), new[] { typeof(Thing) });
			var offsetTicks = AccessTools.Method(typeof(Gen), nameof(Gen.HashOffsetTicks),
				new[] { typeof(Thing) });
			if (offset == null || offsetTicks == null)
			{
				reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptFastThingPhase));
			}
			else
			{
				PatchConflictGuard.CollectForeignTranspilers(offset, reasons);
				PatchConflictGuard.CollectForeignTranspilers(offsetTicks, reasons);
			}

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptFastThingPhase), reasons);
		}

		/// <summary>
		/// The <c>Thing.Spawned</c> body is replaced at load time, so a foreign transpiler written against
		/// the vanilla instructions has nothing to match. Prefixes and postfixes still run around the
		/// replacement, which is why only transpilers are reported.
		/// </summary>
		private static void CheckFastSpawned()
		{
			var reasons = new List<string>();
			var target = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Spawned));
			if (target == null)
				reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptFastSpawned));
			else
				PatchConflictGuard.CollectForeignTranspilers(target, reasons);

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptFastSpawned), reasons);
		}

		/// <summary>
		/// The <c>JobDriver.CurToil</c> and <c>HaveCurToil</c> bodies are replaced at load time, so a
		/// foreign transpiler written against the vanilla instructions has nothing to match. Prefixes
		/// and postfixes still run around the replacements, which is why only transpilers are reported.
		/// The replacements also read <c>Pawn.jobs.curJob</c> directly instead of going through
		/// <c>Pawn.CurJob</c> (<c>jobs?.curJob</c>), so any foreign Harmony patch on that getter is a
		/// conflict and disables the option. Other mods replacing the bodies directly through Prepatcher
		/// cannot be seen from here, the same blind spot as the other load-time replacements.
		/// </summary>
		private static void CheckFastCurToil()
		{
			var reasons = new List<string>();
			var curToil = AccessTools.Method(typeof(Verse.AI.JobDriver), "get_CurToil", Type.EmptyTypes);
			if (curToil == null)
				reasons.Add("目标方法缺失：JobDriver.CurToil");
			else
				PatchConflictGuard.CollectForeignTranspilers(curToil, reasons);

			var haveCurToil = AccessTools.Method(typeof(Verse.AI.JobDriver), "get_HaveCurToil", Type.EmptyTypes);
			if (haveCurToil == null)
				reasons.Add("目标方法缺失：JobDriver.HaveCurToil");
			else
				PatchConflictGuard.CollectForeignTranspilers(haveCurToil, reasons);

			var curJob = AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.CurJob));
			if (curJob == null)
				reasons.Add("目标方法缺失：Pawn.CurJob");
			else
			{
				PatchConflictGuard.CollectForeignConflicts(curJob, includeAll: true, reasons);
				PatchConflictGuard.CollectForeignFinalizers(curJob, reasons);
			}

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptFastCurToil), reasons);
		}

		/// <summary>
		/// The transpiler rewrites repeated <c>get_CurToil</c> call sites inside
		/// <c>JobDriver.DriverTick</c>, so a foreign transpiler on that method can anchor instructions
		/// the rewrite moved or dropped. Prefixes and postfixes around <c>DriverTick</c> compose with
		/// the rewritten body and are not conflicts.
		/// </summary>
		/// <remarks>
		/// Every foreign patch on <c>get_CurToil</c> counts: a prefix or postfix changes the value the
		/// local would cache, and a transpiler or finalizer edits the getter the retained comparison
		/// still calls. The retained post-callback comparison reads the live getter, so its result
		/// must match what the rest of the driver sees.
		/// </remarks>
		private static void CheckDriverTickToilReuse()
		{
			var reasons = new List<string>();
			var tick = AccessTools.Method(typeof(JobDriver), nameof(JobDriver.DriverTick));
			if (tick == null)
				reasons.Add("目标方法缺失：JobDriver.DriverTick");
			else
				PatchConflictGuard.CollectForeignTranspilers(tick, reasons);

			var curToil = AccessTools.Method(typeof(JobDriver), "get_CurToil", Type.EmptyTypes);
			if (curToil == null)
				reasons.Add("目标方法缺失：JobDriver.CurToil");
			else
			{
				PatchConflictGuard.CollectForeignConflicts(curToil, includeAll: true, reasons);
				PatchConflictGuard.CollectForeignFinalizers(curToil, reasons);
			}

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptDriverTickToilReuse), reasons);
		}

		/// <summary>
		/// Both world-pawn targets get an IL prepend, so the original body is preserved and only a foreign
		/// transpiler that anchors on the entry sequence is at risk. A prefix that returns a value still
		/// bypasses the body entirely, and postfixes still run.
		/// </summary>
		private static void CheckFastWorldPawn()
		{
			var reasons = new List<string>();

			var isWorldPawn = AccessTools.Method(typeof(WorldPawnsUtility),
				nameof(WorldPawnsUtility.IsWorldPawn));
			if (isWorldPawn == null)
				reasons.Add("目标方法缺失：WorldPawnsUtility.IsWorldPawn");
			else
				PatchConflictGuard.CollectForeignTranspilers(isWorldPawn, reasons);

			var suspended = AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.Suspended));
			if (suspended == null)
				reasons.Add("目标方法缺失：Pawn.Suspended");
			else
				PatchConflictGuard.CollectForeignTranspilers(suspended, reasons);

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptFastWorldPawn), reasons);
		}

		/// <summary>
		/// The session cache and the pawn gear rebuild both answer the same apparel lookups. When the
		/// rebuild owns the methods the session cache patches are not installed, so there is nothing to
		/// detect.
		/// </summary>
		private static void CheckPawnGearSessionCache()
		{
			if (PawnGearRebuildCompat.Ready)
				return;

			Check(nameof(YaOptSettings.OptPawnGearSessionCache), includeAll: true,
				AccessTools.Method(typeof(ApparelUtility), nameof(ApparelUtility.HasPartsToWear)),
				AccessTools.Method(typeof(PawnApparelGenerator), "CanUseStuff"),
				AccessTools.Method(typeof(PawnWeaponGenerator), "GetCommonality"),
				AccessTools.Method(typeof(GenTemperature), nameof(GenTemperature.SafeTemperatureRange),
					new[] { typeof(Pawn), typeof(List<ThingStuffPair>) }));
		}

		private static void CheckGenerationDefCache()
		{
			Check(nameof(YaOptSettings.OptGenerationDefCache), includeAll: false,
				AccessTools.Method(typeof(GenStuff), nameof(GenStuff.AllowedStuffsFor)),
				AccessTools.Method(typeof(StatWorker_MarketValue), nameof(StatWorker_MarketValue.CalculableRecipe)),
				AccessTools.Method(typeof(PawnWeaponGenerator), nameof(PawnWeaponGenerator.IsDerpWeapon)));
		}

		private static void CheckPawnGearHarFastPath()
		{
			if (!YaOptGlobal.HasMod(HarModId))
				return;

			var cachedData = TypeLookup.Get("AlienRace.CachedData");
			var har = TypeLookup.Get("AlienRace.HarmonyPatches");
			CheckReplacement(nameof(YaOptSettings.OptPawnGearHarFastPath),
				cachedData == null
					? null
					: AccessTools.Method(cachedData, "GetApparelFromApparelProps",
						new[] { typeof(ApparelProperties) }),
				har == null ? null : AccessTools.Method(har, "PawnCanWearPostfix"));
		}

		private static void CheckPawnApparelPairCache()
		{
			CheckReplacement(nameof(YaOptSettings.OptPawnApparelPairCache),
				AccessTools.Method(typeof(PawnApparelGenerator), "CanUsePair"));
		}

		private static void CheckPawnBackstoryMatchCache()
		{
			CheckReplacement(nameof(YaOptSettings.OptPawnBackstoryMatchCache),
				AccessTools.Method(typeof(BackstoryCategoryFilter), nameof(BackstoryCategoryFilter.Matches),
					new[] { typeof(BackstoryDef) }));
		}

		private static void CheckPawnTraitsHarFastPath()
		{
			if (!YaOptGlobal.HasMod(HarModId))
				return;

			var har = TypeLookup.Get("AlienRace.HarmonyPatches");
			CheckReplacement(nameof(YaOptSettings.OptPawnTraitsHarFastPath),
				har == null
					? null
					: AccessTools.Method(har, "GenerateTraitsValidator",
						new[] { typeof(List<TraitDef>), typeof(Pawn) }));
		}

		private static void CheckSoundOneShotManager()
		{
			Check(nameof(YaOptSettings.OptSoundOneShotManager), includeAll: false,
				AccessTools.Method(typeof(SampleOneShotManager), nameof(SampleOneShotManager.CanAddPlayingOneShot)),
				AccessTools.Method(typeof(SampleOneShotManager), nameof(SampleOneShotManager.SampleOneShotManagerUpdate)),
				AccessTools.Method(typeof(SampleOneShotManager), nameof(SampleOneShotManager.TryAddPlayingOneShot)));
		}

		private static void CheckFleckCreateInPlace()
		{
			Check(nameof(YaOptSettings.OptFleckCreateInPlace), includeAll: false,
				AccessTools.Method(typeof(FleckManager), nameof(FleckManager.CreateFleck)),
				AccessTools.Method(typeof(FleckSystemStatic), nameof(FleckSystem.CreateFleck)),
				AccessTools.Method(typeof(FleckSystemThrown), nameof(FleckSystem.CreateFleck)),
				AccessTools.Method(typeof(FleckSystemSplash), nameof(FleckSystem.CreateFleck)));
		}

		private static void CheckFleckTickLoop()
		{
			Check(nameof(YaOptSettings.OptFleckTickLoop), includeAll: false,
				AccessTools.Method(typeof(FleckManager), nameof(FleckManager.FleckManagerTick)),
				AccessTools.Method(typeof(FleckSystemStatic), nameof(FleckSystem.Tick)),
				AccessTools.Method(typeof(FleckSystemThrown), nameof(FleckSystem.Tick)),
				AccessTools.Method(typeof(FleckSystemSplash), nameof(FleckSystem.Tick)));
		}

		/// <summary>
		/// The drug policy index and the priority memo both short-circuit the original on a hit, so a
		/// foreign transpiler or short-circuiting prefix would be skipped. Plain instrumentation
		/// prefixes and postfixes coexist and are not treated as conflicts.
		/// </summary>
		private static void CheckDrugPolicyCache()
		{
			Check(nameof(YaOptSettings.OptDrugPolicyCache), includeAll: false,
				AccessTools.Method(typeof(DrugPolicy), "get_Item", new[] { typeof(ThingDef) }),
				AccessTools.Method(typeof(JobGiver_TakeDrugsForDrugPolicy),
					nameof(JobGiver_TakeDrugsForDrugPolicy.GetPriority)),
				AccessTools.Method(typeof(JobGiver_MoveDrugsToInventory),
					nameof(JobGiver_MoveDrugsToInventory.GetPriority)));
		}

		/// <summary>
		/// The scheduled-drug result cache short-circuits the tracker method on a hit, so a foreign
		/// transpiler or short-circuiting prefix would be skipped.
		/// </summary>
		private static void CheckDrugScheduleCache()
		{
			Check(nameof(YaOptSettings.OptDrugScheduleCache), includeAll: false,
				AccessTools.Method(typeof(Pawn_DrugPolicyTracker),
					nameof(Pawn_DrugPolicyTracker.ShouldTryToTakeScheduledNow)));
		}

		/// <summary>
		/// The priority snapshot replaces the sorter body, so any transpiler on it would be bypassed.
		/// </summary>
		private static void CheckPrioritySorterSnapshot()
		{
			Check(nameof(YaOptSettings.OptPrioritySorterSnapshot), includeAll: false,
				AccessTools.Method(typeof(ThinkNode_PrioritySorter),
					nameof(ThinkNode_PrioritySorter.TryIssueJobPackage)));
		}

		/// <summary>
		/// The ammo search replaces the whole body of <c>FindEnoughAmmo</c> with its own copy of the
		/// <c>FindEnoughReservableThings</c> traversal, so foreign patches on the entry point and on the
		/// traversal helper are bypassed for reload searches. Any foreign patch on the helper, including
		/// postfixes and finalizers, is treated as a conflict.
		/// </summary>
		private static void CheckReloadAmmoSearch()
		{
			var reasons = new List<string>();
			var findEnoughAmmo = AccessTools.Method(typeof(ReloadableUtility),
				nameof(ReloadableUtility.FindEnoughAmmo));
			if (findEnoughAmmo == null)
				reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptReloadAmmoSearch));
			else
				PatchConflictGuard.CollectForeignSkippedByPrefix(findEnoughAmmo, Priority.Normal, reasons);

			var findEnoughReservable = AccessTools.Method(typeof(RefuelWorkGiverUtility),
				nameof(RefuelWorkGiverUtility.FindEnoughReservableThings));
			if (findEnoughReservable != null)
			{
				PatchConflictGuard.CollectForeignConflicts(findEnoughReservable, includeAll: true, reasons);
				PatchConflictGuard.CollectForeignFinalizers(findEnoughReservable, reasons);
			}

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptReloadAmmoSearch), reasons);
		}

		private static void CheckGravshipJobFastExit()
		{
			if (!ModsConfig.OdysseyActive)
				return;

			var target = AccessTools.Method(typeof(JobGiver_BoardOrLeaveGravship), "TryGiveJob");
			var reasons = new List<string>();
			if (target == null)
			{
				reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptGravshipJobFastExit));
			}
			else
			{
				PatchConflictGuard.CollectForeignConflicts(target, includeAll: false, reasons,
					IsCompatibleVveGravshipPatch);
			}

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptGravshipJobFastExit), reasons);
		}

		private static bool IsCompatibleVveGravshipPatch(MethodBase target, Patch patch)
		{
			// VVE only replaces the engine-list provider; FirstOrDefault and job control flow stay intact.
			return target.Name == "TryGiveJob" &&
				patch.owner == "vanillaexpanded.gravship" &&
				patch.PatchMethod?.DeclaringType?.FullName ==
					"VanillaGravshipExpanded.JobGiver_BoardOrLeaveGravship_TryGiveJob_Patch" &&
				patch.PatchMethod.Name == "Transpiler";
		}

		private static void CheckOxygenJobFastExit()
		{
			if (!ModsConfig.OdysseyActive)
				return;

			Check(nameof(YaOptSettings.OptOxygenJobFastExit), includeAll: false,
				AccessTools.Method(typeof(JobGiver_FindOxygen), "TryGiveJob"));
		}

		private static void CheckShamblerStateCache()
		{
			if (!ModsConfig.AnomalyActive)
				return;

			Check(nameof(YaOptSettings.OptShamblerStateCache), includeAll: true,
				AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.IsShambler)));
		}

		/// <summary>
		/// The wait prefix returns false at <see cref="Priority.Low"/> when it skips the 9-cell scan,
		/// which also skips every foreign prefix ordered after it and the original body.
		/// </summary>
		private static void CheckWaitAutoAttackShortCircuit()
		{
			var reasons = new List<string>();
			if (WaitAutoAttackTarget == null)
			{
				reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptWaitAutoAttackShortCircuit));
			}
			else
			{
				PatchConflictGuard.CollectForeignSkippedByPrefix(WaitAutoAttackTarget, Priority.Low, reasons,
					IsCompatibleWaitAutoAttackPatch);
			}

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptWaitAutoAttackShortCircuit), reasons);
		}

		/// <summary>
		/// VEF and MVCF only rewrite the ranged target lookup behind the <c>Wait_Combat</c> branch.
		/// YaOpt never skips that job def, so those instructions still run whenever their branch can
		/// be reached. MVCF's reload prefix also runs before YaOpt's Low-priority prefix and may
		/// legitimately replace the whole method itself.
		/// </summary>
		private static bool IsCompatibleWaitAutoAttackPatch(MethodBase target, Patch patch)
		{
			if (target != WaitAutoAttackTarget || patch?.PatchMethod == null)
				return false;

			var declaringType = patch.PatchMethod.DeclaringType?.FullName;
			var methodName = patch.PatchMethod.Name;
			if (patch.owner == VefHarmonyId)
			{
				return declaringType ==
					"VEF.Weapons.VanillaExpandedFramework_JobDriver_Wait_CheckForAutoAttack_Patch" &&
					methodName == "Transpiler";
			}

			if (patch.owner == MvcfHarmonyId)
			{
				return (declaringType == "MVCF.PatchSets.PatchSet_TargetFinder" &&
						methodName == "BestTargetTranspiler") ||
					(declaringType == "MVCF.PatchSets.PatchSet_Reloading" &&
					 methodName == "PreCheckAutoAttack" && patch.priority > Priority.Low);
			}

			return false;
		}

		/// <summary>
		/// The transpiler rewrites the <c>EnemiesAreNearby</c> call operand at four call sites, so a
		/// foreign transpiler that anchors the same call could see a method it does not expect. Prefixes
		/// and postfixes still compose and are not treated as conflicts.
		/// </summary>
		private static void CheckEnemyPresenceShortCircuit()
		{
			var reasons = new List<string>();
			var targets = new[]
			{
				AccessTools.Method(typeof(Pawn_MindState), nameof(Pawn_MindState.MindStateTickInterval)),
				AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.JobTrackerTickInterval)),
				AccessTools.Method(typeof(ThinkNode_ConditionalUnderCombatPressure), "Satisfied"),
				AccessTools.Method(typeof(CompHunterDrone), nameof(CompHunterDrone.CompTickInterval))
			};
			for (var i = 0; i < targets.Length; i++)
			{
				if (targets[i] == null)
				{
					reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptEnemyPresenceShortCircuit));
					continue;
				}
				PatchConflictGuard.CollectForeignTranspilers(targets[i], reasons);
			}

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptEnemyPresenceShortCircuit), reasons);
		}

		/// <summary>
		/// The transpiler swaps only the <c>pather.Moving</c> read. Foreign transpilers elsewhere in
		/// <c>EndCurrentJob</c> compose with that single instruction replacement, and a prefix that
		/// only queues work without returning false does not bypass it. Known patches of that shape
		/// are whitelisted by their exact owner and patch method.
		/// </summary>
		private static void CheckSkipMaintainPosture()
		{
			var reasons = new List<string>();
			if (EndCurrentJobTarget == null)
			{
				reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptSkipMaintainPosture));
			}
			else
			{
				PatchConflictGuard.CollectForeignConflicts(EndCurrentJobTarget, includeAll: false, reasons,
					IsCompatibleEndCurrentJobPatch);
			}

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptSkipMaintainPosture), reasons);
		}

		private static bool IsCompatibleEndCurrentJobPatch(MethodBase target, Patch patch)
		{
			if (target != EndCurrentJobTarget || patch?.PatchMethod == null)
				return false;

			var declaringType = patch.PatchMethod.DeclaringType?.FullName;
			var methodName = patch.PatchMethod.Name;
			if (patch.owner == CommonSenseHarmonyId)
			{
				return declaringType ==
					"CommonSense.OpportunisticTasks+Pawn_JobTracker_EndCurrentJob_CommonSensePatch" &&
					methodName == "Prefix";
			}

			if (patch.owner == AchtungHarmonyId)
			{
				// Achtung inserts ForcedJob.ContinueJob after CleanupCurrentJob and does not touch
				// the pather.Moving instruction replaced by this optimization.
				return declaringType == "AchtungMod.Pawn_JobTracker_EndCurrentJob_Patch" &&
					methodName == "Transpiler";
			}

			return false;
		}

		/// <summary>
		/// The sleep cache replays a skipped original, so a foreign postfix already ran once while the
		/// value was produced and would run again on every replay. Every foreign patch type conflicts.
		/// </summary>
		private static void CheckSleepHediffCache()
		{
			Check(nameof(YaOptSettings.OptSleepHediffCache), includeAll: true,
				AccessTools.Method(typeof(HediffSet), nameof(HediffSet.HasHediffBlocksSleeping)),
				AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.Deathresting)));
		}

		/// <summary>
		/// The bleed-rate prefix returns false at <see cref="Priority.Low"/> for a tended or permanent
		/// injury, which skips the original getter and every foreign transpiler or later prefix on it.
		/// A mod that supplies a non-zero bleed rate for those injuries would be silently skipped.
		/// </summary>
		private static void CheckBleedRateTendedFirst()
		{
			var reasons = new List<string>();
			var target = AccessTools.PropertyGetter(typeof(Hediff_Injury), nameof(Hediff_Injury.BleedRate));
			if (target == null)
				reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptBleedRateTendedFirst));
			else
				PatchConflictGuard.CollectForeignSkippedByPrefix(target, Priority.Low, reasons);

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptBleedRateTendedFirst), reasons);
		}

		/// <summary>
		/// The solid-part prefix returns false at <see cref="Priority.Low"/> when the hediff list has no
		/// added part, which skips the original body and every foreign transpiler or later prefix on it.
		/// A mod that computes solidity from its own state would be silently skipped.
		/// </summary>
		private static void CheckIsSolidFastPath()
		{
			var reasons = new List<string>();
			var target = AccessTools.Method(typeof(BodyPartDef), nameof(BodyPartDef.IsSolid));
			if (target == null)
				reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptIsSolidFastPath));
			else
				PatchConflictGuard.CollectForeignSkippedByPrefix(target, Priority.Low, reasons);

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptIsSolidFastPath), reasons);
		}

		/// <summary>
		/// The terror prefix returns false at <see cref="Priority.Low"/> for things that cannot have a
		/// positive terror source, which skips the original body and every foreign transpiler or later
		/// prefix on <c>TerrorUtility.TryCreateTerrorThought</c>. A mod that supplies the value from
		/// somewhere other than the stat's def lists would be silently skipped.
		/// </summary>
		private static void CheckTerrorSourcePrefilter()
		{
			var reasons = new List<string>();
			var target = AccessTools.Method(typeof(TerrorUtility), nameof(TerrorUtility.TryCreateTerrorThought));
			if (target == null)
				reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptTerrorSourcePrefilter));
			else
				PatchConflictGuard.CollectForeignSkippedByPrefix(target, Priority.Low, reasons);

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptTerrorSourcePrefilter), reasons);
		}

		/// <summary>
		/// Both body-part prefixes return false at <see cref="Priority.Low"/> once no part is missing,
		/// which skips the original scan and every foreign transpiler or later prefix on those methods.
		/// </summary>
		private static void CheckMissingPartsIndex()
		{
			var reasons = new List<string>();
			const string Setting = nameof(YaOptSettings.OptMissingPartsIndex);

			CheckSkipped(AccessTools.Method(typeof(HediffSet), nameof(HediffSet.GetNotMissingParts)),
				IsCompatibleBodyReferenceTranspiler);
			CheckSkipped(AccessTools.Method(typeof(HediffSet), nameof(HediffSet.PartIsMissing)));
			CheckSkipped(AccessTools.Method(typeof(HediffSet), nameof(HediffSet.HasDirectlyAddedPartFor)));
			CheckSkipped(AccessTools.Method(typeof(HediffSet), nameof(HediffSet.GetDirectlyAddedPartFor)));
			CheckSkipped(AccessTools.Method(typeof(HediffSet),
				nameof(HediffSet.PartOrAnyAncestorHasDirectlyAddedParts)));
			CheckSkipped(AccessTools.Method(typeof(HediffSet), nameof(HediffSet.GetPartHealth)));
			CheckSkipped(AccessTools.PropertyGetter(typeof(Hediff_MissingPart), "ParentIsMissing"));
			CheckSkipped(AccessTools.PropertyGetter(typeof(BodyPartRecord), nameof(BodyPartRecord.Index)));

			// The missing-part lookup is rewritten at its call site rather than on the callee. The callee's
			// two closed instances share one native body, so a patch on either of them answers for both -
			// and answers null for the added-part caller.
			//
			// A foreign transpiler on the host method, or a prefix that skips its body, cannot corrupt the
			// rewrite: it replaces one call operand and unpatches itself when that call is not there, so the
			// worst case is the vanilla scan. Logged instead of banned - a conflict here would switch the
			// whole index off for every pawn because one mod touches one method. HAR's body-reference
			// transpiler only swaps the pawn.def.race.body field chain for the life-stage body; it leaves the
			// call operand alone, so it is filtered out just like on the other HediffSet methods.
			var cacheMissingParts =
				AccessTools.Method(typeof(HediffSet), "CacheMissingPartsCommonAncestors");
			if (cacheMissingParts == null)
				reasons.Add("目标方法缺失：" + Setting);
			else
				WarnDropOnlyPatches(cacheMissingParts, Setting, IsCompatibleBodyReferenceTranspiler);

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(Setting, reasons);

			void CheckSkipped(MethodBase target,
				System.Func<MethodBase, Patch, bool> compatiblePatch = null)
			{
				if (target == null)
					reasons.Add("目标方法缺失：" + Setting);
				else
					PatchConflictGuard.CollectForeignSkippedByPrefix(target, Priority.Low, reasons,
						compatiblePatch);
			}
		}

		/// <summary>
		/// HAR rewrites <c>pawn.def.race.body</c> to the current life-stage body in every Assembly-CSharp
		/// method and accessor that reads that field, including the bodies of
		/// <c>HediffSet.GetNotMissingParts</c> and <c>HediffSet.CacheMissingPartsCommonAncestors</c>.
		/// The index resolves the same body into its state, so a skip that drops that rewrite still
		/// enumerates the body the game walks. On the host method the transpiler only swaps the field-load
		/// chain and never touches the <c>GetFirstHediffMatchingPart</c> call operand our rewrite targets,
		/// so the two transpilers compose. Any other transpiler on these methods stays a conflict.
		/// </summary>
		private static bool IsCompatibleBodyReferenceTranspiler(MethodBase target, Patch patch)
		{
			var method = patch?.PatchMethod;
			return method != null && method.Name == "BodyReferenceTranspiler" &&
				method.DeclaringType?.FullName == "AlienRace.HarmonyPatches";
		}

		/// <summary>
		/// Logs, once per session, the foreign patches that can take a call-site rewrite away. They are not
		/// conflicts: the rewrite is fail-safe, so losing it costs the speedup and nothing else.
		/// <paramref name="compatiblePatch"/> removes patches known not to disturb the rewrite.
		/// </summary>
		private static void WarnDropOnlyPatches(MethodBase target, string settingId,
			System.Func<MethodBase, Patch, bool> compatiblePatch = null)
		{
			var patches = new List<string>();
			PatchConflictGuard.CollectForeignTranspilersAndSkippingPrefixes(target, patches,
				compatiblePatch);
			for (var i = 0; i < patches.Count; i++)
			{
				var line = patches[i] + " - " + settingId + " stays enabled, the call-site rewrite may be dropped";
				if (!WarnedDropOnlyPatches.Add(line))
					continue;
				YaOptMod.Warning(line);
			}
		}

		/// <summary>
		/// The part-efficiency prefix returns false at <see cref="Priority.Low"/>, skipping the original
		/// method and every foreign transpiler or later prefix on it. A mod that changes part efficiency
		/// through its own state would be silently skipped.
		/// </summary>
		private static void CheckPartEfficiencyFastPath()
		{
			var reasons = new List<string>();
			var target = AccessTools.Method(typeof(PawnCapacityUtility),
				nameof(PawnCapacityUtility.CalculatePartEfficiency));
			if (target == null)
				reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptPartEfficiencyFastPath));
			else
				PatchConflictGuard.CollectForeignSkippedByPrefix(target, Priority.Low, reasons);

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptPartEfficiencyFastPath), reasons);
		}

		/// <summary>
		/// The stage-lookup optimization rewrites the loop region. Another transpiler on the same method can
		/// change the shape, so only transpilers are reported; prefixes and postfixes run around the
		/// rebuilt body and are harmless.
		/// </summary>
		private static void CheckStageAtSeverity()
		{
			var reasons = new List<string>();
			var target = AccessTools.Method(typeof(HediffDef), nameof(HediffDef.StageAtSeverity));
			if (target == null)
				reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptStageAtSeverityBinary));
			else
				PatchConflictGuard.CollectForeignTranspilers(target, reasons);

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptStageAtSeverityBinary), reasons);
		}

		/// <summary>
		/// The factory prefix returns false at <see cref="Priority.Low"/> on a cache hit, which skips
		/// the original body and every foreign transpiler or later prefix on <c>Job.MakeDriver</c>.
		/// </summary>
		private static void CheckMakeDriverFactory()
		{
			var reasons = new List<string>();
			var target = AccessTools.Method(typeof(Job), nameof(Job.MakeDriver));
			if (target == null)
				reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptMakeDriverFactory));
			else
				PatchConflictGuard.CollectForeignSkippedByPrefix(target, Priority.Low, reasons);

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptMakeDriverFactory), reasons);
		}

		/// <summary>
		/// The interval prefix keeps running the original body, but it mutates the stat def's
		/// cacheability and competes over the call arguments. A transpiler-only check flags the
		/// incompatible case without letting harmless instrumentation prefixes disable the option.
		/// </summary>
		private static void CheckWorkSpeedStatCache()
		{
			var reasons = new List<string>();
			var target = AccessTools.Method(typeof(StatWorker), nameof(StatWorker.GetValue),
				new[] { typeof(Thing), typeof(bool), typeof(int) });
			if (target == null)
				reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptWorkSpeedStatCache));
			else
				PatchConflictGuard.CollectForeignTranspilers(target, reasons);

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptWorkSpeedStatCache), reasons);
		}

		/// <summary>
		/// The region fast path loses two kinds of foreign patch. It replaces the bodies of
		/// <c>RegionAt</c>, <c>RoomAt</c>, <c>GetRoom</c> and <c>GetValidRegionAt</c>, so a transpiler
		/// written against the vanilla instructions has nothing to match, and it prepends a call to the
		/// dirty and rebuild bodies, where a prefix that skips the original skips the added call too.
		/// The flattened entry points also stop calling <c>DistrictAt</c>, <c>GetDistrict</c>,
		/// <c>RegionAt</c> and <c>GetValidRegionAt</c> on the fast path, so a skip-capable prefix or a
		/// transpiler on them never runs for those lookups.
		/// </summary>
		/// <remarks>
		/// Only transpilers and prefixes that return bool are reported. A void prefix or a postfix still
		/// runs wherever the method is still called, and where it is bypassed it only loses its
		/// instrumentation, not a decision.
		/// </remarks>
		private static void CheckRegionQueryFast()
		{
			var reasons = new List<string>();
			var affected = new[]
			{
				AccessTools.Method(typeof(RegionAndRoomQuery), nameof(RegionAndRoomQuery.RegionAt),
					new[] { typeof(IntVec3), typeof(Map), typeof(RegionType) }),
				AccessTools.Method(typeof(RegionAndRoomQuery), nameof(RegionAndRoomQuery.DistrictAt),
					new[] { typeof(IntVec3), typeof(Map), typeof(RegionType) }),
				AccessTools.Method(typeof(RegionAndRoomQuery), "RoomAt",
					new[] { typeof(IntVec3), typeof(Map), typeof(RegionType) }),
				AccessTools.Method(typeof(RegionAndRoomQuery), "GetDistrict",
					new[] { typeof(Thing), typeof(RegionType) }),
				AccessTools.Method(typeof(RegionAndRoomQuery), "GetRoom",
					new[] { typeof(Thing), typeof(RegionType) }),
				AccessTools.Method(typeof(RegionGrid), nameof(RegionGrid.GetValidRegionAt),
					new[] { typeof(IntVec3) }),
				AccessTools.Method(typeof(RegionAndRoomUpdater),
					nameof(RegionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms)),
				AccessTools.Method(typeof(RegionDirtyer), "SetRegionDirty", new[]
				{
					typeof(Region), typeof(bool)
				}),
				AccessTools.Method(typeof(RegionDirtyer), "Notify_WalkabilityChanged", new[]
				{
					typeof(IntVec3), typeof(bool)
				}),
				AccessTools.Method(typeof(RegionDirtyer), "SetAllDirty"),
			};
			foreach (var target in affected)
			{
				if (target == null)
					reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptRegionQueryFast));
				else
					PatchConflictGuard.CollectForeignTranspilersAndSkippingPrefixes(target, reasons);
			}

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptRegionQueryFast), reasons);
		}

		/// <summary>
		/// The distance-first guard skips reachability calls for things that vanilla cannot select,
		/// so a foreign prefix or transpiler on that method would not see those calls. A foreign
		/// transpiler on <c>ProcessThing</c> itself can also reshape the body past our IL check.
		/// </summary>
		private static void CheckRegionProcessorDistFilter()
		{
			Check(nameof(YaOptSettings.OptRegionProcessorDistFilter), includeAll: false,
				AccessTools.Method(typeof(ReachabilityWithinRegion),
					nameof(ReachabilityWithinRegion.ThingFromRegionListerReachable)),
				AccessTools.Method(typeof(RegionProcessorClosestThingReachable), "ProcessThing"));
		}

		/// <summary>
		/// The prioritized distance guard skips both reachability and the priority getter for things
		/// beyond the maximum distance. <c>StealAIUtility.GetValue</c> is the known priority getter on
		/// the hot steal scan; arbitrary delegates passed by other callers cannot be enumerated here.
		/// </summary>
		/// <remarks>
		/// <c>includeAll</c> stays false on purpose for the getter. A postfix or a later prefix that
		/// only rescales the returned value cannot make an out-of-range Thing selectable, because the
		/// distance bound rejects it before any value is compared; only a transpiler or a
		/// short-circuiting prefix can change which Things are considered or add side effects. Do not
		/// raise this to <c>true</c> to match the body-replacing checks elsewhere in this file - those
		/// discard the whole method, this one only skips calls for Things that cannot be selected.
		/// </remarks>
		private static void CheckRegionProcessorPriorityDistFilter()
		{
			Check(nameof(YaOptSettings.OptRegionProcessorPriorityDistFilter), includeAll: false,
				AccessTools.Method(typeof(ReachabilityWithinRegion),
					nameof(ReachabilityWithinRegion.ThingFromRegionListerReachable)),
				AccessTools.Method(typeof(RegionProcessorClosestThingReachable), "ProcessThing"),
				AccessTools.Method(typeof(StealAIUtility), nameof(StealAIUtility.GetValue)));
		}

		/// <summary>
		/// The rewrite moves the validator guard to the head of two compiler-generated local functions,
		/// so a foreign transpiler that anchors the guard's instructions would find them relocated.
		/// Prefixes and postfixes compose and are not treated as conflicts.
		/// </summary>
		private static void CheckClosestValidatorFirst()
		{
			Check(nameof(YaOptSettings.OptClosestValidatorFirst), includeAll: false,
				ClosestSearchValidatorOrder.FindLocalFunction(
					ClosestSearchValidatorOrder.GlobalReachableValidateThingPrefix),
				ClosestSearchValidatorOrder.FindLocalFunction(
					ClosestSearchValidatorOrder.ReachableGlobalValidatorPrefix));
		}

		/// <summary>
		/// The rewrite swaps the <c>EnumerableNullOrEmpty</c> call inside <c>GenClosest.EarlyOutSearch</c>
		/// for a helper call that also receives the request, so a foreign body-rewriting patch on that
		/// method (the same scope as <see cref="CheckClosestValidatorFirst"/>) may anchor instructions
		/// this rewrite moves.
		/// </summary>
		private static void CheckClosestEarlyOutIterator()
		{
			Check(nameof(YaOptSettings.OptClosestEarlyOutIteratorCheck), includeAll: false,
				AccessTools.Method(typeof(GenClosest), "EarlyOutSearch"));
		}

		/// <summary>
		/// The beauty fast path replaces the body of <c>AverageBeautyPerceptible</c> outright, so any
		/// foreign patch on it - prefix, postfix or transpiler - would be bypassed.
		/// </summary>
		private static void CheckBeautyFastPath()
		{
			Check(nameof(YaOptSettings.OptBeautyFastPath), includeAll: true,
				AccessTools.Method(typeof(BeautyUtility), nameof(BeautyUtility.AverageBeautyPerceptible)));
		}

		/// <summary>
		/// The deterioration fast path replaces the bodies of <c>TryDoDeteriorate</c> and the
		/// five-argument <c>FinalDeteriorationRate</c> overload, so a skip-capable prefix or a transpiler
		/// on either is bypassed.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Postfixes on both methods are not conflicts: Harmony runs postfixes even when a prefix skipped
		/// the original, and the fast path has already finished the original's work before returning
		/// false. That is what keeps Vanilla Furniture Expanded - Factory compatible: its postfix applies
		/// environmental effects to an unroofed <c>Building_Conveyor</c> and still runs with the original
		/// arguments, and its inner calls to <c>FinalDeteriorationRate</c> are served by the fast path.
		/// </para>
		/// <para>
		/// The <c>StatWorker</c> pipeline is deliberately not checked: most mods patch it for pawn
		/// stats (gear factors, moods, stat throttling), which never reach DeteriorationRate on items,
		/// and flagging that would refuse the option for nearly every load order.
		/// </para>
		/// </remarks>
		private static void CheckDeteriorationFastPath()
		{
			var settingId = nameof(YaOptSettings.OptDeteriorationFastPath);
			var reasons = new List<string>();

			var tryDoDeteriorate = AccessTools.Method(typeof(SteadyEnvironmentEffects), "TryDoDeteriorate");
			if (tryDoDeteriorate == null)
				reasons.Add("目标方法缺失：" + settingId);
			else
				PatchConflictGuard.CollectForeignConflicts(tryDoDeteriorate, includeAll: false, reasons);

			var finalDeteriorationRate = AccessTools.Method(typeof(SteadyEnvironmentEffects),
				"FinalDeteriorationRate",
				new[] { typeof(Thing), typeof(bool), typeof(bool), typeof(TerrainDef), typeof(List<string>) });
			if (finalDeteriorationRate == null)
				reasons.Add("目标方法缺失：" + settingId);
			else
				PatchConflictGuard.CollectForeignConflicts(finalDeteriorationRate, includeAll: false, reasons);

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(settingId, reasons);
		}

		/// <summary>
		/// The merged temporary-terrain pass replaces <c>DoCellSteadyEffects</c> and therefore does not
		/// call the two private passes, so any foreign patch on them is bypassed.
		/// </summary>
		private static void CheckTempTerrainMerge()
		{
			if (!ModsConfig.OdysseyActive)
				return;

			Check(nameof(YaOptSettings.OptTempTerrainMerge), includeAll: true,
				AccessTools.Method(typeof(FreezeManager),
					nameof(FreezeManager.DoCellSteadyEffects)),
				AccessTools.Method(typeof(FreezeManager), "DoWaterFreezing"),
				AccessTools.Method(typeof(FreezeManager), "DoIceMelting"),
				AccessTools.Method(typeof(FreezeManager), "CanFreeze"),
				AccessTools.Method(typeof(FreezeManager), "CanMelt"),
				AccessTools.Method(typeof(FreezeManager), nameof(FreezeManager.CanEverFreeze)),
				AccessTools.Method(typeof(FreezeManager), nameof(FreezeManager.CanEverMelt)),
				AccessTools.Method(typeof(FreezeManager), "SurroundedByIce"),
				AccessTools.Method(typeof(FreezeManager), "SurroundedByWater"));
		}

		/// <summary>
		/// The matrix replacement swaps the <c>ComputeMatrix</c> call site, so any foreign patch on
		/// that method is bypassed entirely, while only transpilers and short-circuiting prefixes on
		/// <c>TryGetMatrix</c> would fight over the call.
		/// </summary>
		private static void CheckPawnComputeMatrix()
		{
			Check(nameof(YaOptSettings.OptComputeMatrixBurst), includeAll: true,
				AccessTools.Method(typeof(PawnRenderTree), "ComputeMatrix"));
			Check(nameof(YaOptSettings.OptComputeMatrixBurst), includeAll: false,
				AccessTools.Method(typeof(PawnRenderTree), nameof(PawnRenderTree.TryGetMatrix)));
		}

		/// <summary>
		/// The transform cache bypasses <c>PawnRenderNode.GetTransform</c>, the worker virtual methods it
		/// calls and, on hits, the vanilla work behind them. Any foreign patch on those methods could be
		/// skipped on the second request of a pass, so a conflict disables the option and blocks its
		/// patches at install time. <c>TryGetMatrix</c> and <c>ParallelPreDraw</c> only report transpilers
		/// and skip-capable prefixes, matching the other call-site rewrites.
		/// </summary>
		private static void CheckRenderTransformCache()
		{
			const string settingId = nameof(YaOptSettings.OptRenderNodeTransformCache);
			var reasons = new List<string>();
			var getTransform = AccessTools.Method(typeof(PawnRenderNode), nameof(PawnRenderNode.GetTransform));
			if (getTransform == null)
				reasons.Add("目标方法缺失：" + settingId);
			else
				PatchConflictGuard.CollectForeignConflicts(getTransform, includeAll: true, reasons);

			var tryGetMatrix = AccessTools.Method(typeof(PawnRenderTree), nameof(PawnRenderTree.TryGetMatrix));
			if (tryGetMatrix == null)
				reasons.Add("目标方法缺失：" + settingId);
			else
				PatchConflictGuard.CollectForeignConflicts(tryGetMatrix, includeAll: false, reasons);

			var parallelPreDraw = AccessTools.Method(typeof(PawnRenderTree), nameof(PawnRenderTree.ParallelPreDraw));
			if (parallelPreDraw != null)
				PatchConflictGuard.CollectForeignConflicts(parallelPreDraw, includeAll: false, reasons);

			CollectTransformWorkerConflicts(typeof(PawnRenderNodeWorker), reasons,
				nameof(PawnRenderNodeWorker.OffsetFor), nameof(PawnRenderNodeWorker.RotationFor),
				nameof(PawnRenderNodeWorker.ScaleFor), "PivotFor");
			CollectTransformWorkerConflicts(typeof(PawnRenderSubWorker), reasons,
				nameof(PawnRenderSubWorker.TransformOffset), nameof(PawnRenderSubWorker.TransformRotation),
				nameof(PawnRenderSubWorker.TransformScale));

			var blocked = reasons.Count > 0;
			PawnTransformCache.SetBlockedByForeignPatches(blocked);
			if (blocked)
				CompatibilityDefines.PatchConflict(settingId, reasons);
			else
				CompatibilityDefines.ClearPatchConflict(settingId);
		}

		private static void CollectTransformWorkerConflicts(Type type, List<string> reasons, params string[] names)
		{
			foreach (var name in names)
			{
				var method = AccessTools.Method(type, name);
				if (method != null)
					PatchConflictGuard.CollectForeignConflicts(method, includeAll: true, reasons);
			}
		}

		/// <summary>
		/// The <c>PawnRenderNodeProperties.Worker</c> getter body is replaced at load time, before Harmony
		/// runs. Prefixes and postfixes still wrap the replacement, but a foreign transpiler written
		/// against the vanilla <c>GenWorker.Get</c> call has nothing left to match.
		/// </summary>
		private static void CheckPawnRenderNodeWorkerGetter()
		{
			const string settingId = nameof(YaOptSettings.OptPRNRWorker);
			var reasons = new List<string>();
			var target = AccessTools.PropertyGetter(typeof(PawnRenderNodeProperties),
				nameof(PawnRenderNodeProperties.Worker));
			if (target == null)
				reasons.Add("目标方法缺失：" + settingId);
			else
				PatchConflictGuard.CollectForeignTranspilers(target, reasons);

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(settingId, reasons);
			else
				CompatibilityDefines.ClearPatchConflict(settingId);
		}

		/// <summary>
		/// The parallel material update prepends an early return to both worker material methods, so any
		/// foreign transpiler or skip-capable prefix on them can be bypassed when a prepared block hits.
		/// </summary>
		private static void CheckParallelMaterialUpdate()
		{
			const string settingId = nameof(YaOptSettings.OptParallelMaterialUpdate);
			var reasons = new List<string>();
			var getBlock = AccessTools.Method(typeof(PawnRenderNodeWorker),
				nameof(PawnRenderNodeWorker.GetMaterialPropertyBlock));
			if (getBlock == null)
				reasons.Add("目标方法缺失：" + settingId);
			else
				PatchConflictGuard.CollectForeignConflicts(getBlock, includeAll: false, reasons);

			var preDraw = AccessTools.Method(typeof(PawnRenderNodeWorker), nameof(PawnRenderNodeWorker.PreDraw));
			if (preDraw == null)
				reasons.Add("目标方法缺失：" + settingId);
			else
				PatchConflictGuard.CollectForeignConflicts(preDraw, includeAll: false, reasons);

			var drawDynamicThings = AccessTools.Method(typeof(DynamicDrawManager),
				nameof(DynamicDrawManager.DrawDynamicThings));
			if (drawDynamicThings == null)
				reasons.Add("目标方法缺失：" + settingId);
			else
				PatchConflictGuard.CollectForeignConflicts(drawDynamicThings, includeAll: false, reasons);

			var parallelPreDraw = AccessTools.Method(typeof(PawnRenderTree),
				nameof(PawnRenderTree.ParallelPreDraw));
			if (parallelPreDraw == null)
				reasons.Add("目标方法缺失：" + settingId);
			else
				PatchConflictGuard.CollectForeignConflicts(parallelPreDraw, includeAll: false, reasons);

			var blocked = reasons.Count > 0;
			ParallelPreDrawHelper.SetBlockedByForeignPatches(blocked);
			if (blocked)
				CompatibilityDefines.PatchConflict(settingId, reasons);
			else
				CompatibilityDefines.ClearPatchConflict(settingId);
		}

		private static void CheckPawnRenderPreparation()
		{
			Check(nameof(YaOptSettings.OptPrepareBatchCount), includeAll: false,
				AccessTools.Method(typeof(DynamicDrawManager), "PreDrawVisibleThings"));
		}

		/// <summary>
		/// The early preparation rewrites the draw method body and defers the job completions, so any
		/// foreign transpiler or short-circuiting prefix on the four targets is incompatible.
		/// </summary>
		private static void CheckEarlyRenderPrepare()
		{
			Check(nameof(YaOptSettings.OptEarlyRenderPrepare), includeAll: false,
				AccessTools.Method(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings)),
				AccessTools.Method(typeof(DynamicDrawManager), "ComputeCulledThings"),
				AccessTools.Method(typeof(DynamicDrawManager), "PreDrawVisibleThings"),
				AccessTools.Method(typeof(Map), nameof(Map.MapUpdate)));
		}

		/// <summary>
		/// The texture cache answers a path without calling <c>ContentFinder&lt;Texture2D&gt;.Get</c>, so
		/// any foreign patch on that method is bypassed, and a path-only key cannot model a
		/// caller-dependent result. The initializer transpilers rewrite the same Get calls: whichever
		/// transpiler runs first leaves the other without its anchor, and a texture mod that loses its
		/// anchor stops loading what it meant to replace (the 2026-09-13 pink-texture incident on the
		/// other optimizer). Prefixes and postfixes on the initializers themselves compose, so only
		/// transpilers are conflicts there. GPP's fast-get transpilers are whitelisted because they
		/// rewrite the same calls in a self-contained way; see <see cref="IsCompatibleGppTextureProbePatch"/>.
		/// </summary>
		private static void CheckGraphicTextureCache()
		{
			var reasons = new List<string>();
			var get = AccessTools.Method(typeof(ContentFinder<Texture2D>),
				nameof(ContentFinder<Texture2D>.Get), new[] { typeof(string), typeof(bool) });
			if (get == null)
				reasons.Add("目标方法缺失：ContentFinder<Texture2D>.Get");
			else
				PatchConflictGuard.CollectForeignConflicts(get, includeAll: true, reasons);

			CheckTranspilers(typeof(Graphic_Multi), nameof(Graphic_Multi.Init));
			CheckTranspilers(typeof(Graphic_Single), nameof(Graphic_Single.Init));

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptGraphicTextureCache), reasons);

			void CheckTranspilers(Type type, string methodName)
			{
				var target = AccessTools.Method(type, methodName, new[] { typeof(GraphicRequest) });
				if (target == null)
					reasons.Add("目标方法缺失：" + type.Name + "." + methodName);
				else
					PatchConflictGuard.CollectForeignTranspilers(target, reasons,
						IsCompatibleGppTextureProbePatch);
			}
		}

		/// <summary>
		/// The bundle-less mod skip inserts a guard into the mod loop of
		/// <c>ContentFinder&lt;T&gt;.TryFindAssetInModBundlesUncached</c>. The lookup order, candidates
		/// and results stay vanilla, and the guard runs inside the original body, so foreign prefixes and
		/// postfixes coexist; a foreign transpiler on the same method can change what the loop does for a
		/// mod without loaded bundles, so it is reported.
		/// </summary>
		/// <remarks>
		/// The method is declared on the generic <c>ContentFinder&lt;T&gt;</c> type. The texture, audio
		/// clip and shader instantiations are reference types and share one native method body, so a
		/// foreign transpiler attached to any of them edits the body this patch guards. All three patch
		/// tables are queried: the patch targets the texture instantiation, and checking only that one
		/// would miss a transpiler attached to the audio clip or shader instantiation.
		/// </remarks>
		private static void CheckSkipBundlelessMods()
		{
			var reasons = new List<string>();
			CheckBundlelessTarget(typeof(ContentFinder<Texture2D>), "ContentFinder<Texture2D>", reasons);
			CheckBundlelessTarget(typeof(ContentFinder<AudioClip>), "ContentFinder<AudioClip>", reasons);
			CheckBundlelessTarget(typeof(ContentFinder<Shader>), "ContentFinder<Shader>", reasons);

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptSkipBundlelessMods), reasons);

			void CheckBundlelessTarget(Type finderType, string displayName, List<string> results)
			{
				var target = AccessTools.Method(finderType, "TryFindAssetInModBundlesUncached",
					new[] { typeof(string) });
				if (target == null)
				{
					results.Add("目标方法缺失：" + displayName + ".TryFindAssetInModBundlesUncached");
					return;
				}

				// A shared patch table would report the same patch for each closed instantiation; keep
				// each entry once so the tooltip does not repeat a foreign mod.
				var found = new List<string>();
				PatchConflictGuard.CollectForeignTranspilers(target, found);
				for (var i = 0; i < found.Count; i++)
				{
					if (!results.Contains(found[i]))
						results.Add(found[i]);
				}
			}
		}

		/// <summary>
		/// Reports a foreign patch on the bake entry point. The row is arbitrable, so the reason says who
		/// competes and where the player settles it; it does not tell them to change the other mod's
		/// settings by hand, and it does not claim the option was switched off behind their back.
		/// </summary>
		/// <remarks>
		/// <para>
		/// GPP moves the fence wait at the tail of <c>RecordAndSubmit</c> to the next entry into six methods
		/// of the same baker (<c>Render</c>, <c>RenderItems</c>, <c>RecordIntoTarget</c>, <c>TryReadPixels</c>,
		/// <c>ReleaseTarget</c>, <c>Dispose</c>) and to its own per-frame flush. Our flush is none of those,
		/// and it reuses exactly what that wait protects: the renderer's frame state for the current
		/// <c>SubmissionFrameIndex</c> slot, the framebuffer of the same <c>TargetResources</c>, and the
		/// baker's frame counter that the material retirement horizon is measured against.
		/// </para>
		/// <para>
		/// The deferral's <c>Attached</c> flag is read as evidence only. While it is false the station
		/// removed no wait, so the two do not actually contend and the marker is dropped; it is never used
		/// to switch the option off a second time - that decision belongs to the duplicate table, the
		/// conflict default and the player's answer in the main menu. A state that cannot be read, or a
				/// patch of any other origin on the same method, stays a conflict.
		/// </para>
		/// </remarks>
		/// <seealso cref="YaOptSettings.OptPortraitBakeBatching"/>
		private static void CheckPortraitBakeBatching()
		{
			const string settingId = nameof(YaOptSettings.OptPortraitBakeBatching);
			if (CameraTextureBakerRenderTarget == null)
			{
				CompatibilityDefines.PatchConflict(settingId,
					"目标方法缺失：CameraTextureBaker.Render（5 参），本项无法接管烘焙");
				return;
			}

			var reasons = new List<string>();
			PatchConflictGuard.CollectForeignConflicts(CameraTextureBakerRenderTarget, includeAll: true, reasons);
			if (reasons.Count == 0)
			{
				// Nothing foreign is on the entry point any more. A marker recorded by an earlier pass no
				// longer describes what is installed now, so the option comes back without a restart.
				CompatibilityDefines.ClearPatchConflict(settingId);
				return;
			}

			// Split the list: everything that is not GPP's deferral decides on its own, before the flag is
			// even read.
			var others = new List<string>();
			PatchConflictGuard.CollectForeignConflicts(CameraTextureBakerRenderTarget, includeAll: true, others,
				IsGppBakeWaitDeferPatch);
			if (others.Count > 0)
			{
				reasons.Add(GenericArbitrationNote);
				CompatibilityDefines.PatchConflict(settingId, reasons);
				return;
			}

			var active = GppBakeWaitDeferActive();
			if (active == null)
			{
				YaOptMod.Debug("OptPortraitBakeBatching: GppBakeWaitDefer17.Attached could not be read;"
					+ " treating the foreign deferral as in effect");
				reasons.Add(ConflictNote(DuplicateCapabilityName));
				CompatibilityDefines.PatchConflict(settingId, reasons);
				return;
			}

			if (!active.Value)
			{
				YaOptMod.Debug("OptPortraitBakeBatching: WPP's bake-wait deferral is installed"
					+ " but not in effect (WppBakeWaitDefer17.Attached == false, so it removed no wait);"
					+ " keeping the batch, the two no longer share a wait.");
				CompatibilityDefines.ClearPatchConflict(settingId);
				return;
			}

			reasons.Add(ConflictNote(DuplicateCapabilityName));
			CompatibilityDefines.PatchConflict(settingId, reasons);
		}

		/// <summary>The capability row this check reports on, named once.</summary>
		private const string DuplicateCapabilityName = "portrait.bake";

		/// <summary>
		/// The conflict reason for the arbitrable bake row, with the foreign switch's own name filled in.
		/// </summary>
		/// <remarks>
		/// The name goes through the same runtime resolution the dialog uses, so a player reads the switch
		/// in their own language and in that mod's own wording. Both the lookup and the format are
		/// protected: this runs while patches are being installed, where a language table that has not
		/// loaded yet must cost a name, not an exception.
		/// </remarks>
		private static string ConflictNote(string capability)
		{
			var cap = ForeignDuplicateRegistry.Find(capability);
			var foreignName = cap != null
				? DuplicateResolver.ForeignName(cap)
				: "YaOpt.Duplicate.Row.PortraitBake.Foreign".Translate().ToString();
			try
			{
				return "YaOpt.Setting.Note.Conflict.PortraitBake"
					.Translate(foreignName, GppToggle.GppModName).ToString();
			}
			catch (Exception)
			{
				return "YaOpt.Setting.Note.Conflict.PortraitBake";
			}
		}

		/// <summary>
		/// The reason for a foreign patch on the same entry point that is not GPP's deferral.
		/// </summary>
		private const string GenericArbitrationNote =
			"本项默认让路：上面列出的外来补丁与本项共用同一个烘焙入口。"
			+ "可在主菜单的重复能力选择里改选本项，重启后生效。";

		/// <summary>
		/// True for GPP's bake-wait deferral only: the owner is one of GPP's harmony instances and the patch
		/// method is declared by <c>GppBakeWaitDefer17</c>. GPP's own bake probe is not this class and counts
		/// as another origin.
		/// </summary>
		private static bool IsGppBakeWaitDeferPatch(MethodBase target, Patch patch)
		{
			var method = patch?.PatchMethod;
			if (method == null)
				return false;
			var owner = patch.owner;
			if (owner == null || !owner.StartsWith(GppHarmonyIdPrefix, StringComparison.Ordinal))
				return false;
			return method.DeclaringType?.FullName == GppBakeWaitDeferTypeName;
		}

		/// <summary>
		/// True while the other mod's bake-wait deferral is switched on for this session, i.e. while the
		/// batcher has to keep out of the way.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The criterion is the setting field, not their <c>Attached</c> flag, because the flag is only set
		/// once their own <c>Install</c> has run - and that runs from a <c>StaticConstructorOnStartup</c>
		/// constructor, whose order against ours is whatever the loader registered first. Our patch pass can
		/// therefore run before their install, read a flag that is still false, and attach the batch into the
		/// very state it must avoid. Their settings object exists from the <c>Mod</c> constructor, which the
		/// loader runs before any of those constructors, so the field answers the same way regardless of that
		/// order.
		/// </para>
		/// <para>
		/// It also keeps the answer and the duplicate answer consistent: choosing ours writes that field
		/// off, so the next launch installs the batch, which is exactly the restart the dialog promises.
		/// An unreadable field reads as on: skipping one session costs speed, attaching on a guess costs a
		/// corrupt portrait.
		/// </para>
		/// </remarks>
		internal static bool PortraitBakeDeferralInForce
		{
			get { return DuplicateResolver.ForeignSwitchHoldsInstall(ForeignDuplicateRegistry.Find(DuplicateCapabilityName)); }
		}

		/// <summary>
		/// Reads GPP's deferral flag: true when it removed at least one wait, false when it is installed but
		/// in effect nowhere or not installed at all, null when the type is there but the flag cannot be read.
		/// </summary>
		/// <remarks>
		/// <c>Attached</c> is set only after its transpiler went in, and it stays false when the setting is
		/// off, when the tail of <c>RecordAndSubmit</c> did not match, when a foreign transpiler made it
		/// yield, or when one of the six entry points was missing - all cases where no wait was removed. The
		/// type and the accessor are resolved once; a field that is not a static bool falls through to a
		/// property of that name, and neither present reads as "unreadable".
		/// </remarks>
		/// <remarks>
		/// Absence is not unreadable. <see cref="ResolveGppBakeWaitDefer"/> leaves the accessors null when the
		/// type is missing too, so the two cases have to be told apart here: a session without the other mod
		/// has no deferral, and reading that as "unreadable, so assume attached" would keep the batch off for
		/// that session and every one after it.
		/// </remarks>
		private static bool? GppBakeWaitDeferActive()
		{
			if (!_gppBakeWaitDeferResolved)
				ResolveGppBakeWaitDefer();

			if (_gppBakeWaitDeferType == null)
				return false;

			if (_gppBakeWaitDeferAttachedField != null)
			{
				try
				{
					return (bool)_gppBakeWaitDeferAttachedField.GetValue(null);
				}
				catch (Exception e)
				{
					YaOptMod.Debug("OptPortraitBakeBatching: reading GppBakeWaitDefer17.Attached failed: "
						+ e.GetType().Name + ": " + e.Message);
					return null;
				}
			}

			if (_gppBakeWaitDeferAttachedProperty != null)
			{
				try
				{
					return (bool)_gppBakeWaitDeferAttachedProperty.GetValue(null, null);
				}
				catch (Exception e)
				{
					YaOptMod.Debug("OptPortraitBakeBatching: reading GppBakeWaitDefer17.Attached failed: "
						+ e.GetType().Name + ": " + e.Message);
					return null;
				}
			}

			return null;
		}

		private static void ResolveGppBakeWaitDefer()
		{
			_gppBakeWaitDeferResolved = true;
			_gppBakeWaitDeferType = AccessTools.TypeByName(GppBakeWaitDeferTypeName);
			if (_gppBakeWaitDeferType == null)
				return;

			var field = AccessTools.Field(_gppBakeWaitDeferType, "Attached");
			if (field != null && field.IsStatic && field.FieldType == typeof(bool))
			{
				_gppBakeWaitDeferAttachedField = field;
				return;
			}

			var property = AccessTools.Property(_gppBakeWaitDeferType, "Attached");
			var getter = property?.GetGetMethod(true);
			if (getter != null && getter.IsStatic && property.PropertyType == typeof(bool))
				_gppBakeWaitDeferAttachedProperty = property;
		}

		/// <summary>
		/// GPP's fast-get transpilers replace the same calls in a self-contained way: whichever
		/// transpiler runs first takes the call sites, and the other finds no anchor and lets the
		/// method run unchanged. YaOpt's transpilers run at <see cref="Priority.High"/>, above GPP's
		/// <see cref="Priority.Last"/>, so the call sites are ours; GPP's replacement counters then
		/// report zero for the two initializers.
		/// </summary>
		private static bool IsCompatibleGppTextureProbePatch(MethodBase target, Patch patch)
		{
			var method = patch?.PatchMethod;
			if (method == null || patch.owner != "wowgag.wpp.texgetprobe")
				return false;
			if (method.DeclaringType?.FullName != "WPP.WppTexGetProbe17")
				return false;
			if (target == null)
				return false;
			return (target.Name == nameof(Graphic_Multi.Init) && method.Name == "TranspileMulti") ||
				(target.Name == nameof(Graphic_Single.Init) && method.Name == "TranspileSingle");
		}

		/// <summary>
		/// The key assignment prefix runs last and returns false, which skips every prefix ordered after
		/// it and the original body. A foreign prefix or transpiler on <c>AssignSingleKey</c> would be
		/// silently lost.
		/// </summary>
		private static void CheckFastThinkKeyAssign()
		{
			var reasons = new List<string>();
			var target = AccessTools.Method(typeof(ThinkTreeKeyAssigner),
				nameof(ThinkTreeKeyAssigner.AssignSingleKey));
			if (target == null)
				reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptFastThinkKeyAssign));
			else
				PatchConflictGuard.CollectForeignSkippedByPrefix(target, Priority.Low, reasons);

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptFastThinkKeyAssign), reasons);
		}

		/// <summary>
		/// The condition cadence prefix returns false at <see cref="Priority.Last"/>, which skips a
		/// foreign transpiler on the private end-check method and any same-priority prefix.
		/// </summary>
		/// <remarks>
		/// GPP's forbid cache wraps the same body in a scope bracket instead of changing its result.
		/// Skipping the bracket together with the body is harmless, so that one transpiler is
		/// whitelisted; see <see cref="GppCompatibility.IsCompatibleEndCheckPatch"/>.
		/// </remarks>
		private static void CheckDriverConditionCadence()
		{
			var reasons = new List<string>();
			var target = AccessTools.Method(typeof(JobDriver), nameof(JobDriver.CheckCurrentToilEndOrFail));
			if (target == null)
				reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptDriverConditionCadence));
			else
				PatchConflictGuard.CollectForeignSkippedByPrefix(target, Priority.Last, reasons,
					GppCompatibility.IsCompatibleEndCheckPatch);

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptDriverConditionCadence), reasons);
		}

		/// <summary>
		/// The merge replacement discards the original body, so a foreign transpiler on it would be lost.
		/// </summary>
		private static void CheckPostInheritanceMerge()
		{
			var queueType = TypeLookup.Get("PostInheritanceOperation.PatchQueue");
			if (queueType == null)
				return;

			var target = AccessTools.Method(queueType, "ApplyXmlInheritanceOnDocument",
				new[] { typeof(System.Xml.XmlDocument) });
			var reasons = new List<string>();
			if (target == null)
				reasons.Add("目标方法缺失：" + nameof(YaOptSettings.OptFastPostInheritanceMerge));
			else
				PatchConflictGuard.CollectForeignTranspilers(target, reasons);

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(nameof(YaOptSettings.OptFastPostInheritanceMerge), reasons);
		}

		private static void CheckReplacement(string settingId, params MethodBase[] targets)
		{
			var reasons = new List<string>();
			foreach (var target in targets)
			{
				if (target == null)
				{
					reasons.Add("目标方法缺失：" + settingId);
					continue;
				}

				PatchConflictGuard.CollectForeignReplacementConflicts(target, reasons);
			}

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(settingId, reasons);
		}

		private static void Check(string settingId, bool includeAll, params MethodBase[] targets)
		{
			var reasons = new List<string>();
			foreach (var target in targets)
			{
				if (target == null)
				{
					// A missing vanilla method cannot be replaced safely; treat it as a conflict.
					reasons.Add("目标方法缺失：" + settingId);
					continue;
				}

				PatchConflictGuard.CollectForeignConflicts(target, includeAll, reasons);
			}

			if (reasons.Count > 0)
				CompatibilityDefines.PatchConflict(settingId, reasons);
		}
	}
}