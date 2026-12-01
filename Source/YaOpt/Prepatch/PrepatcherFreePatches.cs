using Mono.Cecil;
using Mono.Cecil.Cil;
using Prepatcher;
using RimWorld;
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
		/// Replaces both region lookup bodies with the direct grid read. A load-time replacement is
		/// used instead of a Harmony prefix because the prefix wrapper alone costs more per call than
		/// the rebuild bookkeeping it removes, while the replacement stays inlineable at call sites.
		/// </summary>
		[FreePatch]
		private static void PatchRegionQuery(ModuleDefinition module)
		{
			var query = module.GetType("Verse", "RegionAndRoomQuery") ??
						throw new MissingTypeException("Verse.RegionAndRoomQuery");
			Replace(module, FindStaticMethod(query, nameof(RegionAndRoomQuery.RegionAt),
					"Verse.IntVec3", "Verse.Map", "Verse.RegionType"),
				Import(module, typeof(PrepatcherMethods), nameof(PrepatcherMethods.RegionAt),
					typeof(IntVec3), typeof(Map), typeof(RegionType)));

			var grid = module.GetType("Verse", "RegionGrid") ??
					   throw new MissingTypeException("Verse.RegionGrid");
			Replace(module, FindInstanceMethod(grid, nameof(RegionGrid.GetValidRegionAt),
					"Verse.IntVec3"),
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