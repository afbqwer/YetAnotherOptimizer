using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Answers <see cref="StatPart_Glow.ActiveFor"/> from a cache for the glow part that sits on
	/// <see cref="StatDefOf.MoveSpeed"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The gate is what makes the surviving per-call cost of the move speed fast path: a hediff list
	/// scan for shamblers, a sight-capacity lookup, a precept walk for dark-loving ideologies and a gene
	/// walk with a virtual <c>Active</c> call per gene. All four change only on an event, so the answer
	/// is reused for <see cref="MoveSpeedGlowGate.Interval"/> ticks and recomputed by this same vanilla
	/// method on a miss.
	/// </para>
	/// <para>
	/// Nothing else about the part is touched. <c>TransformValue</c> still multiplies by
	/// <c>factorFromGlowCurve.Evaluate(glowGrid.GroundGlowAt(Position))</c>, so walking into shade or
	/// under a lamp is still a step change on the very next cell. Only the part instance belonging to
	/// MoveSpeed is intercepted; every other stat with a glow part keeps the vanilla gate.
	/// </para>
	/// <para>
	/// The prefix writes <c>__state</c> when it deliberately misses, and the postfix records what vanilla
	/// returned. Recording in the prefix instead would refresh the expiry on every hit and turn the
	/// cache into a permanent answer.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMoveSpeedStatCache"/>
	/// <seealso cref="MoveSpeedGlowGate"/>
	[HarmonyPatch(typeof(StatPart_Glow), nameof(StatPart_Glow.ActiveFor))]
	internal static class RimWorld_StatPart_Glow_ActiveFor
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			return settings != null && settings.OptMoveSpeedStatCache.Enabled;
		}

		static bool Prefix(StatPart_Glow __instance, Thing t, ref bool __result, out bool __state)
		{
			__state = false;

			if (!(t is Pawn pawn))
				return true;

			if (!MoveSpeedGlowGate.IsOurPart(__instance))
				return true;

			// Hand back the cheapest rejection vanilla has, before this prefix spends anything on the gate:
			// a humanlikeOnly part on a non-humanlike pawn is a single field read in vanilla (`ActiveFor`),
			// while the gate here costs a settings chain plus a weak-table lookup. Animals and mechanoids
			// take this path on every MoveSpeed rebuild, so it must stay at vanilla's price.
			if (__instance.humanlikeOnly && !pawn.RaceProps.Humanlike)
				return true;

			if (!pawn.Spawned)
				return true;

			var settings = YaOptGlobal.Settings;
			if (settings == null || !settings.OptMoveSpeedStatCache._applied)
				return true;

			if (MoveSpeedGlowGate.TryGet(pawn, out __result))
				return false;

			__state = true;
			return true;
		}

		static void Postfix(Thing t, bool __result, bool __state)
		{
			if (__state && t is Pawn pawn)
				MoveSpeedGlowGate.Store(pawn, __result);
		}
	}
}
