using Mono.Cecil;
using Mono.Cecil.Cil;
using Prepatcher;
using RimWorld;
using RimWorld.Planet;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Verse;
using Verse.AI;
using Instruction = Mono.Cecil.Cil.Instruction;
using MethodBody = Mono.Cecil.Cil.MethodBody;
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

		/// <summary>
		/// Replaces the normal ticker's interval test with a constant-divisor form.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The body is replaced instead of the call site, so every caller gets the same answer without
		/// touching <c>Thing.DoTick</c>: a foreign prefix or postfix on that method keeps wrapping it, and
		/// <c>WorldObject.DoTick</c> - which asks the same question with its own rate - is covered without a
		/// second anchor. A foreign transpiler on this method has no vanilla instructions left to anchor on,
		/// which the conflict pass reports before <see cref="TickIntervalGate"/> settles; the report cannot
		/// restore those anchors, because this replacement already ran while mod assemblies loaded.
		/// </para>
		/// <para>
		/// The replacement invalidates the <c>[BurstCompile]</c> marker on the original: the body is now a call
		/// into this assembly, which Burst cannot compile. No vanilla Burst job reaches the method today - its
		/// callers are <c>Thing.DoTick</c>, <c>WorldObject.DoTick</c> and a handful of game systems, all managed
		/// - so this is a note for whoever adds one, not a live problem.
		/// </para>
		/// </remarks>
		[FreePatch]
		private static void PatchTickInterval(ModuleDefinition module)
		{
			var type = module.GetType("Verse", "GenTicks") ??
					   throw new MissingTypeException("Verse.GenTicks");
			var method = FindStaticMethod(type, nameof(GenTicks.IsTickInterval),
				"System.Int32", "System.Int32");

			RequireBody(method,
				"call System.Int32 Verse.GenTicks::get_TicksGame()",
				"ldarg.0",
				"add",
				"ldarg.1",
				"rem",
				"ldc.i4.0",
				"ceq",
				"ret");

			Replace(module, method, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.IsTickInterval), typeof(int), typeof(int)));

			PrepatcherState.MarkTickIntervalPatched();
		}

		/// <summary>
		/// Publishes the loaded game's tick manager and points the hash-offset getters at it.
		/// </summary>
		/// <remarks>
		/// <para>
		/// <c>Gen.HashOffsetTicks</c> is what every <c>IsHashIntervalTick</c> overload calls, and vanilla
		/// reaches the counter through <c>Current.Game</c> and <c>Find.TickManager</c> on each of those
		/// calls. Replacing the bodies rather than the call sites keeps the hundreds of callers on their own
		/// constant divisors, and reading the published manager removes two property hops and a null test
		/// from a path that runs once per thing per tick.
		/// </para>
		/// <para>
		/// Nothing here is gated by a setting, and nothing needs to be: the replaced bodies answer exactly
		/// what vanilla answers, and <c>TickCache.TicksGame</c> falls back to <c>GenTicks.TicksGame</c> when
		/// the manager was never published. That fallback is also what makes the shape safe this time. The
		/// retired FastTickReads prepended a runtime gate and kept the vanilla tail, which pushed the getters
		/// past the inline budget; these bodies only get shorter.
		/// </para>
		/// <para>
		/// Every target and every body it depends on is resolved and shape-checked before the first
		/// replacement, so a missing anchor or a changed vanilla body leaves all of them vanilla instead of
		/// half of the chain reading a cold cache. The append anchor is the one exception to the strict form:
		/// it is checked weakly, because the call is added in front of vanilla's own returns instead of
		/// replacing them, and pinning that body's whole sequence would make one new persisted field take the
		/// rest of the chain down with it.
		/// </para>
		/// </remarks>
		[FreePatch]
		private static void PatchTickReads(ModuleDefinition module)
		{
			var current = module.GetType("Verse", "Current") ??
						  throw new MissingTypeException("Verse.Current");
			var find = module.GetType("Verse", "Find") ??
					   throw new MissingTypeException("Verse.Find");
			var tickManager = module.GetType("Verse", "TickManager") ??
							  throw new MissingTypeException("Verse.TickManager");
			var gen = module.GetType("Verse", "Gen") ??
					  throw new MissingTypeException("Verse.Gen");
			var genTicks = module.GetType("Verse", "GenTicks") ??
						   throw new MissingTypeException("Verse.GenTicks");

			var getGame = FindStaticMethod(current, "get_Game");
			var setGame = FindStaticMethod(current, "set_Game", "Verse.Game");
			var managerExposeData = FindInstanceMethod(tickManager, "ExposeData");
			// Property accessors, not the property names: the metadata member is `get_X`, and `nameof` on a
			// property answers `X`. Spelling them out keeps a wrong name a compile-time string, not a throw.
			var getTickManager = FindStaticMethod(find, "get_TickManager");
			var managerTicksGame = FindInstanceMethod(tickManager, "get_TicksGame");
			var genTicksGame = FindStaticMethod(genTicks, "get_TicksGame");
			var hashMap = FindStaticMethod(gen, nameof(Gen.HashOffsetTicks), "Verse.Map");
			var hashWorldObject = FindStaticMethod(gen, nameof(Gen.HashOffsetTicks),
				"RimWorld.Planet.WorldObject");
			var hashFaction = FindStaticMethod(gen, nameof(Gen.HashOffsetTicks), "RimWorld.Faction");
			var tickInterval = FindStaticMethod(genTicks, nameof(GenTicks.IsTickInterval), "System.Int32");

			// The cache is only equivalent to vanilla while this whole chain says what it says today:
			// Current.Game is a plain field, its setter is the only writer, the manager hangs off the game,
			// and the counter is a plain field. Any of these changing has to leave the readers vanilla,
			// because a mismatched counter is silent: hash phases just land on different ticks.
			RequireBody(getGame,
				"ldsfld Verse.Game Verse.Current::gameInt",
				"ret");
			RequireBody(setGame,
				"ldarg.0",
				"stsfld Verse.Game Verse.Current::gameInt",
				"ret");
			RequireBody(getTickManager,
				"call Verse.Game Verse.Current::get_Game()",
				"ldfld Verse.TickManager Verse.Game::tickManager",
				"ret");
			RequireBody(managerTicksGame,
				"ldarg.0",
				"ldfld System.Int32 Verse.TickManager::ticksGameInt",
				"ret");
			RequireBody(genTicksGame,
				"call Verse.Game Verse.Current::get_Game()",
				"brfalse.s *",
				"call Verse.TickManager Verse.Find::get_TickManager()",
				"brfalse.s *",
				"call Verse.TickManager Verse.Find::get_TickManager()",
				"callvirt System.Int32 Verse.TickManager::get_TicksGame()",
				"ret",
				"ldc.i4.0",
				"ret");
			RequireBody(hashMap,
				"call Verse.TickManager Verse.Find::get_TickManager()",
				"callvirt System.Int32 Verse.TickManager::get_TicksGame()",
				"ldarg.0",
				"ldfld System.Int32 Verse.Map::uniqueID",
				"call System.Int32 Verse.Gen::HashOffset(System.Int32)",
				"add",
				"ret");
			RequireBody(hashWorldObject,
				"call Verse.TickManager Verse.Find::get_TickManager()",
				"callvirt System.Int32 Verse.TickManager::get_TicksGame()",
				"ldarg.0",
				"ldfld System.Int32 RimWorld.Planet.WorldObject::ID",
				"call System.Int32 Verse.Gen::HashOffset(System.Int32)",
				"add",
				"ret");
			RequireBody(hashFaction,
				"call Verse.TickManager Verse.Find::get_TickManager()",
				"callvirt System.Int32 Verse.TickManager::get_TicksGame()",
				"ldarg.0",
				"ldfld System.Int32 RimWorld.Faction::randomKey",
				"call System.Int32 Verse.Gen::HashOffset(System.Int32)",
				"add",
				"ret");
			RequireBody(tickInterval,
				"call System.Int32 Verse.GenTicks::get_TicksGame()",
				"ldarg.0",
				"rem",
				"ldc.i4.0",
				"ceq",
				"ret");
			// The load path's publish is an append, not a replacement, so it is the one anchor a strict
			// sequence would over-constrain. See RequireExposeDataAnchor for what it does have to be.
			RequireExposeDataAnchor(managerExposeData);

			// Two writers, both covered here. The setter publishes a game handed to Current.Game and clears the
			// cache when vanilla sets it to null on the way back to the menu. The load path hands it only a
			// fresh Game whose manager is the one the constructor just made: the real manager is deep-loaded
			// afterwards by Game.LoadGame through ExposeSmallComponents, whose Scribe_Deep.Look constructs a
			// fresh TickManager, calls its ExposeData, and assigns the field only after that returns - so the
			// instance republished from TickManager.ExposeData is the one the game ends up holding.
			Replace(module, setGame, Import(module, typeof(TickCache),
				nameof(TickCache.SetGame), typeof(Game)));
			InsertCallBeforeReturns(managerExposeData, Import(module, typeof(TickCache),
				nameof(TickCache.Publish), typeof(TickManager)));

			Replace(module, hashMap, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.MapHashOffsetTicks), typeof(Map)));
			Replace(module, hashWorldObject, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.WorldObjectHashOffsetTicks), typeof(WorldObject)));
			Replace(module, hashFaction, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.FactionHashOffsetTicks), typeof(Faction)));
			Replace(module, tickInterval, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.IsTickInterval), typeof(int)));

			PrepatcherState.MarkTickCachePatched();
		}

		/// <summary>
		/// Replaces the two <c>Gen</c> extensions that answer a thing's tick phase with a cached read.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Both are pure functions of <c>thingIDNumber</c>, and between them they are the only route the game
		/// takes: <c>HashOffsetTicks</c> feeds every <c>IsHashIntervalTick</c> overload on a thing and
		/// <c>IsNestedHashIntervalTick</c>, while <c>HashOffset</c> feeds <c>UpdateRateTickOffset</c>. Replacing
		/// the bodies covers all 233 call sites and any mod caller at load time, without a Harmony patch per
		/// call site and without touching the callers' own constant divisors.
		/// </para>
		/// <para>
		/// The cache is refreshed from the only two places that write <c>thingIDNumber</c> -
		/// <c>ThingIDMaker.GiveIDTo</c> on creation and <c>Thing.set_ThingID</c> on load - which are cold
		/// enough to hang off ordinary Harmony postfixes.
		/// </para>
		/// </remarks>
		[FreePatch]
		private static void PatchThingPhase(ModuleDefinition module)
		{
			var type = module.GetType("Verse", "Gen") ??
					   throw new MissingTypeException("Verse.Gen");

			var offset = FindStaticMethod(type, nameof(Gen.HashOffset), "Verse.Thing");
			var offsetTicks = FindStaticMethod(type, nameof(Gen.HashOffsetTicks), "Verse.Thing");
			var offsetInt = FindStaticMethod(type, nameof(Gen.HashOffset), "System.Int32");

			// The bodies being copied, plus the salt this assembly hard-codes. A changed vanilla body leaves
			// the method alone: a wrong phase is silent, where a wrong result would not be.
			RequireBody(offsetInt,
				"ldarg.0",
				"ldc.i4 169495093",
				// Cecil spells the parameter list without a space after the comma.
				"call System.Int32 Verse.Gen::HashCombineInt(System.Int32,System.Int32)",
				"ret");
			RequireBody(offset,
				"ldarg.0",
				"ldfld System.Int32 Verse.Thing::thingIDNumber",
				"call System.Int32 Verse.Gen::HashOffset(System.Int32)",
				"ret");
			RequireBody(offsetTicks,
				"call Verse.TickManager Verse.Find::get_TickManager()",
				"callvirt System.Int32 Verse.TickManager::get_TicksGame()",
				"ldarg.0",
				"ldfld System.Int32 Verse.Thing::thingIDNumber",
				"call System.Int32 Verse.Gen::HashOffset(System.Int32)",
				"add",
				"ret");

			Replace(module, offset, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.ThingHashOffset), typeof(Thing)));
			Replace(module, offsetTicks, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.ThingHashOffsetTicks), typeof(Thing)));

			PrepatcherState.MarkThingPhasePatched();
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
		/// Prepends a one-pass opinion guard to <c>ThoughtHandler.TotalOpinionOffset</c> and a
		/// duplicated-state-query guard to <c>SituationalThoughtHandler.TryCreateSocialThought</c>
		/// without touching their original bodies.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Each guard calls a public <see cref="PrepatcherMethods"/> fast-path helper; when it declines,
		/// the branch falls through to the untouched vanilla method body. A foreign prefix or postfix on
		/// either target still wraps the guard and the original body; a foreign transpiler, or any
		/// foreign patch on a grouping/worker method the fast path bypasses, closes the option in
		/// <see cref="PrepatcherState.Refresh"/>.
		/// </para>
		/// <para>
		/// The two guards install as one pair: both methods are resolved and validated before any
		/// instruction is inserted, so a half-applied pair never reports itself as patched.
		/// </para>
		/// </remarks>
		[FreePatch]
		private static void PatchSocialOpinion(ModuleDefinition module)
		{
			var handler = module.GetType("RimWorld", "ThoughtHandler") ??
						  throw new MissingTypeException("RimWorld.ThoughtHandler");
			var total = FindInstanceMethod(handler, nameof(ThoughtHandler.TotalOpinionOffset), "Verse.Pawn");

			var situational = module.GetType("RimWorld", "SituationalThoughtHandler") ??
							  throw new MissingTypeException("RimWorld.SituationalThoughtHandler");
			var tryCreate = FindInstanceMethod(situational, "TryCreateSocialThought",
				"RimWorld.ThoughtDef", "Verse.Pawn");

			// The helpers take an out result parameter, whose reflection parameter type is a by-ref
			// type; resolve by name instead of the parameter-type binder used by Import.
			var opinionHelper = ImportByName(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.TryTotalOpinionOffset));
			var socialHelper = ImportByName(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.TryCreateSocialThought));

			// Validate the pair before either body is rewritten: a half-applied pair must never
			// report itself as patched.
			ValidateResultGuard(total, typeof(int), expectedParameters: 1);
			ValidateResultGuard(tryCreate, typeof(Thought_SituationalSocial), expectedParameters: 2);
			InsertResultGuard(module, total, opinionHelper, typeof(int), maxStack: 3);
			InsertResultGuard(module, tryCreate, socialHelper, typeof(Thought_SituationalSocial),
				maxStack: 4);

			PrepatcherState.MarkSocialOpinionPatched();
		}

		/// <summary>
		/// Replaces <c>ThoughtHandler.TotalMoodOffset</c> with the one-pass mood grouping path.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The replacement delegates to <see cref="PrepatcherMethods.TotalMoodOffset"/>, which keeps the
		/// vanilla-equivalent fallback when the option is off or a foreign patch conflicts. The body
		/// shape is checked before any instruction is rewritten: a changed vanilla chain leaves the
		/// original body in place rather than installing a reimplementation over it.
		/// </para>
		/// <para>
		/// A foreign prefix or postfix on <c>TotalMoodOffset</c> keeps wrapping the replacement exactly
		/// as it wrapped the original; a foreign transpiler would lose its anchors, and patches on the
		/// grouping methods the fast path bypasses would be skipped entirely. Those conflicts are
		/// detected in <see cref="PrepatcherState.Refresh"/> and close the runtime gate.
		/// </para>
		/// </remarks>
		[FreePatch]
		private static void PatchMoodTotalOffset(ModuleDefinition module)
		{
			try
			{
				InstallMoodTotalOffset(module);
			}
			catch (Exception ex)
			{
				// The state flag stays clear and the gate closes through PrepatcherState; log the stage
				// so the failure is not silent. Re-thrown so the runner reports the install failure and
				// the original body stays in charge.
				YaOptMod.Warning("OptMoodTotalOffsetFastPath: TotalMoodOffset fast path installation failed: " + ex);
				throw;
			}
		}

		private static void InstallMoodTotalOffset(ModuleDefinition module)
		{
			var handler = module.GetType("RimWorld", "ThoughtHandler") ??
						  throw new MissingTypeException("RimWorld.ThoughtHandler");
			var total = FindInstanceMethod(handler, nameof(ThoughtHandler.TotalMoodOffset));
			ValidateMoodTotalOffsetShape(total);

			Replace(module, total, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.TotalMoodOffset), typeof(ThoughtHandler)));

			PrepatcherState.MarkMoodTotalOffsetPatched();
		}

		private static void ValidateMoodTotalOffsetShape(MethodDefinition method)
		{
			const string handlerType = "RimWorld.ThoughtHandler";
			if (method.DeclaringType == null || method.DeclaringType.FullName != handlerType ||
				method.IsStatic || method.HasGenericParameters || method.Parameters.Count != 0 ||
				method.Body == null || method.ReturnType.FullName != "System.Single")
			{
				throw new MissingMethodException(method.FullName, "TotalMoodOffset shape");
			}

			// Bind the required calls to the exact declaring type and method name instead of a loose
			// name match across any type. The full instruction sequence is not pinned: a harmless
			// vanilla IL reshuffle must not disable the optimization on a working target.
			var required = new HashSet<string>(StringComparer.Ordinal)
			{
				"GetDistinctMoodThoughtGroups",
				"MoodOffsetOfGroup"
			};
			var found = new HashSet<string>(StringComparer.Ordinal);
			foreach (var instruction in method.Body.Instructions)
			{
				if (instruction.Operand is MethodReference reference &&
					reference.DeclaringType?.FullName == handlerType &&
					required.Contains(reference.Name))
				{
					found.Add(reference.Name);
				}
			}
			foreach (var name in required)
			{
				if (!found.Contains(name))
					throw new MissingMethodException(method.FullName, "TotalMoodOffset missing " + name);
			}
		}

		/// <summary>
		/// Reuses the opinion evaluated while picking the most-liked love partner, so the lover thought
		/// does not recompute the winner's opinion a second time.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Both targets are replaced at load time, the same way the mood and social opinion fast paths
		/// are: the replacement delegates to <see cref="PrepatcherMethods.LoverBaseMoodOffset"/> and
		/// <see cref="PrepatcherMethods.LoverCurrentStateInternal"/>, which keep a vanilla-equivalent
		/// fallback when the option is off or a conflict closes the fast path. The selection loop the
		/// vanilla utility runs is inlined into the helper; a changed vanilla body shape leaves both
		/// original bodies untouched.
		/// </para>
		/// <para>
		/// A foreign prefix or postfix on either entry method still wraps the replacement exactly as it
		/// wrapped the original; a foreign transpiler on the entry methods, or any foreign patch on the
		/// selection utility the fast path bypasses, is detected in <see cref="PrepatcherState.Refresh"/>
		/// and closes the gate.
		/// </para>
		/// </remarks>
		[FreePatch]
		private static void PatchLoverOpinion(ModuleDefinition module)
		{
			try
			{
				InstallLoverOpinion(module);
			}
			catch (Exception ex)
			{
				// The state flag stays clear and the gate closes through PrepatcherState; log the stage
				// so the failure is not silent. Re-thrown so the runner reports the install failure and
				// the original bodies stay in charge.
				YaOptMod.Warning("OptLoverOpinionReuse: lover opinion reuse installation failed: " + ex);
				throw;
			}
		}

		private static void InstallLoverOpinion(ModuleDefinition module)
		{
			var thoughtType = module.GetType("RimWorld", "Thought_OpinionOfMyLover") ??
							  throw new MissingTypeException("RimWorld.Thought_OpinionOfMyLover");
			var workerType = module.GetType("RimWorld", "ThoughtWorker_OpinionOfMyLover") ??
							 throw new MissingTypeException("RimWorld.ThoughtWorker_OpinionOfMyLover");
			var utilityType = module.GetType("RimWorld", "LovePartnerRelationUtility") ??
							  throw new MissingTypeException("RimWorld.LovePartnerRelationUtility");

			var getter = FindInstanceMethod(thoughtType, "get_BaseMoodOffset");
			ValidateLoverGetterShape(getter);
			var workerState = FindInstanceMethod(workerType, "CurrentStateInternal", "Verse.Pawn");
			ValidateLoverWorkerStateShape(workerState);
			var selection = FindStaticMethod(utilityType, "ExistingMostLikedLovePartnerRel",
				"Verse.Pawn", "System.Boolean");
			ValidateLoverSelectionShape(selection);

			Replace(module, getter, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.LoverBaseMoodOffset), typeof(Thought_OpinionOfMyLover)));
			Replace(module, workerState, Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.LoverCurrentStateInternal),
				typeof(ThoughtWorker_OpinionOfMyLover), typeof(Pawn)));

			PrepatcherState.MarkLoverOpinionPatched();
		}

		private static void ValidateLoverGetterShape(MethodDefinition method)
		{
			const string thoughtType = "RimWorld.Thought_OpinionOfMyLover";
			if (method.DeclaringType == null || method.DeclaringType.FullName != thoughtType ||
				method.IsStatic || method.HasGenericParameters || method.Parameters.Count != 0 ||
				method.Body == null || method.ReturnType.FullName != "System.Single")
			{
				throw new MissingMethodException(method.FullName, "BaseMoodOffset getter shape");
			}
		}

		private static void ValidateLoverWorkerStateShape(MethodDefinition method)
		{
			const string workerType = "RimWorld.ThoughtWorker_OpinionOfMyLover";
			if (method.DeclaringType == null || method.DeclaringType.FullName != workerType ||
				method.IsStatic || method.HasGenericParameters || method.Parameters.Count != 1 ||
				method.Body == null || method.ReturnType.FullName != "RimWorld.ThoughtState")
			{
				throw new MissingMethodException(method.FullName, "CurrentStateInternal shape");
			}
		}

		/// <summary>
		/// Weak check that the selection utility still selects love-partner relations by opinion. The
		/// inlined helper copies this logic; a changed body that drops either anchor means the copy
		/// could drift from vanilla, so the install refuses rather than reimplementing blindly.
		/// </summary>
		private static void ValidateLoverSelectionShape(MethodDefinition method)
		{
			if (method.IsStatic == false || method.Parameters.Count != 2 || method.Body == null)
				throw new MissingMethodException(method.FullName, "ExistingMostLikedLovePartnerRel shape");

			var required = new HashSet<string>(StringComparer.Ordinal)
			{
				"IsLovePartnerRelation",
				"OpinionOf"
			};
			var found = new HashSet<string>(StringComparer.Ordinal);
			foreach (var instruction in method.Body.Instructions)
			{
				if (instruction.Operand is MethodReference reference &&
					reference.DeclaringType?.FullName == "RimWorld.LovePartnerRelationUtility" &&
					required.Contains(reference.Name))
				{
					found.Add(reference.Name);
				}
			}
			// OpinionOf lives on Pawn_RelationsTracker, not the utility; accept it from either declaring
			// type so a relookup through the tracker still matches the expected shape.
			foreach (var instruction in method.Body.Instructions)
			{
				if (instruction.Operand is MethodReference reference && reference.Name == "OpinionOf")
					found.Add(reference.Name);
			}
			foreach (var name in required)
			{
				if (!found.Contains(name))
					throw new MissingMethodException(method.FullName, "selection missing " + name);
			}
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
		/// Replaces the <c>WorldObject.UpdateRateTicks</c> getter so the off-map period can be raised. A body
		/// replacement rather than a Harmony postfix because the getter is read twice per <c>DoTick</c> on the
		/// every-tick path, where a wrapper would cost more than the phase work it only delays.
		/// </summary>
		/// <remarks>
		/// Replacing the base getter leaves any subclass override untouched, and a modded object that reports a
		/// different period then simply fails the ring's own period test and stays on the every-tick path.
		/// </remarks>
		[FreePatch]
		private static void PatchWorldObjectUpdateRate(ModuleDefinition module)
		{
			var type = module.GetType("RimWorld.Planet", "WorldObject") ??
					   throw new MissingTypeException("RimWorld.Planet.WorldObject");

			Replace(module, FindInstanceMethod(type, "get_UpdateRateTicks"),
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.WorldObjectUpdateRateTicks),
					typeof(WorldObject)));

			PrepatcherState.MarkWorldObjectPeriodPatched();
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
		/// Installs the health-tracker fast path: <c>HealthTick</c> is replaced outright, and a gated
		/// three-way branch is inserted into <c>HealthTickInterval</c> ahead of its hediff loop.
		/// </summary>
		/// <remarks>
		/// Every anchor is resolved and shape-checked before the first mutation, so a mismatch leaves
		/// both original bodies untouched. The interval insertion only prepends a branch; the original
		/// loop, its per-hediff try/catch and the post-loop immunity logic all keep their instructions,
		/// labels and exception handlers. A thrown <see cref="MissingMethodException"/> aborts the free
		/// patch and the state flag stays clear, which closes the gate through <see cref="PrepatcherState"/>.
		/// </remarks>
		[FreePatch]
		private static void PatchHealthTickFast(ModuleDefinition module)
		{
			try
			{
				InstallHealthTickFast(module);
			}
			catch (Exception ex)
			{
				// The state flag stays clear and the gate closes through PrepatcherState; log the stage
				// so the failure is not silent. Re-thrown so the runner reports the install failure and
				// the original bodies remain the ones in charge.
				YaOptMod.Warning("OptSkipEmptyHediffCompTick: HealthTick fast path installation failed: " + ex);
				throw;
			}
		}

		private static void InstallHealthTickFast(ModuleDefinition module)
		{
			var type = module.GetType("Verse", "Pawn_HealthTracker") ??
					   throw new MissingTypeException("Verse.Pawn_HealthTracker");

			var healthTick = FindInstanceMethod(type, nameof(Pawn_HealthTracker.HealthTick));
			var interval = FindInstanceMethod(type, nameof(Pawn_HealthTracker.HealthTickInterval),
				"System.Int32");

			// Validate before any write: a failed anchor check must not leave a half-rewritten body.
			ValidateHealthTickShape(healthTick);
			var intervalAnchors = FindIntervalAnchors(interval);
			PrepatcherState.SetHealthIntervalSkippedMembers(
				CollectSkippedMemberKeys(interval, intervalAnchors.AfterEntry, intervalAnchors.ContinueAnchor));

			Replace(module, healthTick,
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.HealthTick),
					typeof(Pawn_HealthTracker)));

			InsertIntervalFastPath(module, interval, intervalAnchors);

			PrepatcherState.MarkHealthTickFastPatched();
		}

		private static void ValidateHealthTickShape(MethodDefinition method)
		{
			if (method.IsStatic || method.ReturnType.FullName != "System.Void")
				throw new MissingMethodException(method.FullName, "HealthTick shape");

			var names = CollectCalledNames(method);
			foreach (var required in new[] { "Tick", "PostTick", "get_ShouldRemove", "RemoveHediff" })
			{
				if (!names.Contains(required))
					throw new MissingMethodException(method.FullName, "HealthTick missing " + required);
			}
		}

		/// <summary>
		/// Resolves the interval's entry body anchor, the entry early return the <c>DoneReturn</c>
		/// branch reuses, and the post-sweep <c>if (Dead)</c> check the <c>DoneContinue</c> branch
		/// re-enters. Every anchor is shape-checked before the body is edited.
		/// </summary>
		private static (Instruction AfterEntry, Instruction EntryBranch, Instruction EntryRet,
			Instruction ContinueAnchor) FindIntervalAnchors(MethodDefinition method)
		{
			var body = method.Body;
			var instructions = body.Instructions;

			Instruction immunity = null;
			foreach (var instruction in instructions)
			{
				if (instruction.Operand is MethodReference reference &&
					reference.Name == "ImmunityHandlerTickInterval")
				{
					immunity = instruction;
					break;
				}
			}
			if (immunity == null)
				throw new MissingMethodException(method.FullName, "immunity anchor");

			// Entry check: `ldarg.0; call get_Dead; <conditional branch>; ret; <body>`.
			Instruction entryDead = null;
			foreach (var instruction in instructions)
			{
				if (IsDeadCall(instruction))
				{
					entryDead = instruction;
					break;
				}
			}
			if (entryDead == null)
				throw new MissingMethodException(method.FullName, "entry Dead check");

			var entryIndex = instructions.IndexOf(entryDead);
			var entryBranch = instructions[entryIndex + 1];
			if (!IsConditionalBranch(entryBranch))
				throw new MissingMethodException(method.FullName, "entry Dead branch");

			var afterEntry = entryBranch.Operand as Instruction;
			if (afterEntry == null)
				throw new MissingMethodException(method.FullName, "entry body anchor");

			var entryRet = instructions[entryIndex + 2];
			if (entryRet.OpCode.Code != Code.Ret)
				throw new MissingMethodException(method.FullName, "entry early return");

			// Any other branch into the body anchor would skip the inserted guard. Reject the shape
			// rather than silently leave a second unreachable path.
			foreach (var instruction in instructions)
			{
				if (!ReferenceEquals(instruction, entryBranch) &&
					instruction.Operand is Instruction target &&
					ReferenceEquals(target, afterEntry))
					throw new MissingMethodException(method.FullName, "extra branch into body anchor");
			}

			// Post-sweep check: `ldarg.0; call get_Dead; <conditional branch>; ret; <immunity>`.
			// The in-loop Dead check lives inside the per-hediff try/catch, so the post-sweep check is
			// the last get_Dead call before the immunity call that sits outside an exception handler.
			var immunityIndex = instructions.IndexOf(immunity);
			Instruction postDead = null;
			for (var i = immunityIndex - 1; i >= 0; i--)
			{
				if (IsDeadCall(instructions[i]) && !InExceptionHandler(body, instructions[i]))
				{
					postDead = instructions[i];
					break;
				}
			}
			if (postDead == null)
				throw new MissingMethodException(method.FullName, "post-sweep Dead check");

			var postIndex = instructions.IndexOf(postDead);
			var continueAnchor = instructions[postIndex - 1];
			if (continueAnchor == null || continueAnchor.OpCode.Name != "ldarg.0")
				throw new MissingMethodException(method.FullName, "post-sweep check anchor");

			var postBranch = instructions[postIndex + 1];
			if (!IsConditionalBranch(postBranch))
				throw new MissingMethodException(method.FullName, "post-sweep Dead branch");
			var postRet = instructions[postIndex + 2];
			if (postRet.OpCode.Code != Code.Ret)
				throw new MissingMethodException(method.FullName, "post-sweep early return");

			var names = CollectCalledNames(method);
			foreach (var required in new[]
				{ "TickInterval", "PostTickInterval", "get_ShouldRemove", "RemoveHediff",
					"ImmunityHandlerTickInterval" })
			{
				if (!names.Contains(required))
					throw new MissingMethodException(method.FullName, "interval missing " + required);
			}

			if (InExceptionHandler(body, afterEntry) || InExceptionHandler(body, continueAnchor))
				throw new MissingMethodException(method.FullName, "anchor inside exception handler");

			return (afterEntry, entryBranch, entryRet, continueAnchor);
		}

		private static bool IsDeadCall(Instruction instruction)
		{
			return instruction.Operand is MethodReference reference && reference.Name == "get_Dead";
		}

		/// <summary>
		/// Prepends the gated branch to the interval body. <see cref="HediffTickFastPath.Fallback"/>
		/// falls through to the original loop; <see cref="HediffTickFastPath.DoneContinue"/> re-enters the
		/// post-sweep Dead check; <see cref="HediffTickFastPath.DoneReturn"/> branches to the existing
		/// entry early return. No new <c>ret</c> is inserted into the original fall-through path.
		/// </summary>
		private static void InsertIntervalFastPath(ModuleDefinition module, MethodDefinition method,
			(Instruction AfterEntry, Instruction EntryBranch, Instruction EntryRet,
				Instruction ContinueAnchor) anchors)
		{
			var body = method.Body;
			var il = body.GetILProcessor();
			var helper = Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.HealthTickIntervalFast),
				typeof(Pawn_HealthTracker), typeof(int));

			var outcome = new VariableDefinition(module.TypeSystem.Int32);
			body.Variables.Add(outcome);

			var loadThis = il.Create(OpCodes.Ldarg_0);
			var loadDelta = il.Create(OpCodes.Ldarg, method.Parameters[0]);
			var call = il.Create(OpCodes.Call, helper);
			var storeOutcome = il.Create(OpCodes.Stloc, outcome);
			var loadFallback = il.Create(OpCodes.Ldloc, outcome);
			var ldcFallback = il.Create(OpCodes.Ldc_I4, HediffTickFastPath.Fallback);
			var beqFallback = il.Create(OpCodes.Beq, anchors.AfterEntry);
			var loadReturn = il.Create(OpCodes.Ldloc, outcome);
			var ldcReturn = il.Create(OpCodes.Ldc_I4, HediffTickFastPath.DoneReturn);
			var beqReturn = il.Create(OpCodes.Beq, anchors.EntryRet);
			var brContinue = il.Create(OpCodes.Br, anchors.ContinueAnchor);

			// The original entry branch used to land directly on AfterEntry, which would skip the guard.
			// Repoint it at the first guard instruction so the fast path is reachable; the fallback
			// branch below still returns to AfterEntry.
			anchors.EntryBranch.Operand = loadThis;

			il.InsertBefore(anchors.AfterEntry, loadThis);
			il.InsertBefore(anchors.AfterEntry, loadDelta);
			il.InsertBefore(anchors.AfterEntry, call);
			il.InsertBefore(anchors.AfterEntry, storeOutcome);
			il.InsertBefore(anchors.AfterEntry, loadFallback);
			il.InsertBefore(anchors.AfterEntry, ldcFallback);
			il.InsertBefore(anchors.AfterEntry, beqFallback);
			il.InsertBefore(anchors.AfterEntry, loadReturn);
			il.InsertBefore(anchors.AfterEntry, ldcReturn);
			il.InsertBefore(anchors.AfterEntry, beqReturn);
			il.InsertBefore(anchors.AfterEntry, brContinue);

			// The helper call holds `this` plus the delta argument on the stack at once.
			body.MaxStackSize = Math.Max(body.MaxStackSize, 2);
		}

		private static HashSet<string> CollectSkippedMemberKeys(MethodDefinition method,
			Instruction start, Instruction end)
		{
			var keys = new HashSet<string>(StringComparer.Ordinal);
			for (var instruction = start; instruction != null && !ReferenceEquals(instruction, end);
				instruction = instruction.Next)
			{
				switch (instruction.Operand)
				{
					case MethodReference methodReference:
						keys.Add(MemberKey(methodReference.DeclaringType, methodReference.Name));
						break;
					case FieldReference fieldReference:
						keys.Add(MemberKey(fieldReference.DeclaringType, fieldReference.Name));
						break;
				}
			}
			return keys;
		}

		private static string MemberKey(TypeReference type, string name)
		{
			return (type?.FullName ?? "") + "::" + name;
		}

		private static HashSet<string> CollectCalledNames(MethodDefinition method)
		{
			var names = new HashSet<string>();
			foreach (var instruction in method.Body.Instructions)
			{
				if (instruction.Operand is MethodReference reference)
					names.Add(reference.Name);
			}
			return names;
		}

		private static bool IsConditionalBranch(Instruction instruction)
		{
			var name = instruction.OpCode.Name;
			return name == "beq" || name == "beq.s" ||
				name == "bne.un" || name == "bne.un.s" ||
				name == "blt" || name == "blt.s" || name == "blt.un" || name == "blt.un.s" ||
				name == "bgt" || name == "bgt.s" || name == "bgt.un" || name == "bgt.un.s" ||
				name == "ble" || name == "ble.s" || name == "ble.un" || name == "ble.un.s" ||
				name == "bge" || name == "bge.s" || name == "bge.un" || name == "bge.un.s" ||
				name == "brtrue" || name == "brtrue.s" ||
				name == "brfalse" || name == "brfalse.s";
		}

		private static bool InExceptionHandler(MethodBody body, Instruction target)
		{
			foreach (var handler in body.ExceptionHandlers)
			{
				if (Covers(handler.TryStart, handler.TryEnd, target) ||
					Covers(handler.HandlerStart, handler.HandlerEnd, target))
					return true;
			}
			return false;
		}

		private static bool Covers(Instruction start, Instruction end, Instruction target)
		{
			if (start == null)
				return false;
			for (var instruction = start; instruction != null; instruction = instruction.Next)
			{
				if (ReferenceEquals(instruction, target))
					return true;
				if (end != null && ReferenceEquals(instruction, end))
					return false;
			}
			return false;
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
		/// Replaces <c>PawnRenderNodeProperties.Worker</c> with a body that reads the cached
		/// <c>workerInt</c> field and only falls back to the dictionary lookup when it is null.
		/// </summary>
		/// <remarks>
		/// Vanilla's getter calls <c>GenWorker&lt;PawnRenderNodeWorker&gt;.Get(workerClass)</c> on every
		/// access, hashing the worker type in a dictionary even though <c>EnsureInitialized()</c> already
		/// cached the instance in <c>workerInt</c>, and that getter is on the render preparation path for
		/// every node and every draw request. A load-time body replacement keeps the hit path one field
		/// read; a Harmony prefix or postfix would instead keep the getter out of the inline set.
		/// </remarks>
		[FreePatch]
		private static void PatchPawnRenderNodeWorker(ModuleDefinition module)
		{
			var properties = module.GetType("Verse", "PawnRenderNodeProperties") ??
							 throw new MissingTypeException("Verse.PawnRenderNodeProperties");
			Replace(module, FindInstanceMethod(properties, "get_Worker"),
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.PawnRenderNodeWorker),
					typeof(PawnRenderNodeProperties)));

			PrepatcherState.MarkPawnRenderNodeWorkerPatched();
		}

		/// <summary>
		/// Prepends the audit-plus-scan guard to <c>VerbTracker.VerbsTick</c>. When the fast path handles the
		/// tracker the method returns before the vanilla loop; otherwise the untouched original body runs.
		/// </summary>
		/// <remarks>
		/// The original body is deliberately preserved: it is the fallback for subclassed verbs, for the
		/// option being off, and for a plan that must be rebuilt. Only the audit helper runs on the fast
		/// path, and it lives in this assembly.
		/// </remarks>
		[FreePatch]
		private static void PatchVerbTracker(ModuleDefinition module)
		{
			var type = module.GetType("Verse", "VerbTracker") ??
					   throw new MissingTypeException("Verse.VerbTracker");
			var tick = FindInstanceMethod(type, "VerbsTick");

			var active = ImportField(module, typeof(VerbTickGate), nameof(VerbTickGate.Active));
			var helper = Import(module, typeof(PrepatcherMethods),
				nameof(PrepatcherMethods.TryVerbsTickFastPath), typeof(VerbTracker));
			PrependVerbTickGuard(tick, active, helper);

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
		/// Replaces <c>JobDriver.CurToil</c> and <c>JobDriver.HaveCurToil</c> with bodies whose hot
		/// paths can be inlined, moving <c>CurToil</c>'s error log into a cold helper.
		/// </summary>
		/// <remarks>
		/// Both are non-virtual direct calls in vanilla; a body replacement covers every caller,
		/// including mod job drivers, without touching the call sites. A Harmony prefix or postfix
		/// would keep the getters out of the inline set altogether.
		/// </remarks>
		[FreePatch]
		private static void PatchJobDriverCurToil(ModuleDefinition module)
		{
			var type = module.GetType("Verse.AI", "JobDriver") ??
					   throw new MissingTypeException("Verse.AI.JobDriver");
			var curToil = FindInstanceMethod(type, "get_CurToil");
			var haveCurToil = FindInstanceMethod(type, "get_HaveCurToil");

			// Both bodies are copied into the replacement logic, so a changed vanilla body would
			// otherwise install the old checks silently. Validate the pair before replacing either.
			RequireBody(curToil,
				"ldarg.0",
				"ldfld System.Int32 Verse.AI.JobDriver::curToilIndex",
				"ldc.i4.0",
				"blt.s *",
				"ldarg.0",
				"ldfld Verse.AI.Job Verse.AI.JobDriver::job",
				"brfalse.s *",
				"ldarg.0",
				"ldfld Verse.Pawn Verse.AI.JobDriver::pawn",
				"callvirt Verse.AI.Job Verse.Pawn::get_CurJob()",
				"ldarg.0",
				"ldfld Verse.AI.Job Verse.AI.JobDriver::job",
				"beq.s *",
				"ldnull",
				"ret",
				"ldarg.0",
				"ldfld System.Int32 Verse.AI.JobDriver::curToilIndex",
				"ldarg.0",
				"ldfld System.Collections.Generic.List`1<Verse.AI.Toil> Verse.AI.JobDriver::toils",
				"callvirt System.Int32 System.Collections.Generic.List`1<Verse.AI.Toil>::get_Count()",
				"blt *",
				"ldc.i4.8",
				"newarr System.String",
				"dup",
				"ldc.i4.0",
				"ldarg.0",
				"ldfld Verse.Pawn Verse.AI.JobDriver::pawn",
				"dup",
				"brtrue.s *",
				"pop",
				"ldnull",
				"br.s *",
				"callvirt System.String System.Object::ToString()",
				"stelem.ref",
				"dup",
				"ldc.i4.1",
				"ldstr  with job ",
				"stelem.ref",
				"dup",
				"ldc.i4.2",
				"ldarg.0",
				"ldfld Verse.Pawn Verse.AI.JobDriver::pawn",
				"callvirt Verse.AI.Job Verse.Pawn::get_CurJob()",
				"dup",
				"brtrue.s *",
				"pop",
				"ldnull",
				"br.s *",
				"callvirt System.String System.Object::ToString()",
				"stelem.ref",
				"dup",
				"ldc.i4.3",
				"ldstr  tried to get CurToil with curToilIndex=",
				"stelem.ref",
				"dup",
				"ldc.i4.4",
				"ldarg.0",
				"ldflda System.Int32 Verse.AI.JobDriver::curToilIndex",
				"call System.String System.Int32::ToString()",
				"stelem.ref",
				"dup",
				"ldc.i4.5",
				"ldstr  but only has ",
				"stelem.ref",
				"dup",
				"ldc.i4.6",
				"ldarg.0",
				"ldfld System.Collections.Generic.List`1<Verse.AI.Toil> Verse.AI.JobDriver::toils",
				"callvirt System.Int32 System.Collections.Generic.List`1<Verse.AI.Toil>::get_Count()",
				"stloc.0",
				"ldloca.s *",
				"call System.String System.Int32::ToString()",
				"stelem.ref",
				"dup",
				"ldc.i4.7",
				"ldstr  toils.",
				"stelem.ref",
				"call System.String System.String::Concat(System.String[])",
				"call System.Void Verse.Log::Error(System.String)",
				"ldnull",
				"ret",
				"ldarg.0",
				"ldfld System.Collections.Generic.List`1<Verse.AI.Toil> Verse.AI.JobDriver::toils",
				"ldarg.0",
				"ldfld System.Int32 Verse.AI.JobDriver::curToilIndex",
				"callvirt !0 System.Collections.Generic.List`1<Verse.AI.Toil>::get_Item(System.Int32)",
				"ret");
			RequireBody(haveCurToil,
				"ldarg.0",
				"ldfld System.Int32 Verse.AI.JobDriver::curToilIndex",
				"ldc.i4.0",
				"blt.s *",
				"ldarg.0",
				"ldfld System.Int32 Verse.AI.JobDriver::curToilIndex",
				"ldarg.0",
				"ldfld System.Collections.Generic.List`1<Verse.AI.Toil> Verse.AI.JobDriver::toils",
				"callvirt System.Int32 System.Collections.Generic.List`1<Verse.AI.Toil>::get_Count()",
				"bge.s *",
				"ldarg.0",
				"ldfld Verse.AI.Job Verse.AI.JobDriver::job",
				"brfalse.s *",
				"ldarg.0",
				"ldfld Verse.Pawn Verse.AI.JobDriver::pawn",
				"callvirt Verse.AI.Job Verse.Pawn::get_CurJob()",
				"ldarg.0",
				"ldfld Verse.AI.Job Verse.AI.JobDriver::job",
				"ceq",
				"ret",
				"ldc.i4.0",
				"ret");

			Replace(module, curToil,
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.JobDriverCurToil),
					typeof(JobDriver)));
			Replace(module, haveCurToil,
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.JobDriverHaveCurToil),
					typeof(JobDriver)));

			PrepatcherState.MarkJobDriverCurToilPatched();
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

		/// <summary>
		/// Checks that the entry is an instance method with a non-empty body, the expected parameter
		/// count and return type, and that no exception handler or existing branch edge owns the first
		/// instruction. Throws <see cref="MissingMethodException"/> otherwise; nothing is rewritten.
		/// </summary>
		private static void ValidateResultGuard(MethodDefinition method, Type resultType,
			int expectedParameters)
		{
			ValidateInsertableEntry(method, resultType, expectedParameters);
		}

		private static void ValidateInsertableEntry(MethodDefinition method, Type resultType,
			int expectedParameters)
		{
			var body = method.Body;
			if (method.IsStatic || body == null || body.Instructions.Count == 0 ||
				method.Parameters.Count != expectedParameters ||
				method.ReturnType.FullName != resultType.FullName)
			{
				throw new MissingMethodException(method.FullName, "insertable entry");
			}

			var original = body.Instructions[0];
			if (body.ExceptionHandlers.Any(handler => handler.TryEnd == original ||
													 handler.HandlerEnd == original) ||
				InExceptionHandler(body, original) || HasBranchTarget(body, original))
			{
				throw new MissingMethodException(method.FullName, "insertable entry");
			}
		}

		/// <summary>
		/// Inserts "if (Helper(this, args, out result)) return result;" before the original body. The
		/// branch target is the original first instruction, so its labels and exception blocks stay
		/// attached to the vanilla entry point.
		/// </summary>
		/// <remarks>
		/// The result local is appended to the body's locals and <see cref="MethodBody.InitLocals"/> is
		/// set so the helper's out value is always stored before the guard returns. The original body is
		/// preserved byte for byte when the helper declines.
		/// </remarks>
		private static void InsertResultGuard(ModuleDefinition module, MethodDefinition method,
			MethodReference helper, Type resultType, int maxStack)
		{
			var body = method.Body;
			var original = body.Instructions[0];

			var resultLocal = new VariableDefinition(module.ImportReference(resultType));
			body.Variables.Add(resultLocal);
			body.InitLocals = true;

			var il = body.GetILProcessor();
			il.InsertBefore(original, il.Create(OpCodes.Ldarg_0));
			for (var i = 0; i < method.Parameters.Count; i++)
				il.InsertBefore(original, il.Create(OpCodes.Ldarg, method.Parameters[i]));
			il.InsertBefore(original, il.Create(OpCodes.Ldloca_S, resultLocal));
			il.InsertBefore(original, il.Create(OpCodes.Call, helper));
			il.InsertBefore(original, il.Create(OpCodes.Brfalse, original));
			il.InsertBefore(original, il.Create(OpCodes.Ldloc, resultLocal));
			il.InsertBefore(original, il.Create(OpCodes.Ret));

			body.MaxStackSize = Math.Max(body.MaxStackSize, maxStack);
		}

		/// <summary>
		/// True when an existing branch or switch edge targets <paramref name="target"/>. Such an edge
		/// would skip the prepended guard, so the install refuses rather than retarget it.
		/// </summary>
		private static bool HasBranchTarget(MethodBody body, Instruction target)
		{
			foreach (var instruction in body.Instructions)
			{
				if (ReferenceEquals(instruction.Operand, target))
					return true;
				if (instruction.Operand is Instruction[] targets && targets.Contains(target))
					return true;
			}
			return false;
		}

		/// <summary>
		/// Inserts "if (Active &amp;&amp; TryVerbsTickFastPath(this)) return;" before the original body. The
		/// branch target is the original first instruction, so its labels and exception blocks stay attached
		/// to the vanilla entry point.
		/// </summary>
		private static void PrependVerbTickGuard(MethodDefinition method, FieldReference activeField,
			MethodReference helper)
		{
			ValidateInsertableEntry(method, typeof(void), 0);
			var body = method.Body;
			var original = body.Instructions[0];

			var il = body.GetILProcessor();
			il.InsertBefore(original, il.Create(OpCodes.Ldsfld, activeField));
			il.InsertBefore(original, il.Create(OpCodes.Brfalse, original));
			il.InsertBefore(original, il.Create(OpCodes.Ldarg_0));
			il.InsertBefore(original, il.Create(OpCodes.Call, helper));
			il.InsertBefore(original, il.Create(OpCodes.Brfalse, original));
			il.InsertBefore(original, il.Create(OpCodes.Ret));
			// The guard peaks at one value (the tracker) before the helper call.
			body.MaxStackSize = Math.Max(body.MaxStackSize, 1);
		}

		private static bool HasReturn(MethodDefinition method)
		{
			return method.Body.Instructions.Any(instruction => instruction.OpCode == OpCodes.Ret);
		}

		/// <summary>
		/// Rejects a body that is not exactly the instruction sequence the replacement was written against.
		/// </summary>
		/// <remarks>
		/// <para>
		/// A replacement copies vanilla's logic into this assembly, so it cannot notice a changed vanilla body
		/// the way a transpiler notices a missing anchor: the signature still matches and the old logic would
		/// be installed on top of the new one. Checking the instructions first turns that silent divergence
		/// into a skipped optimization, which for these bodies only costs the speedup.
		/// </para>
		/// <para>
		/// An expectation ending in <c>*</c> accepts any operand, which is how branch targets are matched:
		/// those are offsets into the method being written, not something a caller can spell out.
		/// </para>
		/// </remarks>
		private static void RequireBody(MethodDefinition method, params string[] expected)
		{
			var body = method.Body;
			if (body.Instructions.Count != expected.Length || body.ExceptionHandlers.Count != 0)
				throw new MissingMethodException(method.FullName, "body shape");

			for (var i = 0; i < expected.Length; i++)
			{
				var actual = body.Instructions[i];
				if (Describe(actual) == expected[i])
					continue;
				if (expected[i].EndsWith(" *", StringComparison.Ordinal) &&
					actual.OpCode.Name == expected[i].Substring(0, expected[i].Length - 2))
					continue;
				throw new MissingMethodException(method.FullName, "body shape");
			}
		}

		/// <summary>
		/// Weak shape check for the <c>TickManager.ExposeData</c> append anchor.
		/// </summary>
		/// <remarks>
		/// <para>
		/// This anchor is not a body copy. The call is appended in front of the existing returns, so vanilla's
		/// logic stays where it is and a changed sequence cannot be installed over it - which is the failure
		/// <see cref="RequireBody"/> exists to catch. Pinning the whole sequence here would buy no correctness
		/// and would cost a lot: one persisted field added to <c>TickManager</c> in a future build would fail
		/// this check, and the failed-invocation rollback would then take <c>Current.set_Game</c> and the
		/// hash-offset bodies down with it.
		/// </para>
		/// <para>
		/// What the append does need is that this is still the load-time scribe body with exactly one exit. A
		/// second exit or a handler boundary would mean the publish sits on a path vanilla does not take while
		/// loading, and that case is silent: the cache would keep the instance the load discarded, and every
		/// modulo test on it would answer the same way on every tick. The <c>Scribe_Values.Look</c> call is the
		/// cheap proof that the counter is still persisted here at all, which is the fact the anchor relies on
		/// rather than the exact field list.
		/// </para>
		/// </remarks>
		private static void RequireExposeDataAnchor(MethodDefinition method)
		{
			if (method.IsStatic || method.Parameters.Count != 0 || method.ReturnType.FullName != "System.Void")
				throw new MissingMethodException(method.FullName, "void exposable");

			var body = method.Body;
			if (body.ExceptionHandlers.Count != 0)
				throw new MissingMethodException(method.FullName, "insertable body");

			var returns = 0;
			var scribesValues = false;
			for (var i = 0; i < body.Instructions.Count; i++)
			{
				var instruction = body.Instructions[i];
				if (instruction.OpCode == OpCodes.Ret)
				{
					returns++;
				}
				else if (instruction.Operand is MethodReference reference &&
						 reference.DeclaringType.Name == nameof(Scribe_Values) &&
						 reference.Name == nameof(Scribe_Values.Look))
				{
					scribesValues = true;
				}
			}
			if (returns != 1)
				throw new MissingMethodException(method.FullName, "single ret");
			if (!scribesValues)
				throw new MissingMethodException(method.FullName, "exposable body");
		}

		private static string Describe(Instruction instruction)
		{
			switch (instruction.Operand)
			{
				case null:
					return instruction.OpCode.Name;
				case Instruction target:
					return instruction.OpCode.Name + " " + target.Offset.ToString("x4");
				case MethodReference method:
					return instruction.OpCode.Name + " " + method.FullName;
				case FieldReference field:
					return instruction.OpCode.Name + " " + field.FullName;
				default:
					return instruction.OpCode.Name + " " + instruction.Operand;
			}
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

		/// <summary>
		/// Resolves a static helper by name only. Used where the helper's out result parameter makes
		/// the parameter-type binder unable to match <see cref="Import"/>.
		/// </summary>
		private static MethodReference ImportByName(ModuleDefinition module, Type type, string name)
		{
			var method = type.GetMethod(name,
				BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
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
			// The name is a hand-written string on many call sites, so the message carries the parameter list:
			// a property read as `get_X` instead of `X` (or the reverse) is the usual mistake.
			throw new MissingMethodException(
				$"Method '{type.FullName}::{name}({string.Join(", ", parameterTypes)})' not found.");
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
			throw new MissingMethodException(
				$"Method '{type.FullName}::{name}({string.Join(", ", parameterTypes)})' not found.");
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