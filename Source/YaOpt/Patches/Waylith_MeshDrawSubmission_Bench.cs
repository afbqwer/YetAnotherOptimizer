using HarmonyLib;
using Waylith.Rendering;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Runs <see cref="MapRenderMicroBench"/> right after the map frame's command snapshot is
	/// built, which is the only point where the benchmark can see the exact array, property
	/// arena and factory a real frame uses.
	/// </summary>
	/// <remarks>
	/// Gated by the map-render profiler switch: the benchmark measures instrumented code paths,
	/// so it is only meaningful while those patches are installed. It runs a fixed number of
	/// times and then unhooks itself from the hot path.
	/// </remarks>
	/// <seealso cref="MapRenderMicroBench"/>
	[ManualPatch]
	internal static class Waylith_MeshDrawSubmission_Bench
	{
		static void Patch(Harmony harmony)
		{
			if (!YaOptGlobal.Settings.OptMapRenderProfiling.Enabled)
				return;

			var submissionType = AccessTools.TypeByName("Waylith.Rendering.MeshDrawSubmission");
			var capture = submissionType == null
				? null
				: AccessTools.Method(submissionType, "CaptureSnapshot");
			if (capture == null)
			{
				YaOptMod.Warning(
					"Map render micro-benchmark could not resolve MeshDrawSubmission.CaptureSnapshot; skipped.");
				return;
			}

			harmony.Patch(capture,
				postfix: new HarmonyMethod(typeof(Waylith_MeshDrawSubmission_Bench),
					nameof(CapturePostfix)));
		}

		/// <summary>
		/// The snapshot is a readonly struct, so the result has to be taken by reference. Nothing
		/// is written back: the benchmark only reads the array and the arena.
		/// </summary>
		private static void CapturePostfix(ref MeshDrawSubmissionSnapshot __result)
		{
			if (!MapRenderMicroBench.Enabled || !MapRenderProfiler.InMapCapture)
				return;
			MapRenderMicroBench.Tick(__result, MeshDrawSubmission.DrawItemMaker);
		}
	}
}
