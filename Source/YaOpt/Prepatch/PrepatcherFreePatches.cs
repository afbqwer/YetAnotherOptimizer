using Mono.Cecil;
using Mono.Cecil.Cil;
using Prepatcher;
using RimWorld;
using RimWorld.Planet;
using System;
using System.Linq;
using System.Reflection;
using Verse;
using YaOpt.Helpers;
using Instruction = Mono.Cecil.Cil.Instruction;
using OpCodes = Mono.Cecil.Cil.OpCodes;

namespace YaOpt.Prepatch
{
	/// <summary>
	/// Load-time replacements installed by the built-in Prepatcher.
	/// </summary>
	/// <remarks>
	/// Each replacement delegates to <see cref="PrepatcherMethods"/>, which contains both the
	/// optimized path and a vanilla fallback gated by <see cref="PrepatcherState"/>.
	/// </remarks>
	internal static class PrepatcherFreePatches
	{
		[FreePatch]
		private static void PatchModGetSettings(ModuleDefinition module)
		{
			var type = module.GetType("Verse", "Mod") ??
					   throw new MissingTypeException("Verse.Mod");
			var method = type.Methods.FirstOrDefault(candidate =>
				candidate.Name == "GetSettings" && candidate.HasGenericParameters &&
				candidate.Parameters.Count == 0);
			if (method == null)
				throw new MissingMethodException(type.FullName, "GetSettings");

			var helper = Import(module, typeof(RloCompatibility), nameof(RloCompatibility.PrepareSettings),
				typeof(object));
			var il = method.Body.GetILProcessor();
			var returns = method.Body.Instructions
				.Where(instruction => instruction.OpCode == OpCodes.Ret).ToArray();
			foreach (var instruction in returns)
			{
				// RLO reads this setting in its constructor; disable it before the constructor sees it.
				il.InsertBefore(instruction, il.Create(OpCodes.Call, helper));
				il.InsertBefore(instruction, il.Create(OpCodes.Castclass, method.ReturnType));
			}
		}

