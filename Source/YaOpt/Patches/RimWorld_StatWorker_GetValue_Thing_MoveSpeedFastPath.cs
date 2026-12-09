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
	/// This overload only exists to consult <c>temporaryStatCache</c>, and the value now comes from
	/// <see cref="MoveSpeedFastPath"/> instead, so the dictionary has no reader left. MoveSpeed is
	/// therefore left <c>cacheable = false</c>: with cacheability on, the fallback calls that still reach
	/// vanilla - an unspawned pawn or a revenant - would pay a <c>ContainsKey</c>, an indexer read and an
	/// indexer write for an entry that nothing can ever read back, because no caller supplies an interval
	/// for this stat.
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
			return settings.OptMoveSpeedStatCache.Enabled;
		}

		[HarmonyPriority(Priority.First)]
		static bool Prefix(StatDef ___stat, Thing thing, bool applyPostProcess, ref float __result)
		{
			if (___stat != StatDefOf.MoveSpeed)
				return true;

			// A non-pawn thing can never reach the accumulator.
			if (!(thing is Pawn pawn))
				return true;

			if (!MoveSpeedFastPath.TryCompute(pawn, applyPostProcess, out var value))
				return true;

			__result = value;
			return false;
		}
	}
}
