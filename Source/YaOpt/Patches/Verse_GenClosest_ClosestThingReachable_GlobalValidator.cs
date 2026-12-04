using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Runs the <c>validator</c> before <c>Reachability.CanReach</c> in the global fallback of
	/// <c>GenClosest.ClosestThingReachable</c>.
	/// </summary>
	/// <remarks>
	/// This is the validator that <c>ClosestThingReachable</c> passes to <c>ClosestThing_Global</c>
	/// when the region-wise pass found nothing. Every work giver that does not allow unreachable
	/// targets reaches it, so it is the busiest of the two global searches. The transpiler moves the
	/// guard to the head and deletes it from the tail; reachability, the priority getter and the
	/// selection result keep vanilla order. See <see cref="ClosestSearchValidatorOrder"/>.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptClosestValidatorFirst"/>
	/// <seealso cref="ClosestSearchValidatorOrder"/>
	[HarmonyPatch]
	internal static class Verse_GenClosest_ClosestThingReachable_GlobalValidator
	{
		static MethodBase TargetMethod()
		{
			return ClosestSearchValidatorOrder.FindLocalFunction(
				ClosestSearchValidatorOrder.ReachableGlobalValidatorPrefix);
		}

		static bool Prepare()
		{
			if (YaOptGlobal.Settings?.OptClosestValidatorFirst.Enabled != true)
				return false;
			if (TargetMethod() == null)
			{
				YaOptMod.Warning("Closest validator order: GenClosest.ClosestThingReachable no longer " +
					"has the expected local function; this half of the option is inactive.");
				return false;
			}
			return true;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
			ILGenerator generator, MethodBase __originalMethod)
		{
			var list = new List<CodeInstruction>(instructions);
			// The local function captures its display class, so it is an instance method with argument
			// 0 as the display class and argument 1 as the candidate.
			if (!ClosestSearchValidatorOrder.TryMoveValidatorFirst(list, generator,
				displayArg: 0, thingArg: 1, out var reason))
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
