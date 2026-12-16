using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Reuses the frozen state and the post-deduction food category inside
	/// <see cref="Need_Food.NeedInterval"/> through method-local values, and optionally hoists
	/// <see cref="Need_Food.MaxLevel"/> for the category comparison.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla reads <see cref="Need.IsFrozen"/> twice and evaluates <see cref="Need_Food.CurCategory"/>
	/// for each <see cref="Need_Food.Starving"/> check. The frozen result and the post-deduction
	/// category are stable across one synchronous interval: thing ticks run on the main thread and
	/// nothing between the reads changes the pawn state, so a local copy is observable-equivalent.
	/// </para>
	/// <para>
	/// The category local is read <b>after</b> the level deduction. Reusing a pre-deduction category
	/// for the two starving checks would diverge on the interval that crosses a category boundary:
	/// vanilla would keep the starving tick and add Malnutrition, while the stale category would
	/// clear the tick and reduce it. The deduction-side category feeding the food fall rate keeps
	/// its own read point and is not hoisted onto the starving checks.
	/// </para>
	/// <para>
	/// Tier A keeps the <see cref="Need.CurLevel"/> setter call and its clamp intact; only the
	/// duplicated frozen and category reads are removed. Tier B additionally hoists <see
	/// cref="Need_Food.MaxLevel"/> and inlines the category thresholds against <c>CurLevel /
	/// maxLevel</c>; the setter's own clamp read is still preserved. The pre-deduction fall chain,
	/// the <c>Rand.ValueSeeded</c> call sequence and the Malnutrition severity adjustments are
	/// unchanged.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptFoodNeedLocalHoist"/>
	[HarmonyPatch(typeof(Need_Food), nameof(Need_Food.NeedInterval))]
	internal static class RimWorld_Need_Food_NeedInterval_LocalHoist
	{
		private const string SkippedKey = "YaOpt.Setting.Option.FoodNeedLocalHoist.Skipped";

		private static readonly MethodInfo FrozenGetter =
			AccessTools.Method(typeof(Need), "get_IsFrozen");

		private static readonly MethodInfo FallGetter =
			AccessTools.Method(typeof(Need_Food), "get_FoodFallPerTick");

		private static readonly MethodInfo StarvingGetter =
			AccessTools.Method(typeof(Need_Food), "get_Starving");

		private static readonly MethodInfo Setter =
			AccessTools.Method(typeof(Need), "set_CurLevel", new[] { typeof(float) });

		// Tier B-only members. A null resolution falls back to Tier A, which calls the real
		// CurCategory getter once after the deduction, instead of refusing the option.
		private static readonly MethodInfo MaxLevelGetter =
			AccessTools.Method(typeof(Need_Food), "get_MaxLevel");

		private static readonly MethodInfo CurLevelGetter =
			AccessTools.Method(typeof(Need), "get_CurLevel");

		private static readonly MethodInfo ThreshUrgentlyGetter =
			AccessTools.Method(typeof(Need_Food), "get_PercentageThreshUrgentlyHungry");

		private static readonly MethodInfo ThreshHungryGetter =
			AccessTools.Method(typeof(Need_Food), "get_PercentageThreshHungry");

		private static readonly MethodInfo CategoryGetter =
			AccessTools.Method(typeof(Need_Food), "get_CurCategory");

		/// <summary>
		/// Mirrors an install refusal into the settings row, which shows a marker and this reason
		/// instead of looking active while the vanilla body stays in place.
		/// </summary>
		private static void ReportSkip(string reason)
		{
			var option = YaOptGlobal.Settings?.OptFoodNeedLocalHoist;
			if (option == null)
				return;

			var text = reason ?? string.Empty;
			if (option.RuntimeSkipReason == text)
				return;

			option.RuntimeSkipReason = text;
			YaOptGlobal.InvalidateMarkers();
		}

		private static void ReportSkipped()
		{
			ReportSkip(SkippedKey.Translate().ToString());
		}

		static bool Prepare()
		{
			var option = YaOptGlobal.Settings?.OptFoodNeedLocalHoist;
			if (option == null || !option.Enabled)
			{
				ReportSkip(string.Empty);
				return false;
			}

			if (FrozenGetter == null || FallGetter == null || StarvingGetter == null || Setter == null ||
				CategoryGetter == null)
			{
				var missing = new List<string>(5);
				if (FrozenGetter == null)
					missing.Add("Need.IsFrozen");
				if (FallGetter == null)
					missing.Add("Need_Food.FoodFallPerTick");
				if (StarvingGetter == null)
					missing.Add("Need_Food.Starving");
				if (Setter == null)
					missing.Add("Need.CurLevel setter");
				if (CategoryGetter == null)
					missing.Add("Need_Food.CurCategory");
				YaOptMod.Warning("Food need local hoist: required members could not be resolved (" +
					string.Join(", ", missing) + "); the option is inactive.");
				ReportSkipped();
				return false;
			}

			ReportSkip(string.Empty);
			return true;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
			ILGenerator generator, MethodBase __originalMethod)
		{
			var list = new List<CodeInstruction>(instructions);

			if (FrozenGetter == null || FallGetter == null || StarvingGetter == null || Setter == null ||
				CategoryGetter == null)
			{
				Fail("anchor getters could not be resolved", __originalMethod);
				return list;
			}

			var frozenCalls = new List<int>();
			var starvingCalls = new List<int>();
			var fallCall = -1;
			var setterCall = -1;

			// Materialize once and classify every anchor by exact MethodBase equality.
			for (var i = 0; i < list.Count; i++)
			{
				var instruction = list[i];
				if (instruction.opcode == OpCodes.Callvirt && Equals(instruction.operand, FrozenGetter))
					frozenCalls.Add(i);
				else if (instruction.opcode == OpCodes.Call && Equals(instruction.operand, FallGetter))
					fallCall = i;
				else if (instruction.opcode == OpCodes.Call && Equals(instruction.operand, StarvingGetter))
					starvingCalls.Add(i);
				else if (instruction.opcode == OpCodes.Callvirt && Equals(instruction.operand, Setter))
					setterCall = i;
			}

			if (frozenCalls.Count != 2 || fallCall < 0 || starvingCalls.Count != 2 || setterCall < 0)
			{
				Fail("expected two IsFrozen, one FoodFallPerTick, two Starving and one CurLevel setter " +
					"anchor", __originalMethod);
				return list;
			}

			var frozenA = frozenCalls[0];
			var frozenB = frozenCalls[1];
			var starvingA = starvingCalls[0];
			var starvingB = starvingCalls[1];

			// Strict source order: frozenA < fall < setter < starvingA < frozenB < starvingB. A
			// foreign transpiler that reordered or duplicated calls does not match this layout.
			if (!(frozenA < fallCall && fallCall < setterCall && setterCall < starvingA &&
				starvingA < frozenB && frozenB < starvingB))
			{
				Fail("anchor order did not match the vanilla NeedInterval body", __originalMethod);
				return list;
			}

			bool At(int index) => index >= 0 && index < list.Count;

			// The fall-rate expression: ldarg.0; call get_CurLevel; ldarg.0; call get_FoodFallPerTick;
			// ldc.r4 150; mul; sub; callvirt set_CurLevel.
			if (!At(fallCall - 1) || list[fallCall - 1].opcode != OpCodes.Ldarg_0 ||
				!At(fallCall + 1) || !Is150Float(list[fallCall + 1]) ||
				!At(fallCall + 2) || list[fallCall + 2].opcode != OpCodes.Mul ||
				!At(fallCall + 3) || list[fallCall + 3].opcode != OpCodes.Sub ||
				!At(fallCall + 4) || list[fallCall + 4].opcode != OpCodes.Callvirt ||
				!Equals(list[fallCall + 4].operand, Setter))
			{
				Fail("food fall-rate expression did not match the vanilla shape", __originalMethod);
				return list;
			}

			// Frozen checks: each is (ldarg.0; callvirt get_IsFrozen) followed by a branch on the
			// loaded bool. The first branches true past the deduction, the second branches false
			// past the Malnutrition adjustment.
			if (!At(frozenA - 1) || list[frozenA - 1].opcode != OpCodes.Ldarg_0 ||
				!At(frozenA + 1) || !IsBrtrue(list[frozenA + 1].opcode) ||
				!At(frozenB - 1) || list[frozenB - 1].opcode != OpCodes.Ldarg_0 ||
				!At(frozenB + 1) || !IsBrfalse(list[frozenB + 1].opcode))
			{
				Fail("IsFrozen anchor did not match the vanilla shape", __originalMethod);
				return list;
			}

			// Starving checks: each is (ldarg.0; call get_Starving) followed by brtrue / brfalse.
			if (!At(starvingA - 1) || list[starvingA - 1].opcode != OpCodes.Ldarg_0 ||
				!At(starvingA + 1) || !IsBrtrue(list[starvingA + 1].opcode) ||
				!At(starvingB - 1) || list[starvingB - 1].opcode != OpCodes.Ldarg_0 ||
				!At(starvingB + 1) || !IsBrfalse(list[starvingB + 1].opcode))
			{
				Fail("Starving anchor did not match the vanilla shape", __originalMethod);
				return list;
			}

			// Tier B preflight: hoist MaxLevel and inline the category thresholds. If any member
			// fails to resolve, stay on Tier A rather than refusing the option. Tier B also refuses
			// to run when an external patch touches the category, max level or frozen getter: the
			// inline block bypasses those getters, and skipping a foreign prefix/postfix would
			// silently drop its behavior. Tier A still calls the real getter in that case.
			var tierBAvailable = MaxLevelGetter != null && CurLevelGetter != null &&
				ThreshUrgentlyGetter != null && ThreshHungryGetter != null && CategoryGetter != null &&
				CategoryGetter.GetMethodBody() != null;

			var tierBConflicts = new List<string>(4);
			if (tierBAvailable)
			{
				CollectForeignHoistTargetConflicts(tierBConflicts);
				if (tierBConflicts.Count != 0)
				{
					YaOptMod.Warning("Food need local hoist: external patch conflicts detected, Tier B " +
						"stays off to avoid bypassing them and Tier A installs instead. Conflicts: " +
						string.Join("; ", tierBConflicts));
				}
			}
			else
			{
				YaOptMod.Warning("Food need local hoist: Tier B members could not be resolved (" +
					DescribeMissingTierBMembers() + "); Tier A installs instead.");
			}

			var tierB = tierBAvailable && tierBConflicts.Count == 0;

			if (generator == null)
			{
				Fail("no ILGenerator was supplied for the food local hoist", __originalMethod);
				return list;
			}

			var frozenLocal = generator.DeclareLocal(typeof(bool));
			var categoryLocal = generator.DeclareLocal(typeof(HungerCategory));
			LocalBuilder maxLevelLocal = null;
			if (tierB)
				maxLevelLocal = generator.DeclareLocal(typeof(float));

			var result = new List<CodeInstruction>(list.Count + 12);

			// Entry hoist: capture the frozen result once (and, on Tier B, MaxLevel once).
			if (tierB)
			{
				result.Add(new CodeInstruction(OpCodes.Ldarg_0));
				result.Add(new CodeInstruction(OpCodes.Callvirt, MaxLevelGetter));
				result.Add(new CodeInstruction(OpCodes.Stloc, maxLevelLocal));
			}

			result.Add(new CodeInstruction(OpCodes.Ldarg_0));
			result.Add(new CodeInstruction(OpCodes.Callvirt, FrozenGetter));
			result.Add(new CodeInstruction(OpCodes.Stloc, frozenLocal));

			var categoryEmitted = false;
			var skippedLoads = new[]
			{
				frozenA - 1, frozenB - 1, starvingA - 1, starvingB - 1
			};

			for (var i = 0; i < list.Count; i++)
			{
				if (Array.IndexOf(skippedLoads, i) >= 0)
					continue;

				if (i == frozenA || i == frozenB)
				{
					AddFrozenReplacement(result, list[i - 1], list[i], frozenLocal.LocalIndex);
					continue;
				}

				if (i == starvingA)
				{
					if (!categoryEmitted)
					{
						AddCategoryBlock(result, list[starvingA - 1], tierB, generator, categoryLocal,
							maxLevelLocal);
						categoryEmitted = true;
					}

					// The anchor load's branch label already moved onto the category block's
					// first instruction; do not transfer it again here.
					AddStarvingReplacement(result, null, list[starvingA], categoryLocal.LocalIndex);
					continue;
				}

				if (i == starvingB)
				{
					AddStarvingReplacement(result, list[starvingB - 1], list[starvingB],
						categoryLocal.LocalIndex);
					continue;
				}

				result.Add(list[i]);
			}

			YaOptMod.Debug("Food need local hoist: " + (tierB ? "Tier B" : "Tier A") +
				" category and frozen reads are reused through locals in " + __originalMethod.Name + ".");
			ReportSkip(string.Empty);
			return result;
		}

		/// <summary>
		/// Replaces the <c>ldarg.0; callvirt get_IsFrozen</c> pair with a load of the frozen local.
		/// The branch target label and any exception block travel from the two anchor instructions
		/// onto the replacement.
		/// </summary>
		private static void AddFrozenReplacement(List<CodeInstruction> result, CodeInstruction anchorLoad,
			CodeInstruction anchorCall, int localIndex)
		{
			var replacement = new CodeInstruction(OpCodes.Ldloc, localIndex);
			Transfer(anchorLoad, replacement);
			Transfer(anchorCall, replacement);
			result.Add(replacement);
		}

		/// <summary>
		/// Replaces the <c>ldarg.0; call get_Starving</c> pair with a comparison against the
		/// post-deduction category local. When <paramref name="anchorLoad"/> is supplied its
		/// branch-target label and exception block travel onto the replacement; for the first
		/// starving check that label already lives on the category block's first instruction, so
		/// the load is passed null there to avoid duplicating it.
		/// </summary>
		private static void AddStarvingReplacement(List<CodeInstruction> result, CodeInstruction anchorLoad,
			CodeInstruction anchorCall, int categoryLocalIndex)
		{
			var replacement = new CodeInstruction(OpCodes.Ldloc, categoryLocalIndex);
			if (anchorLoad != null)
				Transfer(anchorLoad, replacement);
			Transfer(anchorCall, replacement);
			result.Add(replacement);
			result.Add(new CodeInstruction(OpCodes.Ldc_I4_3));
			result.Add(new CodeInstruction(OpCodes.Ceq));
		}

		/// <summary>
		/// Emits the post-deduction category computation. Tier A calls the real <c>CurCategory</c>
		/// getter once; Tier B inlines the vanilla thresholds against <c>CurLevel / maxLevel</c>,
		/// mirroring the CurCategory getter's early-exit comparisons exactly.
		/// </summary>
		private static void AddCategoryBlock(List<CodeInstruction> result, CodeInstruction branchTarget,
			bool tierB, ILGenerator generator, LocalBuilder categoryLocal, LocalBuilder maxLevelLocal)
		{
			if (!tierB)
			{
				var loadSelf = new CodeInstruction(OpCodes.Ldarg_0);
				Transfer(branchTarget, loadSelf);
				result.Add(loadSelf);
				result.Add(new CodeInstruction(OpCodes.Call, CategoryGetter));
				result.Add(new CodeInstruction(OpCodes.Stloc, categoryLocal));
				return;
			}

			var notZero = generator.DefineLabel();
			var notUrgent = generator.DefineLabel();
			var notHungry = generator.DefineLabel();
			var done = generator.DefineLabel();

			// percentage = CurLevel / maxLevelLocal
			var first = new CodeInstruction(OpCodes.Ldarg_0);
			Transfer(branchTarget, first);
			result.Add(first);
			result.Add(new CodeInstruction(OpCodes.Callvirt, CurLevelGetter));
			result.Add(new CodeInstruction(OpCodes.Ldloc, maxLevelLocal));
			result.Add(new CodeInstruction(OpCodes.Div));
			result.Add(new CodeInstruction(OpCodes.Ldc_R4, 0f));
			result.Add(new CodeInstruction(OpCodes.Bgt_Un, notZero));

			// HungerCategory.Starving (3)
			result.Add(new CodeInstruction(OpCodes.Ldc_I4_3));
			result.Add(new CodeInstruction(OpCodes.Stloc, categoryLocal));
			result.Add(new CodeInstruction(OpCodes.Br, done));

			var urgentLabel = new CodeInstruction(OpCodes.Ldarg_0);
			urgentLabel.labels.Add(notZero);
			result.Add(urgentLabel);
			result.Add(new CodeInstruction(OpCodes.Callvirt, CurLevelGetter));
			result.Add(new CodeInstruction(OpCodes.Ldloc, maxLevelLocal));
			result.Add(new CodeInstruction(OpCodes.Div));
			result.Add(new CodeInstruction(OpCodes.Ldarg_0));
			result.Add(new CodeInstruction(OpCodes.Call, ThreshUrgentlyGetter));
			result.Add(new CodeInstruction(OpCodes.Bge_Un, notUrgent));

			// HungerCategory.UrgentlyHungry (2)
			result.Add(new CodeInstruction(OpCodes.Ldc_I4_2));
			result.Add(new CodeInstruction(OpCodes.Stloc, categoryLocal));
			result.Add(new CodeInstruction(OpCodes.Br, done));

			var hungryLabel = new CodeInstruction(OpCodes.Ldarg_0);
			hungryLabel.labels.Add(notUrgent);
			result.Add(hungryLabel);
			result.Add(new CodeInstruction(OpCodes.Callvirt, CurLevelGetter));
			result.Add(new CodeInstruction(OpCodes.Ldloc, maxLevelLocal));
			result.Add(new CodeInstruction(OpCodes.Div));
			result.Add(new CodeInstruction(OpCodes.Ldarg_0));
			result.Add(new CodeInstruction(OpCodes.Call, ThreshHungryGetter));
			result.Add(new CodeInstruction(OpCodes.Bge_Un, notHungry));

			// HungerCategory.Hungry (1)
			result.Add(new CodeInstruction(OpCodes.Ldc_I4_1));
			result.Add(new CodeInstruction(OpCodes.Stloc, categoryLocal));
			result.Add(new CodeInstruction(OpCodes.Br, done));

			// HungerCategory.Fed (0)
			var fedLabel = new CodeInstruction(OpCodes.Ldc_I4_0);
			fedLabel.labels.Add(notHungry);
			result.Add(fedLabel);
			result.Add(new CodeInstruction(OpCodes.Stloc, categoryLocal));

			var doneLabel = new CodeInstruction(OpCodes.Nop);
			doneLabel.labels.Add(done);
			result.Add(doneLabel);
		}

		private static void Transfer(CodeInstruction source, CodeInstruction target)
		{
			target.labels.AddRange(source.labels);
			target.blocks.AddRange(source.blocks);
		}

		private static bool Is150Float(CodeInstruction instruction)
		{
			return instruction.opcode == OpCodes.Ldc_R4 &&
				instruction.operand is float value && value == 150f;
		}

		private static bool IsBrtrue(OpCode opcode)
		{
			return opcode == OpCodes.Brtrue_S || opcode == OpCodes.Brtrue;
		}

		private static bool IsBrfalse(OpCode opcode)
		{
			return opcode == OpCodes.Brfalse_S || opcode == OpCodes.Brfalse;
		}

		private static void Fail(string stage, MethodBase originalMethod)
		{
			YaOptMod.Warning("Food need local hoist: " + stage + " in " + originalMethod +
				"; leaving the method unchanged.");
			ReportSkipped();
		}

		/// <summary>
		/// Appends every foreign Harmony patch that touches one of the getters Tier B inline-bypasses:
		/// the food category, max level or frozen getter. Our own probe prefixes are owned by our
		/// harmony ID and are excluded by <see cref="PatchConflictGuard.CollectForeignConflicts"/>.
		/// </summary>
		private static void CollectForeignHoistTargetConflicts(List<string> results)
		{
			CollectForeignHoistTargetConflicts(CategoryGetter, results);
			CollectForeignHoistTargetConflicts(MaxLevelGetter, results);
			CollectForeignHoistTargetConflicts(FrozenGetter, results);
		}

		private static void CollectForeignHoistTargetConflicts(MethodBase target, List<string> results)
		{
			if (target == null)
				return;
			PatchConflictGuard.CollectForeignConflicts(target, includeAll: true, results,
				IsKnownCompatibleHoistTargetPatch);
		}

		/// <summary>
		/// A few patches still behave identically when the getter is read once at interval entry:
		/// VEF's FoodCapacity postfix only scales MaxLevel from pawn data, GPP's PreFood/PostFood
		/// cache MaxLevel for the current tick, and GPP's FrozenTranspiler only swaps the suspended
		/// check inside Need.IsFrozen for an equivalent cached check. The entry call still goes
		/// through the patched getters, so these do not need to force the vanilla fallback.
		/// </summary>
		private static bool IsKnownCompatibleHoistTargetPatch(MethodBase target, Patch patch)
		{
			if (patch == null || patch.PatchMethod == null)
				return false;

			if (ReferenceEquals(target, MaxLevelGetter))
			{
				return IsPatchMethod(patch, "OskarPotocki.VEF",
						"VEF.Genes.VanillaExpandedFramework_Patch_FoodCapacity", "Postfix") ||
					IsPatchMethod(patch, "wowgag.guiperformancepatch",
						"GUIPerformancePatch.GppStatCallers", "PreFood") ||
					IsPatchMethod(patch, "wowgag.guiperformancepatch",
						"GUIPerformancePatch.GppStatCallers", "PostFood");
			}

			if (ReferenceEquals(target, FrozenGetter))
			{
				return IsPatchMethod(patch, "wowgag.guiperformancepatch",
					"GUIPerformancePatch.GppWorldSuspend17", "FrozenTranspiler");
			}

			return false;
		}

		private static bool IsPatchMethod(Patch patch, string owner, string typeFullName,
			string methodName)
		{
			if (patch == null || patch.owner != owner || patch.PatchMethod == null)
				return false;

			var declaringType = patch.PatchMethod.DeclaringType;
			return declaringType != null && declaringType.FullName == typeFullName &&
				patch.PatchMethod.Name == methodName;
		}

		private static string DescribeMissingTierBMembers()
		{
			var missing = new List<string>(5);
			if (MaxLevelGetter == null)
				missing.Add("Need_Food.MaxLevel");
			if (CurLevelGetter == null)
				missing.Add("Need.CurLevel");
			if (ThreshUrgentlyGetter == null)
				missing.Add("Need_Food.PercentageThreshUrgentlyHungry");
			if (ThreshHungryGetter == null)
				missing.Add("Need_Food.PercentageThreshHungry");
			if (CategoryGetter == null)
				missing.Add("Need_Food.CurCategory");
			else if (CategoryGetter.GetMethodBody() == null)
				missing.Add("Need_Food.CurCategory method body");
			return missing.Count == 0 ? "unknown member" : string.Join(", ", missing);
		}
	}
}
