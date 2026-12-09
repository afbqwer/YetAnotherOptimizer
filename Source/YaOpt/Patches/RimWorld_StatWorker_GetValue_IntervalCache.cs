using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Supplies the temporary-stat-cache interval for the stats whose vanilla call sites pass an
	/// interval that is too short (or no interval at all).
	/// </summary>
	/// <remarks>
	/// <para>
	/// These used to be separate patch classes on the same method, so every
	/// <see cref="StatWorker.GetValue"/> call paid one Harmony wrapper and one option lookup per
	/// stat. The dispatch is a single array read into <see cref="StatIntervalTable"/>, built once per
	/// patch pass.
	/// </para>
	/// <para>
	/// The options are decided at the patch pass and the table is rebuilt in <see cref="Prepare"/> at
	/// that same moment, so the per-stat answer can never disagree with the set of patches that is
	/// actually installed. Nothing on the hot path reads a live setting.
	/// </para>
	/// </remarks>
	/// <seealso cref="RimWorld_StatWorker_GetValue_MoveSpeedFastPath"/>
	/// <seealso cref="StatIntervalTable"/>
	/// <seealso cref="YaOptSettings.OptImmunityStatCache"/>
	/// <seealso cref="YaOptSettings.OptLearningStatCache"/>
	/// <seealso cref="YaOptSettings.OptMentalBreakThresholdStatCache"/>
	/// <seealso cref="YaOptSettings.OptStatCache"/>
	/// <seealso cref="YaOptSettings.OptWorkSpeedStatCache"/>
	/// <seealso cref="Xml.PatchOperationSettingGate"/>
	[HarmonyPatch(typeof(StatWorker))]
	[HarmonyPatch(nameof(StatWorker.GetValue), typeof(Thing), typeof(bool), typeof(int))]
	internal static class RimWorld_StatWorker_GetValue_IntervalCache
	{
		/// <summary>
		/// The interval vanilla itself passes for <see cref="StatDefOf.MentalBreakThreshold"/>.
		/// </summary>
		private const int VanillaMentalBreakInterval = 5;

		/// <summary>
		/// The interval vanilla itself passes for <see cref="StatDefOf.MaxNutrition"/> from
		/// <c>Need_Food.MaxLevel</c>. <c>Pawn_NeedsTracker.SetInitialLevels</c> asks for the same stat
		/// with 0, which means "recompute", and is deliberately left alone.
		/// </summary>
		private const int VanillaMaxNutritionInterval = 15;

		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;

			if (settings.OptImmunityStatCache.Enabled ||
				settings.OptLearningStatCache.Enabled ||
				settings.OptMentalBreakThresholdStatCache.Enabled ||
				settings.OptWorkSpeedStatCache.Enabled ||
				settings.OptStatCache.Enabled)
			{
				// Every per-stat decision - window, gate, cacheability - is made here instead of on the
				// hot path. The settings are settled by now, which is what makes a plain field read legal.
				StatIntervalTable.Rebuild();
				return true;
			}

			StatIntervalTable.Clear();
			return false;
		}

		/// <remarks>
		/// <para>
		/// This prefix only fills in an interval the caller left unset; it never skips the original
		/// body.
		/// </para>
		/// <para>
		/// It runs at <see cref="Priority.First"/> so the interval acts as a default: a foreign prefix
		/// that deliberately overwrites the argument still runs after it and wins. Running last would
		/// silently override another mod's choice.
		/// </para>
		/// <para>
		/// The order below is the dispatch: the hot path is "the caller passed no interval and the stat
		/// is not ours", which must cost one array read and must not touch <c>thing</c>, because it is
		/// also the path every MoveSpeed, Beauty and MarketValue read takes.
		/// </para>
		/// </remarks>
		[HarmonyPriority(Priority.First)]
		static void Prefix(StatDef ___stat, Thing thing, ref int cacheStaleAfterTicks)
		{
			if (___stat == null)
				return;

			// Vanilla passes an explicit interval at four call sites only: MentalBreaker's three
			// threshold getters use 5, Need_Food.MaxLevel uses 15. Split them off first so the hot
			// path below never pays for the comparisons that identify them.
			if (cacheStaleAfterTicks != -1)
			{
				OverrideExplicitInterval(___stat, thing, ref cacheStaleAfterTicks);
				return;
			}

			var table = StatIntervalTable.Entries;
			if (table == null)
				return;

			var index = ___stat.index;
			if (index >= table.Length)
				return;

			// One element rejects every stat this patch does not serve, including its gate: a zero
			// interval means the stat is not ours, so nothing below runs for it.
			var entry = table[index];
			var interval = entry & 0xFF;
			if (interval == 0)
				return;

			if ((entry >> 8) == StatIntervalTable.GateSpawnedPawn && !IsSpawnedPawn(thing))
				return;

			cacheStaleAfterTicks = interval;
		}

		/// <summary>
		/// Replaces the window of the two stats vanilla calls with an explicit interval, and only at
		/// vanilla's own value, so a caller that picked its own window keeps it.
		/// </summary>
		/// <remarks>
		/// This path runs for a handful of calls per second at most, so it can afford the name
		/// comparisons that the main path must not have.
		/// </remarks>
		private static void OverrideExplicitInterval(StatDef stat, Thing thing,
			ref int cacheStaleAfterTicks)
		{
			if (stat == StatDefOf.MentalBreakThreshold)
			{
				if (cacheStaleAfterTicks != VanillaMentalBreakInterval)
					return;
			}
			else if (stat == StatDefOf.MaxNutrition)
			{
				if (cacheStaleAfterTicks != VanillaMaxNutritionInterval)
					return;
			}
			else
			{
				return;
			}

			var table = StatIntervalTable.Entries;
			if (table == null)
				return;

			var index = stat.index;
			if (index >= table.Length)
				return;

			var entry = table[index];
			if (entry == 0)
				return;

			if ((entry >> 8) == StatIntervalTable.GateSpawnedPawn && !IsSpawnedPawn(thing))
				return;

			cacheStaleAfterTicks = entry & 0xFF;
		}

		private static bool IsSpawnedPawn(Thing thing)
		{
			return thing is Pawn pawn && pawn.Spawned;
		}
	}
}
