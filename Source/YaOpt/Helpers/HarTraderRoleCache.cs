using System;
using System.Collections.Generic;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Remembers Humanoid Alien Races' "is this pawn kind an alien slave kind" answer per race and
	/// <see cref="PawnKindDef"/> pair.
	/// </summary>
	/// <remarks>
	/// HAR's infix rescans <c>DefDatabase&lt;RaceSettings&gt;.AllDefs</c> and builds a
	/// <c>Predicate&lt;PawnKindEntry&gt;</c> closure on every call, yet the answer only reads
	/// <see cref="Pawn.def"/> and <see cref="Pawn.kindDef"/>. <see cref="Pawn.ThreatDisabled"/> is the
	/// hot caller: every target search asks it once per candidate, so during a raid the same handful of
	/// answers is rescanned millions of times.
	///
	/// The stored value is whatever HAR's own code returned, so a change to its membership test is
	/// picked up on the first lookup of a new pair instead of being reimplemented here. Keys hold
	/// <see cref="Def"/> references only, which keeps the table free of pawn lifetimes.
	/// </remarks>
	/// <seealso cref="Patches.Compatibility.HumanoidAlienRaces.AlienRace_HarmonyPatches_GetTraderCaravanRoleInfix"/>
	/// <seealso cref="YaOpt.YaOptSettings.OptHARThreatRoleCache"/>
	internal static class HarTraderRoleCache
	{
		/// <summary>
		/// Race and kind identity. Both are constant for a pawn except across
		/// <c>Pawn.ChangeKind</c>, which changes the kind half of the key.
		/// </summary>
		private readonly struct Key : IEquatable<Key>
		{
			private readonly ThingDef _def;

			private readonly PawnKindDef _kind;

			public Key(ThingDef def, PawnKindDef kind)
			{
				_def = def;
				_kind = kind;
			}

			public bool Equals(Key other)
			{
				return ReferenceEquals(_def, other._def) && ReferenceEquals(_kind, other._kind);
			}

			public override bool Equals(object obj)
			{
				return obj is Key other && Equals(other);
			}

			public override int GetHashCode()
			{
				unchecked
				{
					var defHash = _def != null ? _def.shortHash : 0;
					var kindHash = _kind != null ? _kind.shortHash : 0;
					return (defHash * 397) ^ kindHash;
				}
			}
		}

		/// <summary>
		/// Upper bound for the table. Real saves need one entry per race and kind on the map, so this
		/// only fills up if something unexpected starts varying the key.
		/// </summary>
		private const int MaxEntries = 512;

		private static readonly Dictionary<Key, bool> _cache = new Dictionary<Key, bool>();

		/// <summary>
		/// Looks up a previously computed answer.
		/// </summary>
		/// <param name="pawn">Pawn HAR is asking about.</param>
		/// <param name="result">Cached answer when this returns true.</param>
		/// <returns>True when the answer is known and the original method can be skipped.</returns>
		internal static bool TryGet(Pawn pawn, out bool result)
		{
			result = false;
			if (pawn?.def == null || pawn.kindDef == null || !YaOptGlobal.IsInMainThread)
				return false;

			return _cache.TryGetValue(new Key(pawn.def, pawn.kindDef), out result);
		}

		/// <summary>
		/// Stores the answer HAR's own code produced.
		/// </summary>
		internal static void Remember(Pawn pawn, bool result)
		{
			if (pawn?.def == null || pawn.kindDef == null || !YaOptGlobal.IsInMainThread)
				return;

			if (_cache.Count >= MaxEntries)
				return;

			_cache[new Key(pawn.def, pawn.kindDef)] = result;
		}

		/// <summary>
		/// Drops every entry. Defs survive a load, but the table is cheap to rebuild and a dev-mode
		/// def hot reload replaces the identities it is keyed on.
		/// </summary>
		internal static void Clear()
		{
			_cache.Clear();
		}
	}
}
