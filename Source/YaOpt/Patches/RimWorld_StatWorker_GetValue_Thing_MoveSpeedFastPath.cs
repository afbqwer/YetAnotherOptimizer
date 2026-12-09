using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Skips the temporary-cache bookkeeping in the <see cref="Thing"/> overload of
	/// <see cref="StatWorker.GetValue"/> for <see cref="StatDefOf.MoveSpeed"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This overload only exists to consult <c>temporaryStatCache</c>, and the XML patch behind
	/// <c>OptMoveSpeedStatCache</c> turns <c>cacheable</c> on so that the dictionary is created at all.
	/// Once the value comes from <see cref="MoveSpeedFastPath"/> instead, that dictionary is written
	/// on every call and never read, which is exactly the cost the option was added to remove.
	/// </para>
	/// <para>
	/// The prefix runs first so the interval cache never even adjusts the argument it now has no use
	/// for. It hands back the same value
	/// <see cref="RimWorld_StatWorker_GetValue_MoveSpeedFastPath"/> would produce, because that path
	/// is reached from here on every call anyway.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMoveSpeedStatCache"/>
	/// <seealso cref="MoveSpeedFastPath"/>
	[HarmonyPatch(typeof(StatWorker))]
	[HarmonyPatch(nameof(StatWorker.GetValue), typeof(Thing), typeof(bool), typeof(int))]
	internal static class RimWorld_StatWorker_GetValue_Thing_MoveSpeedFastPath
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			return settings != null && settings.OptMoveSpeedStatCache.Enabled;
		}

		[HarmonyPriority(Priority.First)]
		static bool Prefix(StatDef ___stat, Thing thing, bool applyPostProcess, ref float __result)
		{
			if (___stat != StatDefOf.MoveSpeed)
				return true;

			// Shape before options, for the same reason as the StatRequest overload: a non-pawn thing can
			// never reach the accumulator.
			if (!(thing is Pawn pawn))
				return true;

			var settings = YaOptGlobal.Settings;
			if (settings == null || !settings.OptMoveSpeedStatCache._applied)
				return true;

			if (!MoveSpeedFastPath.TryCompute(pawn, applyPostProcess, out var value))
				return true;

			__result = value;
			return false;
		}
	}
}
