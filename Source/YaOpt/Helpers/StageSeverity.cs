using Verse;
using YaOpt.Prepatch;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Precomputed <c>minSeverity</c> table for <see cref="HediffDef.StageAtSeverity"/>, answered with a
	/// binary search instead of a reverse linear scan.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The table is built once on the main thread after defs load and only for defs whose stage
	/// thresholds are strictly increasing. A def that fails that check keeps a null table and runs the
	/// vanilla loop, so <c>AlcoholAddiction</c> (two stages that both omit <c>minSeverity</c>) and any
	/// modded def with flat thresholds are untouched.
	/// </para>
	/// <para>
	/// No runtime write happens here: the table is never built from a read path, so the render worker
	/// that reaches <c>CurStage</c> through <c>Visible</c> never writes the injected field.
	/// </para>
	/// <para>
	/// The binary search returns the last stage whose <c>minSeverity</c> is at most the severity. That is
	/// the same stage the vanilla reverse scan returns, including the <c>0</c> fallback when the severity
	/// is below the first threshold.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptStageAtSeverityBinary"/>
	/// <seealso cref="Patches.Verse_HediffDef_StageAtSeverity"/>
	public static class StageSeverity
	{
		/// <summary>
		/// The minimum stage count worth a binary search. Reaching the table costs a call, a static flag
		/// read, a field read and a null check, which measures about six vanilla iterations (each one is a
		/// list read, a field read and a compare, so roughly a quarter of a nanosecond). Break-even is
		/// therefore just under seven stages; eight leaves a margin.
		/// </summary>
		private const int MinimumStages = 8;

		/// <summary>
		/// Injected per-<see cref="HediffDef"/> table. <see cref="Min"/> stays null when the def is not
		/// indexed (no stages, too few stages, or thresholds that are not strictly increasing).
		/// </summary>
		public struct Table
		{
			public float[] Min;
			public bool Built;
		}

		/// <summary>
		/// Builds every missing table. Called once after defs load, on the main thread.
		/// </summary>
		public static void Prewarm()
		{
			if (!PrepatcherState.StageSeverityActive)
				return;

			var defs = DefDatabase<HediffDef>.AllDefsListForReading;
			for (var i = 0; i < defs.Count; i++)
			{
				var def = defs[i];
				ref var table = ref def.StageSeverityTable();
				if (table.Built)
					continue;
				Build(def, ref table);
			}
		}

		/// <summary>
		/// Replacement body for <c>HediffDef.StageAtSeverity</c>; the caller has already returned zero for
		/// a null stage list.
		/// </summary>
		public static int Resolve(HediffDef def, float severity)
		{
			if (PrepatcherState.StageSeverityActive)
			{
				ref var table = ref def.StageSeverityTable();
				var min = table.Min;
				if (min != null)
					return UpperBound(min, severity);
			}

			return Vanilla(def, severity);
		}

		private static void Build(HediffDef def, ref Table table)
		{
			table.Built = true;

			var stages = def.stages;
			if (stages == null || stages.Count < MinimumStages)
				return;

			var min = new float[stages.Count];
			for (var i = 0; i < stages.Count; i++)
			{
				var stage = stages[i];
				// A malformed def must not crash startup; it keeps the vanilla lookup and fails only when
				// vanilla itself would fail.
				if (stage == null)
					return;
				min[i] = stage.minSeverity;
				if (i > 0 && min[i] <= min[i - 1])
					return;
			}

			table.Min = min;
		}

		private static int UpperBound(float[] min, float severity)
		{
			var last = min.Length - 1;

			// A severity inside the top stage is the one case where the vanilla reverse scan answers on
			// its first comparison, so the search would lose the whole call overhead there. One compare
			// removes that band for every table size. NaN fails the compare and keeps the search, which
			// then answers 0 like the scan.
			if (severity >= min[last])
				return last;

			var low = 0;
			var high = last;
			var result = 0;
			while (low <= high)
			{
				var mid = (low + high) >> 1;
				if (min[mid] <= severity)
				{
					result = mid;
					low = mid + 1;
				}
				else
				{
					high = mid - 1;
				}
			}

			return result;
		}

		private static int Vanilla(HediffDef def, float severity)
		{
			var stages = def.stages;
			if (stages == null)
				return 0;
			for (var i = stages.Count - 1; i >= 0; i--)
			{
				if (severity >= stages[i].minSeverity)
					return i;
			}

			return 0;
		}
	}
}
