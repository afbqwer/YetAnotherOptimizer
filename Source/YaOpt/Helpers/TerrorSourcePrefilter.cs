using System;
using System.Collections.Generic;
using RimWorld;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Answers "can this thing ever have a positive <see cref="StatDefOf.TerrorSource"/>?" from a
	/// def whitelist, so the observation chain stops calling <c>Thing.GetStatValue</c> for every
	/// rock, wall and corpse it sees.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla's stat has <c>defaultBaseValue = 0</c> and only two parts, both restricted by
	/// <c>thingDefs</c>: quality raises a sculpture, a corpse casket raises a gibbet cage, and a
	/// skullspike declares a flat 25. Everything else answers 0, but the chain still builds a
	/// <c>StatRequest</c>, walks the def's stat list and applies both parts for every observed thing.
	/// </para>
	/// <para>
	/// The whitelist is def-level, so the value is still computed by vanilla for anything on it; only
	/// things that cannot answer anything but 0 are skipped. Pawns cannot be decided from a def list,
	/// because <c>TerrorSource</c> uses the plain stat worker and a pawn's value is assembled from
	/// <c>statBases</c>, skills, capacities, life stage, apparel, traits, hediff stages, genes and
	/// precepts; they are answered from a per-pawn timer instead, see
	/// <see cref="PawnMayHaveTerror"/>. The pawn-only <c>Terror</c> stat, whose worker returns
	/// <c>Pawn.GetTerrorLevel()</c>, is a different stat and is not involved.
	/// </para>
	/// <para>
	/// Building the whitelist is only sound while nothing else can contribute an additive term. A
	/// positive <c>defaultBaseValue</c> reaches every thing, a material's <c>stuffProps</c> offsets
	/// apply to any stuffable thing, and an unknown <see cref="StatPart"/> can add whatever it likes;
	/// each case disables the optimization rather than risking a silently different stat value.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptTerrorSourcePrefilter"/>
	internal static class TerrorSourcePrefilter
	{
		/// <summary>
		/// How long a pawn's terror source answer is reused. Four times the interval at which a pawn's
		/// mood thoughts are revisited, so the answer can never be more than one thought update stale.
		/// </summary>
		internal const int PawnInterval = 600;

		private struct PawnEntry
		{
			public int Stamp;
			public bool MayHaveTerror;
		}

		private static HashSet<ThingDef> _defs;
		private static bool _built;
		private static bool _warnedInactive;

		private static Dictionary<Pawn, PawnEntry> _pawns;
		private static List<Pawn> _expired;
		private static int _prunedAt = -1;

		/// <summary>
		/// True once the whitelist was built and nothing outside it can contribute to the stat.
		/// </summary>
		internal static bool Active { get; private set; }

		/// <summary>
		/// Builds the whitelist once and returns whether the optimization may run.
		/// </summary>
		/// <remarks>
		/// Called from <c>Prepare</c> and from the prefix, so it must tolerate being reached before the
		/// def database is ready: in that case it reports false without latching, and the next call
		/// tries again.
		/// </remarks>
		internal static bool EnsureBuilt()
		{
			if (_built)
				return Active;
			if (DefDatabase<StatDef>.DefCount == 0)
				return false;

			_built = true;
			try
			{
				Active = Build();
			}
			catch (Exception ex)
			{
				Active = false;
				YaOptMod.Warning("The terror source prefilter could not be built and stays off: " + ex);
			}

			if (!Active && !_warnedInactive)
			{
				_warnedInactive = true;
				YaOptMod.Warning("The terror source prefilter stays inactive: the terror source stat is " +
					"contributed from somewhere other than the def lists this optimization understands.");
			}
			return Active;
		}

		/// <summary>
		/// True when <paramref name="def"/> is one of the defs whose terror source can be positive.
		/// </summary>
		internal static bool MayHaveTerror(ThingDef def)
		{
			return def != null && _defs != null && _defs.Contains(def);
		}

		/// <summary>
		/// True when this pawn answered a positive terror source within the last
		/// <see cref="PawnInterval"/> ticks. A pawn's own value is assembled from gear, traits, genes,
		/// hediffs and precepts, so it cannot be decided from a def list; it is simply recomputed on a
		/// timer instead.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Main thread only: the observer runs inside <c>Pawn.Tick</c>, and the dictionary and timer
		/// below are not synchronized.
		/// </para>
		/// <para>
		/// The interval is four times the rate at which a pawn's mood thoughts are revisited, so a
		/// change in terror source cannot stay unseen for longer than one thought update, and the
		/// resulting memory intensity is recomputed by vanilla whenever this answers true.
		/// </para>
		/// </remarks>
		internal static bool PawnMayHaveTerror(Pawn pawn)
		{
			var stat = StatDefOf.TerrorSource;
			if (stat == null)
				return true;

			var ticks = GenTicks.TicksGame;
			var cache = _pawns;
			if (cache == null || ticks < _prunedAt)
			{
				ResetPawnCache(ticks);
				cache = _pawns;
			}
			else if (ticks - _prunedAt >= PawnInterval)
			{
				PrunePawnCache(ticks);
				_prunedAt = ticks;
			}

			if (cache.TryGetValue(pawn, out var entry) && entry.Stamp <= ticks &&
				ticks - entry.Stamp < PawnInterval)
				return entry.MayHaveTerror;

			var mayHave = pawn.GetStatValue(StatDefOf.TerrorSource) > 0f;
			cache[pawn] = new PawnEntry { Stamp = ticks, MayHaveTerror = mayHave };
			return mayHave;
		}

		private static void ResetPawnCache(int ticks)
		{
			if (_pawns == null)
				_pawns = new Dictionary<Pawn, PawnEntry>(64);
			else
				_pawns.Clear();
			_prunedAt = ticks;
		}

		private static void PrunePawnCache(int ticks)
		{
			var cache = _pawns;
			if (cache.Count == 0)
				return;

			if (_expired == null)
				_expired = new List<Pawn>(64);
			else
				_expired.Clear();

			foreach (var pair in cache)
			{
				if (pair.Value.Stamp > ticks || ticks - pair.Value.Stamp >= PawnInterval)
					_expired.Add(pair.Key);
			}

			for (var i = 0; i < _expired.Count; i++)
				cache.Remove(_expired[i]);
			_expired.Clear();
		}

		private static bool Build()
		{
			var stat = StatDefOf.TerrorSource;
			if (stat == null)
				return false;

			// A positive default would reach every thing factor from the def lists alone.
			if (stat.defaultBaseValue > 0f)
				return false;

			var whitelist = new HashSet<ThingDef>();

			// Every part must be one whose contribution we can attribute to a def list. A part without
			// a def list applies to every thing, which would make a def whitelist meaningless.
			if (stat.parts != null)
			{
				for (var i = 0; i < stat.parts.Count; i++)
				{
					switch (stat.parts[i])
					{
						case StatPart_Quality_Offset quality:
							if (!AddRange(whitelist, quality.thingDefs))
								return false;
							break;
						case StatPart_CorpseCasket casket:
							if (!AddRange(whitelist, casket.thingDefs))
								return false;
							break;
						default:
							return false;
					}
				}
			}

			var defs = DefDatabase<ThingDef>.AllDefsListForReading;
			for (var i = 0; i < defs.Count; i++)
			{
				var def = defs[i];

				// A material's offsets reach every stuffable thing, so one hit disables the whole pass.
				var stuff = def.stuffProps;
				if (stuff != null &&
					(HasTerror(stuff.statOffsets) || HasTerror(stuff.statFactors) ||
					 HasTerrorQuality(stuff.statOffsetsQuality) || HasTerrorQuality(stuff.statFactorsQuality)))
					return false;

				// Anything that declares the stat itself keeps the vanilla path and is added, even when
				// the declared base is 0: the parts above are what turn those into a positive value.
				if (HasTerror(def.statBases))
					whitelist.Add(def);
			}

			_defs = whitelist;
			return _defs.Count > 0;
		}

		private static bool AddRange(HashSet<ThingDef> whitelist, List<ThingDef> defs)
		{
			if (defs == null)
				return false;
			for (var i = 0; i < defs.Count; i++)
			{
				if (defs[i] == null)
					return false;
				whitelist.Add(defs[i]);
			}
			return true;
		}

		private static bool HasTerror(List<StatModifier> modifiers)
		{
			if (modifiers == null)
				return false;
			for (var i = 0; i < modifiers.Count; i++)
			{
				if (modifiers[i]?.stat == StatDefOf.TerrorSource)
					return true;
			}
			return false;
		}

		private static bool HasTerrorQuality(List<StatModifierQuality> modifiers)
		{
			if (modifiers == null)
				return false;
			for (var i = 0; i < modifiers.Count; i++)
			{
				if (modifiers[i]?.stat == StatDefOf.TerrorSource)
					return true;
			}
			return false;
		}
	}
}
