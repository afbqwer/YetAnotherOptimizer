using HarmonyLib;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Completes the outstanding path/grid jobs by looping over the handles directly, avoiding the
	/// per-tick <c>NativeArray&lt;JobHandle&gt;(Allocator.Persistent)</c> that vanilla allocates, fills and
	/// frees every tick.
	/// </summary>
	/// <remarks>
	/// <see cref="JobHandle.CompleteAll(NativeArray{JobHandle})"/> in this runtime is just a loop of
	/// <see cref="JobHandle.Complete"/>, so completing each handle in place is exactly equivalent.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptPathJobCompletion"/>
	[HarmonyPatch(typeof(PathFinder))]
	[HarmonyPatch(nameof(PathFinder.ForceCompleteScheduledJobs))]
	internal static class Verse_PathFinder_ForceCompleteScheduledJobs
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptPathJobCompletion.Enabled;
		}

		static bool Prefix(PathFinder __instance)
		{
			// The probe owns this body, so the grid/path split is taken here rather than by a second
			// replacing prefix on the same method. Compiled only into probe builds.
#if YAOPT_AI_PROBE
			PathfinderWaitProbe.CompleteBegin();
#endif
			var pathJobs = __instance.scheduledPathJobs;
			for (var i = 0; i < pathJobs.Count; i++)
				pathJobs[i].handle.Complete();
#if YAOPT_AI_PROBE
			PathfinderWaitProbe.CompletePathDone();
#endif

			var gridJobs = __instance.scheduledGridJobs;
			for (var i = 0; i < gridJobs.Count; i++)
				gridJobs[i].handle.Complete();
#if YAOPT_AI_PROBE
			PathfinderWaitProbe.CompleteGridDone();
#endif

			return false;
		}
	}
}