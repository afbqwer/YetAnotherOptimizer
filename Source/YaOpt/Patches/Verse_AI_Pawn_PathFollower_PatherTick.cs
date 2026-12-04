using HarmonyLib;
using Verse.AI;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Skips <see cref="Pawn_PathFollower.PatherTick"/> for pawns that are lying down and not
	/// moving.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The skipped body is the two collision sweeps, the cached next-cell flag and the
	/// <c>lastBlocker</c> clear; see <see cref="LyingPatherSkip"/> for why none of them can be
	/// observed for a pawn in a laying posture. Path progress and arrival are unaffected because
	/// both require <c>Moving</c> or a live path, which the guard already excludes.
	/// </para>
	/// <para>
	/// Registered at <see cref="Priority.Low"/> so foreign prefixes run first and the probe's root
	/// frame still wraps the skipped call.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptLyingPatherSkip"/>
	[HarmonyPatch(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.PatherTick))]
	internal static class Verse_AI_Pawn_PathFollower_PatherTick
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptLyingPatherSkip.Enabled == true;
		}

		[HarmonyPriority(Priority.Low)]
		static bool Prefix(Pawn_PathFollower __instance)
		{
			return !LyingPatherSkip.ShouldSkip(__instance);
		}
	}

	/// <summary>
	/// Skips <see cref="Pawn_PathFollower.PatherTick"/> for a standing pawn that is neither moving
	/// nor holding a path, when the own-cell collision sweep cannot report a hit.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is the standing counterpart of <see cref="Verse_AI_Pawn_PathFollower_PatherTick"/>: the
	/// lying skip covers sleepers and the downed, this one covers the far larger group of pawns that
	/// are standing at a workstation or a wander destination between moves. See
	/// <see cref="IdlePatherSkip"/> for why nothing else in the tick survives the guard.
	/// </para>
	/// <para>
	/// Kept as its own patch class rather than folded into the lying prefix so that the two options
	/// stay independently switchable and independently measurable: the lying skip drops the
	/// collision sweep unconditionally, this one keeps it whenever the gate can report a hit.
	/// Registered at <see cref="Priority.Low"/> for the same reason as the lying prefix — foreign
	/// prefixes run first and the probe's root frame still wraps the skipped call.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptIdlePatherSkip"/>
	[HarmonyPatch(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.PatherTick))]
	internal static class Verse_AI_Pawn_PathFollower_PatherTick_Idle
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptIdlePatherSkip.Enabled == true;
		}

		[HarmonyPriority(Priority.Low)]
		static bool Prefix(Pawn_PathFollower __instance)
		{
			return !IdlePatherSkip.ShouldSkip(__instance);
		}
	}
}
