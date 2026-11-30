using System;
using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Remembers the target an attacker selected last time and hands it back while it is still valid,
	/// so the full candidate scan runs once per period instead of on every call.
	/// </summary>
	/// <remarks>
	/// Ported from WOWGAG's Performance Patch (<c>expFightTargetReuse</c> /
	/// <c>GUIPerformancePatch.GppFightTarget</c>) with two deliberate changes.
	/// <para>
	/// The validator is compared with <see cref="object.Equals(object, object)"/> instead of
	/// <c>Delegate.Method</c>. <c>Delegate.Method</c> resolves a <see cref="System.Reflection.MethodInfo"/>
	/// on every call and dominated that implementation's cost: external sampling of a 30 s window put
	/// 1.06 s inside <c>Delegate.GetMethodImpl</c> while the method body itself cost 0.02 s. Delegate
	/// equality only compares the target reference and the method pointer.
	/// </para>
	/// <para>
	/// A search that found nothing is not remembered. <see cref="AttackTargetFinder.BestAttackTarget"/>
	/// rejects candidates on distance before the line-of-sight pass, so an empty result costs a fraction
	/// of a microsecond; remembering it would buy nothing and would delay a turret's reaction to a new
	/// enemy by up to one period.
	/// </para>
	/// </remarks>
	internal static class FightTargetReuse
	{
		private struct Entry
		{
			public int Tick;
			public IAttackTarget Target;
			public Delegate Validator;
			public TargetScanFlags Flags;
			public float MinDist;
			public float MaxDist;
			public float MaxTravelRadiusFromLocus;
			public IntVec3 Locus;
			public bool CanBashDoors;
			public bool CanBashFences;
			public bool CanTakeCloser;
			public bool OnlyRanged;
		}

		private const int PruneThreshold = 512;

		private static readonly Dictionary<Thing, Entry> _entries = new Dictionary<Thing, Entry>(256);

		private static readonly List<Thing> _pruneScratch = new List<Thing>(64);

		/// <summary>
		/// Effective reuse period in ticks. The configured value counts at 1x speed, as every other
		/// interval in this mod does, so the reuse window stays the same length in real time.
		/// </summary>
		private static int Period
		{
			get
			{
				var ticks = YaOptGlobal.Settings?.FightTargetReuseTicks ?? 60;
				if (ticks < 1)
					ticks = 1;

				var tickManager = Find.TickManager;
				if (tickManager == null)
					return ticks;

				// TickRateMultiplier is 1, 2 or 3 for the normal speeds and larger under dev speed
				// control; the cap keeps a debug speed from turning the period into minutes.
				return ticks * Mathf.Clamp(Mathf.RoundToInt(tickManager.TickRateMultiplier), 1, 6);
			}
		}

		/// <summary>
		/// Returns the remembered target when the same searcher made the same request recently and the
		/// target is still usable. Returns false when the caller has to run the original search.
		/// </summary>
		internal static bool TryReuse(IAttackTargetSearcher searcher, TargetScanFlags flags,
			Predicate<Thing> validator, float minDist, float maxDist, IntVec3 locus,
			float maxTravelRadiusFromLocus, bool canBashDoors, bool canTakeCloser, bool canBashFences,
			bool onlyRanged, out IAttackTarget result)
		{
			result = null;
			if (searcher == null)
				return false;

			var searcherThing = searcher.Thing;
			if (searcherThing == null || !_entries.TryGetValue(searcherThing, out var entry))
				return false;

			// A null result is never stored, so an entry always holds a found target.
			if (entry.Target == null)
				return false;

			if (entry.Flags != flags ||
				entry.MinDist != minDist ||
				entry.MaxDist != maxDist ||
				entry.Locus != locus ||
				entry.MaxTravelRadiusFromLocus != maxTravelRadiusFromLocus ||
				entry.CanBashDoors != canBashDoors ||
				entry.CanBashFences != canBashFences ||
				entry.CanTakeCloser != canTakeCloser ||
				entry.OnlyRanged != onlyRanged)
				return false;

			if (!object.Equals(entry.Validator, validator))
				return false;

			var tickManager = Find.TickManager;
			if (tickManager == null || tickManager.TicksGame - entry.Tick >= Period)
				return false;

			if (!IsStillUsable(entry.Target, searcher, searcherThing, maxDist))
			{
				_entries.Remove(searcherThing);
				return false;
			}

			result = entry.Target;
			return true;
		}

		/// <summary>
		/// Records the result of a real search. A null result drops the entry instead of storing it.
		/// </summary>
		internal static void Remember(IAttackTargetSearcher searcher, TargetScanFlags flags,
			Predicate<Thing> validator, float minDist, float maxDist, IntVec3 locus,
			float maxTravelRadiusFromLocus, bool canBashDoors, bool canTakeCloser, bool canBashFences,
			bool onlyRanged, IAttackTarget result)
		{
			if (searcher == null)
				return;

			var searcherThing = searcher.Thing;
			if (searcherThing == null)
				return;

			var tickManager = Find.TickManager;
			if (tickManager == null)
				return;

			if (result == null)
			{
				_entries.Remove(searcherThing);
				return;
			}

			if (_entries.Count >= PruneThreshold && !_entries.ContainsKey(searcherThing))
				Prune();

			_entries[searcherThing] = new Entry
			{
				Tick = tickManager.TicksGame,
				Target = result,
				Validator = validator,
				Flags = flags,
				MinDist = minDist,
				MaxDist = maxDist,
				MaxTravelRadiusFromLocus = maxTravelRadiusFromLocus,
				Locus = locus,
				CanBashDoors = canBashDoors,
				CanBashFences = canBashFences,
				CanTakeCloser = canTakeCloser,
				OnlyRanged = onlyRanged
			};
		}

		/// <summary>
		/// Mirrors the checks vanilla applies to a candidate, minus the ones that cannot change between
		/// two ticks without despawning or killing the target.
		/// </summary>
		private static bool IsStillUsable(IAttackTarget target, IAttackTargetSearcher searcher,
			Thing searcherThing, float maxDist)
		{
			var targetThing = target.Thing;
			if (targetThing == null || targetThing.Destroyed || !targetThing.Spawned)
				return false;

			if (searcherThing.Map != targetThing.Map)
				return false;

			if (targetThing is Pawn pawn && (pawn.Dead || pawn.Downed))
				return false;

			if (!searcherThing.HostileTo(targetThing))
				return false;

			if (target.ThreatDisabled(searcher))
				return false;

			if (maxDist < 9999f && !targetThing.Position.InHorDistOf(searcherThing.Position, maxDist))
				return false;

			return true;
		}

		private static void Prune()
		{
			_pruneScratch.Clear();
			foreach (var pair in _entries)
			{
				var thing = pair.Key;
				if (thing != null && (thing.Destroyed || !thing.Spawned))
					_pruneScratch.Add(thing);
			}

			for (var i = 0; i < _pruneScratch.Count; i++)
				_entries.Remove(_pruneScratch[i]);

			// A map change can leave entries that no longer belong to anything; start over rather
			// than let the table keep growing.
			if (_entries.Count >= PruneThreshold * 2)
				_entries.Clear();

			_pruneScratch.Clear();
		}

		/// <summary>
		/// Drops every entry. Called when a game is loaded.
		/// </summary>
		internal static void Reset()
		{
			_entries.Clear();
			_pruneScratch.Clear();
		}
	}
}
