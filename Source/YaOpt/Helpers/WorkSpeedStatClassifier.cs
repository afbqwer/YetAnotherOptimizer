using RimWorld;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Decides which stats are work-speed stats, so the interval cache can cover modded ones
	/// without a defName whitelist.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A stat qualifies when any of three things holds, in order of cost:
	/// </para>
	/// <list type="number">
	/// <item>it sits in <see cref="StatCategoryDefOf.PawnWork"/> — the vanilla classification,
	/// which a modded work stat normally joins;</item>
	/// <item>it multiplies by <see cref="StatDefOf.WorkSpeedGlobal"/> in <c>statFactors</c>, the
	/// shape every recipe-specific speed stat uses;</item>
	/// <item>it is <see cref="StatDefOf.ResearchSpeed"/>, which carries no category in vanilla and
	/// is therefore invisible to the first rule.</item>
	/// </list>
	/// <para>
	/// The verdict is memoised in a byte array indexed by <see cref="Def.index"/>. A
	/// <see cref="System.Collections.Generic.HashSet{T}"/> would cost a hash on every pawn stat read,
	/// which is the same order as the work this patch removes; an array index is two instructions.
	/// </para>
	/// <para>
	/// Immutable stats are excluded. <c>StatWorker</c> already caches those permanently in
	/// <c>immutableStatCache</c>, and <see cref="StatWorker.SetCacheability"/> would hand them a
	/// second, never-read dictionary.
	/// </para>
	/// <para>
	/// Custom <c>workerClass</c> stats are deliberately not excluded: a mod that adds a work stat
	/// through its own worker is exactly the case this classifier exists for. The trade is that if
	/// such a worker had a side effect in <c>GetValueUnfinalized</c>, that side effect now fires once
	/// per window instead of once per call — but a stat worker with side effects is already wrong,
	/// since vanilla calls it from render and UI paths too.
	/// </para>
	/// </remarks>
	/// <seealso cref="Patches.RimWorld_StatWorker_GetValue_IntervalCache"/>
	/// <seealso cref="YaOptSettings.OptWorkSpeedStatCache"/>
	internal static class WorkSpeedStatClassifier
	{
		private const byte Unknown = 0;
		private const byte WorkSpeed = 1;
		private const byte NotWorkSpeed = 2;

		/// <summary>
		/// One verdict per <see cref="StatDef"/>, indexed by <see cref="Def.index"/>. Null until the
		/// first query, which happens after def loading has finished.
		/// </summary>
		private static byte[] _verdicts;

		static WorkSpeedStatClassifier()
		{
			UpdateCallbackHelper.RegisterClearCacheCallback(Clear);
		}

		/// <summary>
		/// Drops every memoised verdict. Called on game load, where a different mod set can change
		/// which stats exist.
		/// </summary>
		internal static void Clear()
		{
			_verdicts = null;
		}

		/// <summary>
		/// Returns whether <paramref name="stat"/> should use the work-speed interval window.
		/// </summary>
		internal static bool IsWorkSpeedStat(StatDef stat)
		{
			var index = stat.index;
			if (index == ushort.MaxValue)
				return Classify(stat);

			var verdicts = _verdicts;
			if (verdicts == null || index >= verdicts.Length)
			{
				verdicts = Allocate(index);
				if (verdicts == null)
					return Classify(stat);
			}

			var verdict = verdicts[index];
			if (verdict != Unknown)
				return verdict == WorkSpeed;

			var result = Classify(stat);
			verdicts[index] = result ? WorkSpeed : NotWorkSpeed;
			return result;
		}

		/// <summary>
		/// Turns on the temporary cache for a stat the interval prefix is about to use.
		/// </summary>
		/// <remarks>
		/// <c>StatWorker</c> only allocates <c>temporaryStatCache</c> when <c>stat.cacheable</c> is
		/// set, so a cacheable-less stat silently ignores the interval. Vanilla marks only 16 stats
		/// cacheable and none of them are work stats, hence the runtime flip here. The XML patch
		/// covers the three vanilla names at load time; this covers everything the classifier
		/// accepts, including stats a mod adds after that patch ran.
		/// <para>
		/// Turning the option off does not undo this. The stat keeps its dictionary and vanilla keeps
		/// writing to it on every read — the same one-write-per-call cost the XML-gated stats already
		/// have — but nothing reads it back, because the interval prefix stops supplying a window.
		/// That is a few hundred nanoseconds per call until defs reload, which is cheaper than
		/// tracking every stat this class opened.
		/// </para>
		/// </remarks>
		internal static void EnsureCacheable(StatDef stat)
		{
			if (stat.cacheable)
				return;

			stat.cacheable = true;

			// Passing the real immutability keeps the permanent cache intact for stats that have
			// one; Classify already rejects those, so in practice this rebuilds the temporary
			// dictionary only.
			stat.Worker.SetCacheability(stat.immutable);
		}

		private static byte[] Allocate(int index)
		{
			var count = DefDatabase<StatDef>.DefCount;
			if (index >= count)
				return null;

			var verdicts = new byte[count];
			_verdicts = verdicts;
			return verdicts;
		}

		private static bool Classify(StatDef stat)
		{
			if (stat.immutable)
				return false;

			if (stat.category == StatCategoryDefOf.PawnWork)
				return true;

			if (FactorsInGlobalWorkSpeed(stat))
				return true;

			return stat == StatDefOf.ResearchSpeed;
		}

		private static bool FactorsInGlobalWorkSpeed(StatDef stat)
		{
			var factors = stat.statFactors;
			if (factors == null)
				return false;

			var global = StatDefOf.WorkSpeedGlobal;
			for (var i = 0; i < factors.Count; i++)
			{
				if (factors[i] == global)
					return true;
			}

			return false;
		}
	}
}