		[FreePatch]
		private static void PatchListerBuildings(ModuleDefinition module)
		{
			var type = module.GetType("Verse", "ListerBuildings") ??
					   throw new MissingTypeException("Verse.ListerBuildings");

			var all = FindInstanceMethod(type, nameof(ListerBuildings.AllBuildingsColonistOfDef),
				"Verse.ThingDef");
			var have = FindInstanceMethod(type, nameof(ListerBuildings.ColonistsHaveBuilding),
				"Verse.ThingDef");
			var powerOn = FindInstanceMethod(type,
				nameof(ListerBuildings.ColonistsHaveBuildingWithPowerOn), "Verse.ThingDef");

			Replace(module, all, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.AllBuildingsColonistOfDef),
				typeof(ListerBuildings), typeof(ThingDef)));
			Replace(module, have, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.ColonistsHaveBuilding),
				typeof(ListerBuildings), typeof(ThingDef)));
			Replace(module, powerOn, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.ColonistsHaveBuildingWithPowerOn),
				typeof(ListerBuildings), typeof(ThingDef)));

			PrepatcherState.MarkListerPatched();
		}

		[FreePatch]
		private static void PatchImmunityHandler(ModuleDefinition module)
		{
			var type = module.GetType("Verse", "ImmunityHandler") ??
					   throw new MissingTypeException("Verse.ImmunityHandler");
			var method = FindInstanceMethod(type, nameof(ImmunityHandler.NeededImmunitiesNow));

			Replace(module, method, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.NeededImmunitiesNow), typeof(ImmunityHandler)));

			PrepatcherState.MarkImmunityPatched();
		}

		[FreePatch]
		private static void PatchRefuelSearchSet(ModuleDefinition module)
		{
			var type = module.GetType("RimWorld", "WorkGiver_Scanner") ??
					   throw new MissingTypeException("RimWorld.WorkGiver_Scanner");
			var method = FindInstanceMethod(type, nameof(WorkGiver_Scanner.PotentialWorkThingsGlobal),
				"Verse.Pawn");

			Replace(module, method, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.PotentialWorkThingsGlobal),
				typeof(WorkGiver_Scanner), typeof(Pawn)));

			PrepatcherState.MarkRefuelPatched();
		}

		/// <summary>
		/// Collapses the social opinion pipeline into one scan and drops a duplicate thought-state
		/// query. Both targets carry no Harmony patches in a 1000+ mod list, which is why a load-time
		/// body replacement is safe here: no prefix, postfix or transpiler is competing for the IL.
		/// </summary>
		/// <remarks>
		/// Done in a single free patch so the flag is only set when both replacements landed; a
		/// half-applied pair would still be correct (each body has its own fallback) but would report
		/// the option as active while half of it is vanilla.
		/// </remarks>
		[FreePatch]
		private static void PatchSocialOpinion(ModuleDefinition module)
		{
			var handler = module.GetType("RimWorld", "ThoughtHandler") ??
						  throw new MissingTypeException("RimWorld.ThoughtHandler");
			var total = FindInstanceMethod(handler, nameof(ThoughtHandler.TotalOpinionOffset), "Verse.Pawn");
			Replace(module, total, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.TotalOpinionOffset),
				typeof(ThoughtHandler), typeof(Pawn)));

			var situational = module.GetType("RimWorld", "SituationalThoughtHandler") ??
							  throw new MissingTypeException("RimWorld.SituationalThoughtHandler");
			var tryCreate = FindInstanceMethod(situational, "TryCreateSocialThought",
				"RimWorld.ThoughtDef", "Verse.Pawn");
			Replace(module, tryCreate, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.TryCreateSocialThought),
				typeof(SituationalThoughtHandler), typeof(ThoughtDef), typeof(Pawn)));

			PrepatcherState.MarkSocialOpinionPatched();
		}

		/// <summary>
		/// Replaces the four <c>ThingWithComps</c> tick walks with bodies that delegate to the cached
		/// per-phase comp masks. A load-time body replacement is used instead of a Harmony prefix because
		/// the prefix wrapper alone costs more per call than the skipped empty comps save.
		/// </summary>
		[FreePatch]
		private static void PatchThingCompTick(ModuleDefinition module)
		{
			var type = module.GetType("Verse", "ThingWithComps") ??
					   throw new MissingTypeException("Verse.ThingWithComps");

			Replace(module, FindInstanceMethod(type, "Tick"),
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.ThingCompTick),
					typeof(ThingWithComps)));
			Replace(module, FindInstanceMethod(type, "TickInterval", "System.Int32"),
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.ThingCompTickInterval),
					typeof(ThingWithComps), typeof(int)));
			Replace(module, FindInstanceMethod(type, nameof(ThingWithComps.TickRare)),
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.ThingCompTickRare),
					typeof(ThingWithComps)));
			Replace(module, FindInstanceMethod(type, nameof(ThingWithComps.TickLong)),
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.ThingCompTickLong),
					typeof(ThingWithComps)));

			PrepatcherState.MarkThingCompTickPatched();
		}

		/// <summary>
		/// Replaces <c>Ideo.IdeoTick</c> with a body that walks only the precepts whose runtime type
		/// overrides <c>Tick</c>. A load-time replacement is used instead of a Harmony transpiler because
		/// the method runs for every ideoligion every tick and the transpiler had no conflict detection.
		/// </summary>
		[FreePatch]
		private static void PatchIdeoTick(ModuleDefinition module)
		{
			var type = module.GetType("RimWorld", "Ideo") ??
					   throw new MissingTypeException("RimWorld.Ideo");
			Replace(module, FindInstanceMethod(type, "IdeoTick"),
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.IdeoTick),
					typeof(Ideo)));

			PrepatcherState.MarkIdeoTickPatched();
		}

		/// <summary>
		/// Replaces <c>IdeoManager.IdeoManagerTick</c> with a loop that skips ideoligions with no pawn
		/// spawned on any map. The replacement is permanent; the gate decides whether it takes the
		/// filtered path or the vanilla loop.
		/// </summary>
		[FreePatch]
		private static void PatchIdeoManagerTick(ModuleDefinition module)
		{
			var type = module.GetType("RimWorld", "IdeoManager") ??
					   throw new MissingTypeException("RimWorld.IdeoManager");
			Replace(module, FindInstanceMethod(type, "IdeoManagerTick"),
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.IdeoManagerTick),
					typeof(IdeoManager)));

			PrepatcherState.MarkIdeoManagerTickPatched();
		}

		/// <summary>
		/// Replaces both <c>WorldObject</c> tick walks with bodies that call only the comps that override
		/// the phase being run. A load-time body replacement is used instead of a Harmony prefix because
		/// the wrapper alone would cost more per call than the skipped empty comps save.
		/// </summary>
		[FreePatch]
		private static void PatchWorldObjectCompTick(ModuleDefinition module)
		{
			var type = module.GetType("RimWorld.Planet", "WorldObject") ??
					   throw new MissingTypeException("RimWorld.Planet.WorldObject");

			// Resolve both targets before touching either body, so a missing overload cannot leave the
			// pair half installed.
			var tick = FindInstanceMethod(type, "Tick");
			var interval = FindInstanceMethod(type, "TickInterval", "System.Int32");

			Replace(module, tick, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.WorldObjectTick), typeof(WorldObject)));
			Replace(module, interval, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.WorldObjectTickInterval), typeof(WorldObject), typeof(int)));

			PrepatcherState.MarkWorldObjectCompTickPatched();
		}

		/// <summary>
		/// Replaces both <c>HediffWithComps</c> post-tick walks with bodies that delegate to the cached
		/// per-phase comp masks, for the same reason as <see cref="PatchThingCompTick"/>.
		/// </summary>
		[FreePatch]
		private static void PatchHediffCompTick(ModuleDefinition module)
		{
			var type = module.GetType("Verse", "HediffWithComps") ??
					   throw new MissingTypeException("Verse.HediffWithComps");

			Replace(module, FindInstanceMethod(type, "PostTick"),
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.HediffPostTick),
					typeof(HediffWithComps)));
			Replace(module, FindInstanceMethod(type, "PostTickInterval", "System.Int32"),
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.HediffPostTickInterval),
					typeof(HediffWithComps), typeof(int)));

			PrepatcherState.MarkHediffCompTickPatched();
		}

		/// <summary>
		/// Installs the maintained clean hint for the region grid: every entry point that can dirty the
		/// grid clears it, and every exit of the rebuild sweep recomputes it from the state vanilla
		/// reads. The hint turns the per-lookup rebuild probe into one field read.
		/// </summary>
		/// <remarks>
		/// Kept separate from <see cref="PatchRegionQuery"/> so a failure here cannot take the body
		/// replacements down with it. A missing hint is inert: the field keeps its default "dirty"
		/// value, so the fast path stays closed and every lookup takes the vanilla probe.
		/// </remarks>
		[FreePatch]
		private static void PatchRegionCleanHint(ModuleDefinition module)
		{
			var dirtyer = module.GetType("Verse", "RegionDirtyer") ??
						  throw new MissingTypeException("Verse.RegionDirtyer");
			var updater = module.GetType("Verse", "RegionAndRoomUpdater") ??
						  throw new MissingTypeException("Verse.RegionAndRoomUpdater");

			// Resolve the complete target set before touching any body.
			var setRegionDirty = FindInstanceMethod(dirtyer, "SetRegionDirty",
				"Verse.Region", "System.Boolean");
			var walkability = FindInstanceMethod(dirtyer, "Notify_WalkabilityChanged",
				"Verse.IntVec3", "System.Boolean");
			var setAllDirty = FindInstanceMethod(dirtyer, "SetAllDirty");
			var rebuild = FindInstanceMethod(updater, "TryRebuildDirtyRegionsAndRooms");
			if (!HasReturn(rebuild))
				throw new MissingMethodException(updater.FullName, "TryRebuildDirtyRegionsAndRooms");

			var markDirty = Import(module, typeof(RegionQueryFast), nameof(RegionQueryFast.MarkDirty),
				typeof(RegionDirtyer));
			var markClean = Import(module, typeof(RegionQueryFast),
				nameof(RegionQueryFast.MarkCleanIfClean), typeof(RegionAndRoomUpdater));

			PrependCall(setRegionDirty, markDirty);
			PrependCall(walkability, markDirty);
			PrependCall(setAllDirty, markDirty);
			InsertCallBeforeReturns(rebuild, markClean);

			PrepatcherState.MarkRegionCleanHintPatched();
		}

		/// <summary>
		/// Replaces the four room lookup bodies with the direct grid read. A load-time replacement is
		/// used instead of a Harmony prefix because the prefix wrapper alone costs more per call than
		/// the rebuild bookkeeping it removes, while the replacement stays inlineable at call sites.
		/// </summary>
		/// <remarks>
		/// <c>RoomAt</c> and <c>GetRoom(Thing)</c> are the two entry points every caller compiles
		/// against, so flattening them here covers every call site — including call sites inside other
		/// mods — without transpiling each caller.
		/// </remarks>
		[FreePatch]
		private static void PatchRegionQuery(ModuleDefinition module)
		{
			var query = module.GetType("Verse", "RegionAndRoomQuery") ??
						throw new MissingTypeException("Verse.RegionAndRoomQuery");
			var grid = module.GetType("Verse", "RegionGrid") ??
					   throw new MissingTypeException("Verse.RegionGrid");

			// Resolve the complete target set before replacing anything.
			var regionAt = FindStaticMethod(query, nameof(RegionAndRoomQuery.RegionAt),
				"Verse.IntVec3", "Verse.Map", "Verse.RegionType");
			var roomAt = FindStaticMethod(query, "RoomAt",
				"Verse.IntVec3", "Verse.Map", "Verse.RegionType");
			var getRoom = FindStaticMethod(query, "GetRoom", "Verse.Thing", "Verse.RegionType");
			var validRegionAt = FindInstanceMethod(grid, nameof(RegionGrid.GetValidRegionAt),
				"Verse.IntVec3");

			Replace(module, regionAt,
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.RegionAt),
					typeof(IntVec3), typeof(Map), typeof(RegionType)));
			Replace(module, roomAt,
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.RoomAt),
					typeof(IntVec3), typeof(Map), typeof(RegionType)));
			Replace(module, getRoom,
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.GetRoom),
					typeof(Thing), typeof(RegionType)));
			Replace(module, validRegionAt,
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.GetValidRegionAt),
					typeof(RegionGrid), typeof(IntVec3)));

			PrepatcherState.MarkRegionQueryPatched();
		}

		/// <summary>
		/// Replaces the <c>Pawn.IsShambler</c> getter body with the packed-state lookup, for the same
		/// reason as <see cref="PatchRegionQuery"/>: the vanilla body is a hediff list scan on an
		/// extremely hot property, and the prefix wrapper cost more than the scan it removed while also
		/// blocking inlining at the call sites.
		/// </summary>
		[FreePatch]
		private static void PatchShambler(ModuleDefinition module)
		{
			var pawn = module.GetType("Verse", "Pawn") ??
					   throw new MissingTypeException("Verse.Pawn");
			Replace(module, FindInstanceMethod(pawn, "get_IsShambler"),
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.IsShambler),
					typeof(Pawn)));

			PrepatcherState.MarkShamblerPatched();
		}

		/// <summary>
		/// Replaces both def-worker getters with bodies that fall back to an inert worker when the class
		/// is missing or cannot be constructed.
		/// </summary>
		/// <remarks>
		/// A load-time replacement instead of a prefix plus finalizer: the getter's hit path is one
		/// field read, and both a prefix and a finalizer would be paid on every access — the finalizer
		/// additionally forces the whole method into an exception handler. The failure path is rare
		/// enough that a body replacement loses nothing there.
		/// </remarks>
		[FreePatch]
		private static void PatchDefWorker(ModuleDefinition module)
		{
			var workGiverDef = module.GetType("RimWorld", "WorkGiverDef") ??
							   throw new MissingTypeException("RimWorld.WorkGiverDef");
			Replace(module, FindInstanceMethod(workGiverDef, "get_Worker"),
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.WorkGiverWorker),
					typeof(WorkGiverDef)));

			var incidentDef = module.GetType("RimWorld", "IncidentDef") ??
							  throw new MissingTypeException("RimWorld.IncidentDef");
			Replace(module, FindInstanceMethod(incidentDef, "get_Worker"),
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.IncidentDefWorker),
					typeof(IncidentDef)));

			PrepatcherState.MarkDefWorkerValidationPatched();
		}

		/// <summary>
		/// Mirrors <c>TickManager.ticksGameInt</c> into <see cref="TickCache"/> and rewrites the two hottest
		/// readers so they load the mirror in one instruction.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Order matters: every target and anchor is resolved first, then the writers are instrumented, and
		/// only then are the readers rewritten. A missing anchor throws before a body that trusts the mirror
		/// exists, which is the only failure mode that matters — a reader installed without its writer would
		/// feed a stale tick into every hash-interval check in the game.
		/// </para>
		/// <para>
		/// The readers keep a runtime gate because free patches run before mod settings are loaded. When the
		/// gate is off they fall through to the untouched vanilla instructions, so turning the option off and
		/// restarting restores the original behavior without a reinstall.
		/// </para>
		/// </remarks>
		[FreePatch]
		private static void PatchTickReads(ModuleDefinition module)
		{
			var tickManager = module.GetType("Verse", "TickManager") ??
							  throw new MissingTypeException("Verse.TickManager");
			var current = module.GetType("Verse", "Current") ??
						  throw new MissingTypeException("Verse.Current");
			var genTicks = module.GetType("Verse", "GenTicks") ??
						   throw new MissingTypeException("Verse.GenTicks");
			var gen = module.GetType("Verse", "Gen") ??
					  throw new MissingTypeException("Verse.Gen");
			var thing = module.GetType("Verse", "Thing") ??
						throw new MissingTypeException("Verse.Thing");
			var map = module.GetType("Verse", "Map") ??
					  throw new MissingTypeException("Verse.Map");

			var singleTick = FindInstanceMethod(tickManager, nameof(TickManager.DoSingleTick));
			var exposeData = FindInstanceMethod(tickManager, nameof(TickManager.ExposeData));
			var debugSet = FindInstanceMethod(tickManager, "DebugSetTicksGame", "System.Int32");
			var setGame = FindStaticMethod(current, "set_Game", "Verse.Game");
			var ticksGame = FindStaticMethod(genTicks, "get_TicksGame");
			var hashThing = FindStaticMethod(gen, nameof(Gen.HashOffsetTicks), "Verse.Thing");
			var hashMap = FindStaticMethod(gen, nameof(Gen.HashOffsetTicks), "Verse.Map");
			var hashInt = FindStaticMethod(gen, nameof(Gen.HashOffset), "System.Int32");

			var ticksGameInt = RequireField(tickManager, "ticksGameInt");
			var thingId = RequireField(thing, "thingIDNumber");
			var mapId = RequireField(map, "uniqueID");

			// The counter is bumped in two branches of DoSingleTick (`++` and the fast-ecology `+= 2000`).
			// Both end in the same store, so anchoring on the store covers them without matching immediates.
			var bumps = singleTick.Body.Instructions
				.Where(instruction => instruction.OpCode == OpCodes.Stfld &&
									  ((FieldReference)instruction.Operand).Name == "ticksGameInt")
				.ToArray();
			if (bumps.Length == 0)
				throw new MissingMethodException(tickManager.FullName, "ticksGameInt store");

			if (!HasReturn(exposeData))
				throw new MissingMethodException(tickManager.FullName, nameof(TickManager.ExposeData));
			if (!HasReturn(debugSet))
				throw new MissingMethodException(tickManager.FullName, "DebugSetTicksGame");

			var syncField = ImportField(module, typeof(TickCache), nameof(TickCache.Ticks));
			var activeField = ImportField(module, typeof(TickCache), nameof(TickCache.Active));
			var setGameHelper = Import(module, typeof(TickCache), nameof(TickCache.SetGame), typeof(Game));

			// Writers.
			var tickIl = singleTick.Body.GetILProcessor();
			foreach (var bump in bumps)
			{
				var load = tickIl.Create(OpCodes.Ldarg_0);
				var read = tickIl.Create(OpCodes.Ldfld, ticksGameInt);
				var store = tickIl.Create(OpCodes.Stsfld, syncField);
				tickIl.InsertAfter(bump, load);
				tickIl.InsertAfter(load, read);
				tickIl.InsertAfter(read, store);
			}
			singleTick.Body.MaxStackSize = Math.Max(singleTick.Body.MaxStackSize, 2);

			InsertSyncBeforeReturns(exposeData, ticksGameInt, syncField);
			InsertSyncBeforeReturns(debugSet, ticksGameInt, syncField);

			// The setter swaps the whole manager, so the mirror has to be republished from the new one.
			Replace(module, setGame, setGameHelper);

			// Readers. Both prepend a gate and a load, then fall through to the vanilla sequence.
			PrependFieldRead(ticksGame, activeField, syncField, 1);
			PrependHashRead(hashThing, activeField, syncField, thingId, hashInt, 2);
			PrependHashRead(hashMap, activeField, syncField, mapId, hashInt, 2);

			PrepatcherState.MarkTickReadsPatched();
		}

		/// <summary>
		/// Replaces <c>VerbTracker.VerbsTick</c> with the audit-plus-scan version.
		/// </summary>
		/// <remarks>
		/// The replacement keeps the vanilla loop as its fallback, so a tracker holding a verb that needs an
		/// unconditional call, or the option being off, costs the same as before.
		/// </remarks>
		[FreePatch]
		private static void PatchVerbTracker(ModuleDefinition module)
		{
			var type = module.GetType("Verse", "VerbTracker") ??
					   throw new MissingTypeException("Verse.VerbTracker");
			Replace(module, FindInstanceMethod(type, "VerbsTick"),
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.VerbsTick),
					typeof(VerbTracker)));

			PrepatcherState.MarkVerbTickSkipPatched();
		}

		/// <summary>
		/// Replaces the <c>Thing.Spawned</c> getter with a body whose hot path fits the inlining budget,
		/// moving the invalid-map-index warning into <see cref="PrepatcherMethods"/>'s cold helpers.
		/// </summary>
		/// <remarks>
		/// A load-time replacement is the only way to shrink the getter: a Harmony prefix or postfix would
		/// keep it out of the inline set entirely and cost more than the branch it removes.
		/// </remarks>
		[FreePatch]
		private static void PatchThingSpawned(ModuleDefinition module)
		{
			var type = module.GetType("Verse", "Thing") ??
					   throw new MissingTypeException("Verse.Thing");
			Replace(module, FindInstanceMethod(type, "get_Spawned"),
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.ThingSpawned),
					typeof(Thing)));

			PrepatcherState.MarkThingSpawnedPatched();
		}

		/// <summary>
		/// Prepends a spawned-pawn short circuit to <c>WorldPawnsUtility.IsWorldPawn</c> and
		/// <c>Pawn.Suspended</c> without touching their original bodies.
		/// </summary>
		/// <remarks>
		/// Both methods answer from the pawn's world-pawn membership, which can never be true for a pawn
		/// that is on a map because <c>Pawn.SpawnSetup</c> removes it from <c>WorldPawns</c>. The prepended
		/// check reads <c>mapIndexOrState</c> and returns false; every other pawn branches back to the
		/// original first instruction, so the vanilla behavior is preserved byte for byte.
		/// </remarks>
		[FreePatch]
		private static void PatchWorldPawnFast(ModuleDefinition module)
		{
			var utility = module.GetType("RimWorld.Planet", "WorldPawnsUtility") ??
						  throw new MissingTypeException("RimWorld.Planet.WorldPawnsUtility");
			var pawn = module.GetType("Verse", "Pawn") ??
					   throw new MissingTypeException("Verse.Pawn");
			var thing = module.GetType("Verse", "Thing") ??
						throw new MissingTypeException("Verse.Thing");

			var isWorldPawn = FindStaticMethod(utility, "IsWorldPawn", "Verse.Pawn");
			var suspended = FindInstanceMethod(pawn, "get_Suspended");
			var mapIndex = RequireField(thing, "mapIndexOrState");
			var active = ImportField(module, typeof(WorldPawnFast), nameof(WorldPawnFast.Active));

			PrependSpawnedShortcut(isWorldPawn, mapIndex, active);
			PrependSpawnedShortcut(suspended, mapIndex, active);

			PrepatcherState.MarkWorldPawnFastPatched();
		}

		/// <summary>
		/// Inserts "if (Active &amp;&amp; mapIndexOrState &gt;= 0) return false;" before the original body.
		/// The branch target is the original first instruction, so its labels and exception blocks stay
		/// attached to the vanilla entry point.
		/// </summary>
		private static void PrependSpawnedShortcut(MethodDefinition method, FieldReference mapIndex,
			FieldReference activeField)
		{
			var original = method.Body.Instructions[0];
			var il = method.Body.GetILProcessor();
			il.InsertBefore(original, il.Create(OpCodes.Ldsfld, activeField));
			il.InsertBefore(original, il.Create(OpCodes.Brfalse, original));
			il.InsertBefore(original, il.Create(OpCodes.Ldarg_0));
			il.InsertBefore(original, il.Create(OpCodes.Ldfld, mapIndex));
			il.InsertBefore(original, il.Create(OpCodes.Ldc_I4_0));
			il.InsertBefore(original, il.Create(OpCodes.Blt, original));
			il.InsertBefore(original, il.Create(OpCodes.Ldc_I4_0));
			il.InsertBefore(original, il.Create(OpCodes.Ret));
			// The prepend peaks at two values (the pawn and the field read) before the branch.
			method.Body.MaxStackSize = Math.Max(method.Body.MaxStackSize, 2);
		}

		/// <summary>
		/// Prepends the gene-list audit to <c>Pawn_GeneTracker.GeneTrackerTick</c> and
		/// <c>GeneTrackerTickInterval</c>. When the stamped plan says every gene is inheriting the empty
		/// vanilla behavior, the method returns before the vanilla loops; otherwise it falls through to
		/// the untouched original body.
		/// </summary>
		/// <remarks>
		/// The original body is deliberately preserved: it is the fallback for subclassed genes, for the
		/// option being off, and for a plan that must be rebuilt. Only the two helpers are called on the
		/// fast path, and both live in this assembly.
		/// </remarks>
		[FreePatch]
		private static void PatchGeneTracker(ModuleDefinition module)
		{
			var type = module.GetType("RimWorld", "Pawn_GeneTracker") ??
					   throw new MissingTypeException("RimWorld.Pawn_GeneTracker");
			var tick = FindInstanceMethod(type, nameof(Pawn_GeneTracker.GeneTrackerTick));
			var interval = FindInstanceMethod(type,
				nameof(Pawn_GeneTracker.GeneTrackerTickInterval), "System.Int32");

			var tickActive = ImportField(module, typeof(GeneTickGate), nameof(GeneTickGate.TickActive));
			var intervalActive = ImportField(module, typeof(GeneTickGate),
				nameof(GeneTickGate.IntervalActive));
			PrependGeneSkip(tick, tickActive,
				Import(module, typeof(GeneTickSkip), nameof(GeneTickSkip.SkipTick),
					typeof(Pawn_GeneTracker)), passDelta: false);
			PrependGeneSkip(interval, intervalActive,
				Import(module, typeof(GeneTickSkip), nameof(GeneTickSkip.SkipTickInterval),
					typeof(Pawn_GeneTracker), typeof(int)), passDelta: true);

			PrepatcherState.MarkGeneTickPatched();
		}

		/// <summary>
		/// Inserts "if (Active &amp;&amp; Skip(tracker[, delta])) return;" before the original body. The branch
		/// target is the original first instruction, so its labels and exception blocks stay attached to the
		/// vanilla entry point.
		/// </summary>
		private static void PrependGeneSkip(MethodDefinition method, FieldReference activeField,
			MethodReference skipHelper, bool passDelta)
		{
			var original = method.Body.Instructions[0];
			var il = method.Body.GetILProcessor();
			il.InsertBefore(original, il.Create(OpCodes.Ldsfld, activeField));
			il.InsertBefore(original, il.Create(OpCodes.Brfalse, original));
			il.InsertBefore(original, il.Create(OpCodes.Ldarg_0));
			if (passDelta)
				il.InsertBefore(original, il.Create(OpCodes.Ldarg_1));
			il.InsertBefore(original, il.Create(OpCodes.Call, skipHelper));
			il.InsertBefore(original, il.Create(OpCodes.Brfalse, original));
			il.InsertBefore(original, il.Create(OpCodes.Ret));
			method.Body.MaxStackSize = Math.Max(method.Body.MaxStackSize, passDelta ? 2 : 1);
		}

		private static bool HasReturn(MethodDefinition method)
		{
			return method.Body.Instructions.Any(instruction => instruction.OpCode == OpCodes.Ret);
		}

		/// <summary>
		/// Inserts "helper(this);" before the original first instruction. Every edge that targeted the
		/// original entry is retargeted onto the inserted call, so no branch can skip it.
		/// </summary>
		private static void PrependCall(MethodDefinition method, MethodReference helper)
		{
			var body = method.Body;
			var original = body.Instructions[0];
			if (body.ExceptionHandlers.Any(handler => handler.TryEnd == original ||
													 handler.HandlerEnd == original))
			{
				// Inserting there would pull the call inside an exception handler.
				throw new MissingMethodException(method.FullName, "insertable entry");
			}

			InsertBeforeRetargeting(method, original, Instruction.Create(OpCodes.Ldarg_0));
			InsertBeforeRetargeting(method, original, Instruction.Create(OpCodes.Call, helper));
			body.MaxStackSize = Math.Max(body.MaxStackSize, 1);
		}

		/// <summary>
		/// Inserts "helper(this);" before every return of a void instance method. The helper
		/// recomputes its answer from the state vanilla reads, so it stays correct on early and
		/// reentrant returns instead of assuming the normal exit was reached.
		/// </summary>
		/// <remarks>
		/// Every target is validated before the first instruction is inserted: a return that is also
		/// an exception-handler boundary is rejected instead of being wrapped, so a failure leaves the
		/// method untouched and the free patch reports itself as not installed.
		/// </remarks>
		private static void InsertCallBeforeReturns(MethodDefinition method, MethodReference helper)
		{
			var body = method.Body;
			var returns = body.Instructions
				.Where(instruction => instruction.OpCode == OpCodes.Ret).ToArray();
			if (returns.Length == 0)
				throw new MissingMethodException(method.FullName, "ret");
			foreach (var ret in returns)
			{
				if (body.ExceptionHandlers.Any(handler => handler.TryStart == ret ||
														 handler.TryEnd == ret ||
														 handler.HandlerStart == ret ||
														 handler.HandlerEnd == ret))
				{
					throw new MissingMethodException(method.FullName, "insertable ret");
				}
			}

			foreach (var ret in returns)
			{
				InsertBeforeRetargeting(method, ret, Instruction.Create(OpCodes.Ldarg_0));
				InsertBeforeRetargeting(method, ret, Instruction.Create(OpCodes.Call, helper));
			}
			body.MaxStackSize = Math.Max(body.MaxStackSize, 1);
		}

		/// <summary>
		/// Inserts <paramref name="instruction"/> before <paramref name="target"/> and retargets every
		/// branch and switch edge that pointed at the target, so the inserted sequence cannot be
		/// skipped by an existing jump.
		/// </summary>
		private static void InsertBeforeRetargeting(MethodDefinition method, Instruction target,
			Instruction instruction)
		{
			var body = method.Body;
			body.GetILProcessor().InsertBefore(target, instruction);
			foreach (var existing in body.Instructions)
			{
				if (existing.Operand == target)
					existing.Operand = instruction;
				else if (existing.Operand is Instruction[] targets)
				{
					for (var i = 0; i < targets.Length; i++)
					{
						if (targets[i] == target)
							targets[i] = instruction;
					}
				}
			}
		}

		/// <summary>
		/// Stores the current counter into the mirror before every return of an instance method.
		/// </summary>
		private static void InsertSyncBeforeReturns(MethodDefinition method, FieldReference ticksField,
			FieldReference syncField)
		{
			var returns = method.Body.Instructions
				.Where(instruction => instruction.OpCode == OpCodes.Ret).ToArray();
			var il = method.Body.GetILProcessor();
			foreach (var ret in returns)
			{
				il.InsertBefore(ret, il.Create(OpCodes.Ldarg_0));
				il.InsertBefore(ret, il.Create(OpCodes.Ldfld, ticksField));
				il.InsertBefore(ret, il.Create(OpCodes.Stsfld, syncField));
			}
			method.Body.MaxStackSize = Math.Max(method.Body.MaxStackSize, 1);
		}

		/// <summary>
		/// Prepends "if (!Active) goto vanilla; return Ticks;" to a parameterless getter.
		/// </summary>
		private static void PrependFieldRead(MethodDefinition method, FieldReference activeField,
			FieldReference syncField, int maxStack)
		{
			var vanilla = method.Body.Instructions[0];
			var il = method.Body.GetILProcessor();
			il.InsertBefore(vanilla, il.Create(OpCodes.Ldsfld, activeField));
			il.InsertBefore(vanilla, il.Create(OpCodes.Brfalse, vanilla));
			il.InsertBefore(vanilla, il.Create(OpCodes.Ldsfld, syncField));
			il.InsertBefore(vanilla, il.Create(OpCodes.Ret));
			method.Body.MaxStackSize = Math.Max(method.Body.MaxStackSize, maxStack);
		}

		/// <summary>
		/// Prepends "if (!Active) goto vanilla; return Ticks + id.HashOffset();" to a
		/// <c>HashOffsetTicks</c> overload whose body is <c>Find.TickManager.TicksGame + id.HashOffset()</c>.
		/// </summary>
		private static void PrependHashRead(MethodDefinition method, FieldReference activeField,
			FieldReference syncField, FieldReference idField, MethodDefinition hashInt, int maxStack)
		{
			var vanilla = method.Body.Instructions[0];
			var il = method.Body.GetILProcessor();
			il.InsertBefore(vanilla, il.Create(OpCodes.Ldsfld, activeField));
			il.InsertBefore(vanilla, il.Create(OpCodes.Brfalse, vanilla));
			il.InsertBefore(vanilla, il.Create(OpCodes.Ldsfld, syncField));
			il.InsertBefore(vanilla, il.Create(OpCodes.Ldarg_0));
			il.InsertBefore(vanilla, il.Create(OpCodes.Ldfld, idField));
			il.InsertBefore(vanilla, il.Create(OpCodes.Call, hashInt));
			il.InsertBefore(vanilla, il.Create(OpCodes.Add));
			il.InsertBefore(vanilla, il.Create(OpCodes.Ret));
			method.Body.MaxStackSize = Math.Max(method.Body.MaxStackSize, maxStack);
		}

		private static FieldDefinition RequireField(TypeDefinition type, string name)
		{
			var field = type.Fields.FirstOrDefault(candidate => candidate.Name == name);
			if (field == null)
				throw new MissingFieldException(type.FullName, name);
			return field;
		}

		private static FieldReference ImportField(ModuleDefinition module, Type type, string name)
		{
			var field = type.GetField(name,
				BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			if (field == null)
				throw new MissingFieldException(type.FullName, name);
			return module.ImportReference(field);
		}

		private static MethodReference Import(ModuleDefinition module, Type type, string name,
			params Type[] parameterTypes)
		{
			var method = type.GetMethod(name,
				BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
				null, parameterTypes, null);
			if (method == null)
				throw new MissingMethodException(type.FullName, name);
			return module.ImportReference(method);
		}

		private static MethodDefinition FindInstanceMethod(TypeDefinition type, string name,
			params string[] parameterTypes)
		{
			foreach (var method in type.Methods)
			{
				if (method.IsStatic || method.Name != name ||
					method.Parameters.Count != parameterTypes.Length)
					continue;

				var match = true;
				for (var i = 0; i < parameterTypes.Length; i++)
				{
					if (method.Parameters[i].ParameterType.FullName != parameterTypes[i])
					{
						match = false;
						break;
					}
				}
				if (match)
					return method;
			}
			throw new MissingMethodException(type.FullName, name);
		}

		private static MethodDefinition FindStaticMethod(TypeDefinition type, string name,
			params string[] parameterTypes)
		{
			foreach (var method in type.Methods)
			{
				if (!method.IsStatic || method.Name != name ||
					method.Parameters.Count != parameterTypes.Length)
					continue;

				var match = true;
				for (var i = 0; i < parameterTypes.Length; i++)
				{
					if (method.Parameters[i].ParameterType.FullName != parameterTypes[i])
					{
						match = false;
						break;
					}
				}
				if (match)
					return method;
			}
			throw new MissingMethodException(type.FullName, name);
		}

		private static void Replace(ModuleDefinition module, MethodDefinition method,
			MethodReference helper)
		{
			var body = method.Body;
			body.Instructions.Clear();
			body.ExceptionHandlers.Clear();
			body.Variables.Clear();
			body.InitLocals = false;

			var il = body.GetILProcessor();
			if (!method.IsStatic)
				il.Emit(OpCodes.Ldarg_0);
			for (var i = 0; i < method.Parameters.Count; i++)
				il.Emit(OpCodes.Ldarg, method.Parameters[i]);
			il.Emit(OpCodes.Call, helper);
			il.Emit(OpCodes.Ret);

			body.MaxStackSize = Math.Max(body.MaxStackSize,
				method.Parameters.Count + (method.IsStatic ? 0 : 1));
		}

		private sealed class MissingTypeException : Exception
		{
			public MissingTypeException(string typeName)
				: base("Cannot find type " + typeName)
			{
			}
		}
	}
}