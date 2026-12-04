using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Runs the <c>validator</c> before <c>Reachability.CanReach</c> in
	/// <c>GenClosest.ClosestThing_Global_Reachable</c>.
	/// </summary>
	/// <remarks>
	/// Vanilla validates every candidate that is inside the maximum distance and only then asks
	/// whether it can be reached, so a candidate the validator rejects still pays a region traversal.
	/// The transpiler moves the existing guard to the method head and deletes it from the tail;
	/// the reachability call, the priority getter, the tie-break and the result assignment are left
	/// untouched, and an accepting candidate is still validated exactly once. See
	/// <see cref="ClosestSearchValidatorOrder"/> for the recognised shape and the equivalence
	/// argument.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptClosestValidatorFirst"/>
	/// <seealso cref="ClosestSearchValidatorOrder"/>
	[HarmonyPatch]
	internal static class Verse_GenClosest_ClosestThing_Global_Reachable_ValidateThing
	{
		/// <summary>
		/// Resolves the compiler-generated local function by name prefix, so a compiler ordinal change
		/// does not break the patch.
		/// </summary>
		static MethodBase TargetMethod()
		{
			return ClosestSearchValidatorOrder.FindLocalFunction(
				ClosestSearchValidatorOrder.GlobalReachableValidateThingPrefix);
		}

		static bool Prepare()
		{
			if (YaOptGlobal.Settings?.OptClosestValidatorFirst.Enabled != true)
				return false;
			if (TargetMethod() == null)
			{
				YaOptMod.Warning("Closest validator order: GenClosest.ClosestThing_Global_Reachable no longer " +
					"has the expected local function; this half of the option is inactive.");
				return false;
			}
			return true;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
			ILGenerator generator, MethodBase __originalMethod)
		{
			var list = new List<CodeInstruction>(instructions);
			// The display class is argument 2 (after the Thing and the squared distance); the candidate
			// is argument 0. The method is static.
			if (!ClosestSearchValidatorOrder.TryMoveValidatorFirst(list, generator,
				displayArg: 2, thingArg: 0, out var reason))
			{
				YaOptMod.Warning("Closest validator order: " + reason + " in " + __originalMethod +
					"; leaving it unchanged.");
				return list;
			}

			YaOptMod.Debug("Closest validator order: validator moved ahead of reachability in " +
				__originalMethod.Name + ".");
			return list;
		}
	}
}
