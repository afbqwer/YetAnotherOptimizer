using System.Collections.Generic;
using RimWorld;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Caches whether a def's <c>statBases</c> list contains <see cref="RimWorld.StatDefOf.BedRestEffectiveness"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>Toils_LayDown.ApplyBedRelatedEffects</c> runs this linear scan once per sleeping pawn per
	/// tick. A def's stat list is built during def loading and never gains or loses entries during
	/// play, so the list reference is a stable cache key.
	/// </para>
	/// <para>
	/// Only the bed-rest query is cached; every other <c>StatListContains</c> call keeps the vanilla
	/// scan. Nothing is cached before a game exists, because
	/// <c>ThingDefGenerator_Buildings</c> still edits def statistics at that point. The cache is
	/// cleared on game load.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptBedStatListCache"/>
	internal static class BedStatListCache
	{
		private static readonly Dictionary<List<StatModifier>, bool> Contains =
			new Dictionary<List<StatModifier>, bool>();

		static BedStatListCache()
		{
			UpdateCallbackHelper.RegisterClearCacheCallback(Clear);
		}

		internal static void Clear()
		{
			Contains.Clear();
		}

		internal static bool TryGet(List<StatModifier> list, out bool value)
		{
			return Contains.TryGetValue(list, out value);
		}

		internal static void Store(List<StatModifier> list, bool value)
		{
			Contains[list] = value;
		}
	}
}
