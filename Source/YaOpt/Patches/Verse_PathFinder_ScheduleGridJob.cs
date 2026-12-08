using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Schedules the path-grid job in chunks sized for the number of worker threads that actually
	/// exist, instead of the number of thread indices the job system reports.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>UnityData.GetIdealBatchCount</c> divides by <c>ThreadIndexCount + 1</c>, but the runtime pool
	/// here starts <c>max(1, ProcessorCount - 1)</c> worker threads, so the chunk count is always one or
	/// two larger than the worker count. Every worker that finishes early has to pick up a second chunk,
	/// which makes one pass over the map take about two chunk times instead of one.
	/// </para>
	/// <para>
	/// Dividing by four chunks per worker instead keeps every worker on one chunk and leaves the queue
	/// short enough that a thread blocking in <c>Complete</c> can still take a piece. The value is
	/// computed from <c>UnityData.MaxJobWorkerCount</c>, which is the job system's own worker count.
	/// </para>
	/// <para>
	/// Only the call site inside <c>ScheduleGridJob</c> is rewritten. Render preparation has its own
	/// batch count and an opposite requirement, so the shared method stays untouched.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptPathGridBatch"/>
	[HarmonyPatch(typeof(PathFinder))]
	[HarmonyPatch(nameof(PathFinder.ScheduleGridJob))]
	internal static class Verse_PathFinder_ScheduleGridJob
	{
		private const int BatchesPerWorker = 4;
		private const int MinBatchesPerWorker = 2;

		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			return settings != null && settings.OptPathGridBatch.Enabled;
		}

		/// <summary>
		/// Replacement for <c>UnityData.GetIdealBatchCount</c> at this one call site. Same signature, so
		/// the scheduling stack stays balanced.
		/// </summary>
		internal static int BatchCount(int cells)
		{
			var workers = UnityData.MaxJobWorkerCount;
			if (workers <= 0)
				return UnityData.GetIdealBatchCount(cells);

			var batches = cells / (workers * BatchesPerWorker);
			var floor = workers * MinBatchesPerWorker;
			return batches < floor ? floor : batches;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var codes = new List<CodeInstruction>(instructions);
			var getIdealBatchCount = AccessTools.Method(typeof(UnityData), nameof(UnityData.GetIdealBatchCount));
			var replacement = AccessTools.Method(typeof(Verse_PathFinder_ScheduleGridJob), nameof(BatchCount));

			var matches = 0;
			var matchIndex = -1;
			for (var i = 0; i < codes.Count; i++)
			{
				if (codes[i].opcode == OpCodes.Call && codes[i].operand is MethodInfo method &&
					method == getIdealBatchCount)
				{
					matches++;
					matchIndex = i;
				}
			}

			if (matches != 1 || replacement == null)
			{
				YaOptMod.Warning("Path-grid batch patch expected one GetIdealBatchCount call in " +
					"PathFinder.ScheduleGridJob but found " + matches +
					"; leaving vanilla scheduling unchanged.");
				return codes;
			}

			// Rewriting the operand in place keeps the instruction's labels and exception blocks, and
			// the int argument already on the stack is the value both methods take.
			codes[matchIndex].operand = replacement;
			return codes;
		}
	}
}
