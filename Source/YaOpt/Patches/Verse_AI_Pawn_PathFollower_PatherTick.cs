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
}
