using RimWorld;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Precomputed answer to "does this stat use the temporary stat cache, with which window, and
	/// behind which gate".
	/// </summary>
	/// <remarks>
	/// <para>
	/// Every part of that answer is a per-<see cref="StatDef"/> fact, but the prefix used to decide
	/// it per call: a settings read, several <see cref="StatDefOf"/> reference comparisons, the
	/// work-speed classifier and <see cref="EnsureCacheable"/>. All of it is resolved once per patch
	/// pass into a <c>ushort[]</c> indexed by <see cref="Def.index"/>, so the hot path reads one
	/// array element and the cold path (the stats vanilla calls with an explicit interval) keeps the
	/// name comparisons it needs.
	/// </para>
	/// <para>
	/// Entry layout: bits 0-7 are the window in ticks, where zero means "not cached at all"; bits 8-15
	/// are the gate the caller has to pass. One packed entry rather than two arrays, because the
	/// prefix already pays the bounds check for the interval and would pay a second one for a
	/// parallel gate array.
	/// </para>
	/// <para>
	/// A stat whose only hot reader is one patchable call site keeps its window in that call site's
	/// transpiler instead and does not belong here: an interval baked into the caller costs nothing
	/// on any other path, while an entry in this table caches the stat for every caller in the game.
	/// The table exists for the stats whose readers are too many and too scattered to rewrite one by
	/// one, and for the ones vanilla already passes its own interval to.
	/// </para>
	/// <para>
	/// <see cref="Rebuild"/> runs from the patch pass, which is the point where the options are
	/// settled, and <see cref="Clear"/> drops the array on game load and on a defs reload, where a
	/// different mod set can renumber every def. A missing or short array is safe: the prefix falls
	/// back to "no interval", which is vanilla behaviour.
	/// </para>
	/// </remarks>
	/// <seealso cref="Patches.RimWorld_StatWorker_GetValue_IntervalCache"/>
	internal static class StatIntervalTable
	{
		/// <summary>The stat may only be cached for a <see cref="Pawn"/> that is spawned.</summary>
		internal const byte GateSpawnedPawn = 1;

		/// <summary>
		/// The stat may be cached for any thing and needs no spawn state. Used by the apparel stats,
		/// whose request carries the item rather than the wearer.
		/// </summary>
		internal const byte GateAnyThing = 2;

		/// <summary>
		/// One second window for the work-speed stats. They change only with skills, capacities,
		/// traits, genes, gear, ideology state and ground glow, and every consumer of them is a
		/// per-tick work increment, so a change can take up to one second to affect the work rate.
		/// </summary>
		/// <remarks>
		/// The window is not longer than this because <c>StatPart_Glow</c> rides on
		/// <see cref="StatDefOf.WorkSpeedGlobal"/>: walking into shade or turning a lamp on is a
		/// step change, and one second is short enough that the work-rate readout and the applied
		/// rate never visibly disagree. Note that this freezes the glow factor for the window rather
		/// than only delaying the display: the leaf work stats pick the global factor up through
		/// <c>statFactors</c>, inside <c>GetValueUnfinalized</c>, so caching only the accumulator
		/// would not keep the light live.
		/// </remarks>
		private const int WorkSpeedInterval = 60;

		/// <summary>
		/// ImmunityGainSpeed depends on food, rest, bed, resting and age; one second of staleness
		/// keeps the health-interval scan cheap without noticeably delaying immunity gain.
		/// </summary>
		private const int ImmunityInterval = 60;

		/// <summary>
		/// GlobalLearningFactor only changes with genes, hediffs, traits, apparel, equipment or ideo
		/// state, and the colonist bar reads mental-break thresholds every frame while both stats
		/// change rarely, so two seconds of staleness is invisible in that UI.
		/// </summary>
		private const int LearningInterval = 120;
		private const int MentalBreakInterval = 120;

		/// <summary>
		/// MaxNutrition, EnergyShieldEnergyMax and EnergyShieldRechargeRate. Read on a schedule a player can
		/// only perceive through a bar or a downed state, and all three move only with race, genes,
		/// traits, hediffs, or the apparel carrying them. The two shield stats are what makes the window
		/// pay: CompShield.CompTick reads the recharge rate and the energy cap once per active shield per
		/// tick, and neither is cacheable in vanilla.
		/// </summary>
		/// <remarks>
		/// PainShockThreshold belongs to this family but not to this table: it has a single reader, so
		/// <see cref="Patches.Verse_Pawn_HealthTracker_InPainShock"/> supplies its window at that call
		/// site instead and no other caller is affected.
		/// </remarks>
		private const int PawnStatInterval = 120;

		/// <summary>
		/// One entry per <see cref="StatDef"/>, indexed by <see cref="Def.index"/>. Null until the
		/// first patch pass, and null again after <see cref="Clear"/>.
		/// </summary>
		private static ushort[] _entries;

		static StatIntervalTable()
		{
			UpdateCallbackHelper.RegisterClearCacheCallback(ClearAndRebuild);
		}

		/// <summary>
		/// The packed table, or null when nothing is cached. Read by the prefix on every stat read,
		/// so it stays a field read and never a property that could do work.
		/// </summary>
		internal static ushort[] Entries => _entries;

		/// <summary>Drops every entry, e.g. when a game is unloaded.</summary>
		internal static void Clear()
		{
			_entries = null;
		}

		/// <summary>
		/// Clear-cache callback: drops the table and rebuilds it in the same step.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Dropping alone is not enough. <see cref="Patches.Patcher.TryPatch"/> returns without a patch
		/// pass when neither the options nor the compatibility verdict changed, so loading a save with
		/// unchanged settings never re-runs <see cref="Patches.RimWorld_StatWorker_GetValue_IntervalCache.Prepare"/>.
		/// A table left null here would stay null for the whole session: the prefix keeps returning at
		/// its own null check and every stat it was meant to serve silently loses its window while the
		/// installed patch set still reports the option as applied.
		/// </para>
		/// <para>
		/// The rebuild only reads <see cref="DefDatabase{T}.DefCount"/>, the def list and the option
		/// snapshot (<see cref="Settings.OptimizationOption.Applied"/>), none of which a game load
		/// resets, so it is correct while the outgoing game is still being torn down. It is also safe to
		/// run twice: a patch pass that does follow this callback rebuilds the table again from the
		/// current option values, so the two can never disagree.
		/// </para>
		/// </remarks>
		private static void ClearAndRebuild()
		{
			_entries = null;
			Rebuild();

			if (YaOptGlobal.Settings?.DebugLogging == true)
				YaOptMod.Debug("StatIntervalTable rebuilt after cache clear: " +
					(_entries?.Length.ToString() ?? "0") + " stat slots");
		}

		/// <summary>
		/// Recomputes the whole table from the current options and, while it is there, turns the
		/// temporary cache on for every stat it decided to serve.
		/// </summary>
		internal static void Rebuild()
		{
			var settings = YaOptGlobal.Settings;
			var count = DefDatabase<StatDef>.DefCount;
			if (settings == null || count == 0)
			{
				_entries = null;
				return;
			}

			var entries = new ushort[count];

			if (settings.OptMentalBreakThresholdStatCache.Applied)
				Set(entries, StatDefOf.MentalBreakThreshold, MentalBreakInterval, GateSpawnedPawn);

			if (settings.OptStatCache.Applied)
			{
				Set(entries, StatDefOf.MaxNutrition, PawnStatInterval, GateSpawnedPawn);
				Set(entries, StatDefOf.EnergyShieldEnergyMax, PawnStatInterval, GateAnyThing);
				Set(entries, StatDefOf.EnergyShieldRechargeRate, PawnStatInterval, GateAnyThing);
			}

			if (settings.OptImmunityStatCache.Applied)
				Set(entries, StatDefOf.ImmunityGainSpeed, ImmunityInterval, GateSpawnedPawn);

			if (settings.OptLearningStatCache.Applied)
				Set(entries, StatDefOf.GlobalLearningFactor, LearningInterval, GateSpawnedPawn);

			if (settings.OptWorkSpeedStatCache.Applied)
				FillWorkSpeed(entries);

			_entries = entries;
		}

		/// <summary>
		/// Adds the work-speed family: the rest of the <see cref="StatCategoryDefOf.PawnWork"/>
		/// category, the recipe-specific stats that factor in <see cref="StatDefOf.WorkSpeedGlobal"/>,
		/// and any stat a mod adds to either group.
		/// </summary>
		/// <remarks>
		/// The three vanilla names are written first and stay hard-coded so a classifier miss cannot
		/// regress them; the sweep then fills everything the classifier accepts that is still unset.
		/// </remarks>
		private static void FillWorkSpeed(ushort[] entries)
		{
			Set(entries, StatDefOf.ResearchSpeed, WorkSpeedInterval, GateSpawnedPawn);
			Set(entries, StatDefOf.PlantWorkSpeed, WorkSpeedInterval, GateSpawnedPawn);
			Set(entries, StatDefOf.WorkSpeedGlobal, WorkSpeedInterval, GateSpawnedPawn);

			var defs = DefDatabase<StatDef>.AllDefsListForReading;
			for (var i = 0; i < defs.Count; i++)
			{
				var stat = defs[i];
				if (stat.index >= entries.Length || entries[stat.index] != 0)
					continue;
				if (!WorkSpeedStatClassifier.IsWorkSpeedStat(stat))
					continue;

				Set(entries, stat, WorkSpeedInterval, GateSpawnedPawn);
			}
		}

		private static void Set(ushort[] entries, StatDef stat, int interval, byte gate)
		{
			if (stat == null)
				return;

			var index = stat.index;
			if (index >= entries.Length)
				return;

			entries[index] = (ushort)(interval | (gate << 8));

			EnsureCacheable(stat);
		}

		/// <summary>
		/// Turns on the temporary cache for a stat the table just decided to serve.
		/// </summary>
		/// <remarks>
		/// <para>
		/// <see cref="StatWorker"/> only allocates <c>temporaryStatCache</c> when <c>stat.cacheable</c>
		/// is set, so a stat without it silently ignores the interval. Vanilla marks only 16 stats
		/// cacheable and none of them are work stats, hence the runtime flip. Doing it here rather
		/// than on the first gameplay read keeps the <see cref="System.Collections.Generic.Dictionary{TKey,TValue}"/>
		/// allocations out of a tick: the XML patches cover the seven vanilla names at load time, this
		/// covers the classifier sweep and any stat a mod adds after that patch ran.
		/// </para>
		/// <para>
		/// Turning the option off does not undo this. The stat keeps its dictionary and vanilla keeps
		/// writing to it on every read — the same one-write-per-call cost the XML-gated stats already
		/// have — but nothing reads it back, because no interval is supplied any more. A defs reload
		/// restores the XML value anyway, and that reload is when a settings change takes effect.
		/// </para>
		/// </remarks>
		private static void EnsureCacheable(StatDef stat)
		{
			if (stat.immutable || stat.cacheable)
				return;

			stat.cacheable = true;

			// Passing the real immutability keeps the permanent cache intact for stats that have
			// one; they are filtered out above.
			stat.Worker.SetCacheability(stat.immutable);
		}
	}
}
