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
	/// Routes the two per-tick sleep/wake judgements in <c>Toils_LayDown.LayDown</c>'s tickAction
	/// through the 10-tick <see cref="LayDownSleepGate"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Only the call operand changes: both the vanilla <c>RestUtility</c> methods and the gate helpers
	/// are static <c>bool(Pawn)</c>, so the evaluation stack, branch labels and exception blocks stay
	/// exactly where vanilla put them. The gate returns <c>false</c> off the pawn's phase tick; the
	/// surrounding <c>forceSleep</c> branches are untouched.
	/// </para>
	/// <para>
	/// Each RestUtility call must appear exactly once. A missing call, a duplicate, or a method that
	/// cannot be resolved leaves the whole body untouched and keeps vanilla behaviour, with the reason
	/// recorded on the settings row.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptLayDownSleepGate"/>
	/// <seealso cref="LayDownSleepGate"/>
	[HarmonyPatch]
	internal static class RimWorld_Toils_LayDown_LayDownSleepGate
	{
		private const string SkippedKey = "YaOpt.Setting.Option.LayDownSleepGate.Skipped";

		private static readonly MethodInfo ShouldWakeUpTarget = AccessTools.Method(
			typeof(RestUtility), nameof(RestUtility.ShouldWakeUp), new[] { typeof(Pawn) });

		private static readonly MethodInfo CanFallAsleepTarget = AccessTools.Method(
			typeof(RestUtility), nameof(RestUtility.CanFallAsleep), new[] { typeof(Pawn) });

		private static readonly MethodInfo ShouldWakeUpHelper = AccessTools.Method(
			typeof(LayDownSleepGate), nameof(LayDownSleepGate.ShouldWakeUp));

		private static readonly MethodInfo CanFallAsleepHelper = AccessTools.Method(
			typeof(LayDownSleepGate), nameof(LayDownSleepGate.CanFallAsleep));

		/// <summary>
		/// Mirrors an install refusal into the settings row, which shows an orange marker and this
		/// reason instead of appearing enabled while the vanilla body stays in place.
		/// </summary>
		private static void ReportSkip(string reason)
		{
			var option = YaOptGlobal.Settings?.OptLayDownSleepGate;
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

		/// <summary>
		/// The compiler-generated tickAction lambda of <c>Toils_LayDown.LayDown</c>: an instance,
		/// void, no-argument method on a <c>Toils_LayDown</c> nested type whose body calls both
		/// <see cref="RestUtility.ShouldWakeUp"/> and <see cref="RestUtility.CanFallAsleep"/> once each.
		/// </summary>
		static MethodBase TargetMethod()
		{
			MethodBase found = null;
			foreach (var nestedType in typeof(Toils_LayDown).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
			{
				foreach (var method in nestedType.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic |
					BindingFlags.Public | BindingFlags.DeclaredOnly))
				{
					if (method.ReturnType != typeof(void) || method.GetParameters().Length != 0)
						continue;

					var instructions = PatchProcessor.GetOriginalInstructions(method);
					if (instructions == null)
						continue;

					var hasWake = false;
					var hasFall = false;
					foreach (var instruction in instructions)
					{
						if (instruction.opcode != OpCodes.Call ||
							!(instruction.operand is MethodInfo operand))
							continue;
						if (Equals(operand, ShouldWakeUpTarget))
							hasWake = true;
						else if (Equals(operand, CanFallAsleepTarget))
							hasFall = true;
					}

					if (!hasWake || !hasFall)
						continue;
					if (found != null)
						return null;
					found = method;
				}
			}
			return found;
		}

		private static bool HasCompatibleSignature(MethodInfo original, MethodInfo replacement)
		{
			if (original == null || replacement == null || !original.IsStatic || !replacement.IsStatic)
				return false;
			if (original.ReturnType != replacement.ReturnType)
				return false;

			var originalParameters = original.GetParameters();
			var replacementParameters = replacement.GetParameters();
			if (originalParameters.Length != replacementParameters.Length)
				return false;
			for (var i = 0; i < originalParameters.Length; i++)
			{
				if (originalParameters[i].ParameterType != replacementParameters[i].ParameterType)
					return false;
			}
			return true;
		}

		static bool Prepare()
		{
			if (YaOptGlobal.Settings.OptLayDownSleepGate.Enabled != true)
			{
				ReportSkip(string.Empty);
				return false;
			}
			if (ShouldWakeUpTarget == null || CanFallAsleepTarget == null ||
				ShouldWakeUpHelper == null || CanFallAsleepHelper == null)
			{
				YaOptMod.Warning("Lay-down sleep gate: RestUtility methods or the gate helper could not be " +
					"resolved; the option is inactive.");
				ReportSkipped();
				return false;
			}
			if (!HasCompatibleSignature(ShouldWakeUpTarget, ShouldWakeUpHelper) ||
				!HasCompatibleSignature(CanFallAsleepTarget, CanFallAsleepHelper))
			{
				YaOptMod.Warning("Lay-down sleep gate: the gate helper signature does not match the " +
					"RestUtility call it replaces; the option is inactive.");
				ReportSkipped();
				return false;
			}
			if (TargetMethod() == null)
			{
				YaOptMod.Warning("Lay-down sleep gate: the Toils_LayDown.LayDown tickAction lambda could " +
					"not be located; the option is inactive.");
				ReportSkipped();
				return false;
			}
			ReportSkip(string.Empty);
			return true;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
			MethodBase __originalMethod)
		{
			var list = new List<CodeInstruction>(instructions);

			// Locate every site before mutating anything: a partial match must leave the method as it
			// was, not half-rewritten.
			var wake = -1;
			var fall = -1;
			for (var i = 0; i < list.Count; i++)
			{
				var instruction = list[i];
				if (instruction.opcode != OpCodes.Call || !(instruction.operand is MethodInfo method))
					continue;

				if (Equals(method, ShouldWakeUpTarget))
				{
					if (wake >= 0)
					{
						YaOptMod.Warning("Lay-down sleep gate: more than one RestUtility.ShouldWakeUp " +
							"call in " + __originalMethod + "; leaving it unchanged.");
						ReportSkipped();
						return list;
					}
					wake = i;
				}
				else if (Equals(method, CanFallAsleepTarget))
				{
					if (fall >= 0)
					{
						YaOptMod.Warning("Lay-down sleep gate: more than one RestUtility.CanFallAsleep " +
							"call in " + __originalMethod + "; leaving it unchanged.");
						ReportSkipped();
						return list;
					}
					fall = i;
				}
			}

			if (wake < 0 || fall < 0)
			{
				YaOptMod.Warning("Lay-down sleep gate: the RestUtility.ShouldWakeUp/CanFallAsleep calls " +
					"were not both found in " + __originalMethod + "; leaving it unchanged.");
				ReportSkipped();
				return list;
			}

			// Operand only: labels and exception blocks on the call instruction stay where vanilla
			// put them, and the replacement helper takes the same single Pawn argument.
			list[wake].operand = ShouldWakeUpHelper;
			list[fall].operand = CanFallAsleepHelper;
			ReportSkip(string.Empty);
			return list;
		}
	}
}
