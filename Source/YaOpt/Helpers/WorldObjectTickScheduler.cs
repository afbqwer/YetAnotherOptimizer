using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld.Planet;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Walks only the world objects whose interval phase is due this tick.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>WorldObjectsHolderTick</c> copies the list and calls <c>DoTick</c> on every element, and each
	/// element then tests <c>tickDelta &gt; num || (TicksGame + UpdateRateTickOffset) % num == 0</c> for
	/// itself. With the off-map period of 15 the second term makes the phase a constant per object, so
	/// exactly 1/15 of the list is due on any tick and the other 14/15 run no code past the comp phase -
	/// which is provably empty for a bucketed object. Keeping 15 buckets and walking one of them preserves
	/// the set of objects that reach <c>TickInterval</c>, while turning 431 visits into about 48 on the
	/// measured save (28 us of a 745 us tick). The same argument holds for any period, and the ring is built
	/// for whatever the replaced <c>UpdateRateTicks</c> getter answers - 60 by default, because 15 fires far
	/// more often than world objects need - so a longer period divides the walk by more than fifteen.
	/// </para>
	/// <para>
	/// The order is two fixed runs, every-tick objects first and then the due slice, rather than vanilla's list
	/// order. That is not a loss: nothing in the game promises an order between world objects, and vanilla's
	/// own order shifts as soon as one is added or removed. A merge back into list order would cost about
	/// 0.15 us per tick to buy a guarantee nobody can rely on, while walking two runs is a stable choice at no
	/// cost. Nothing here should be read as making order a contract to maintain.
	/// </para>
	/// <para>
	/// <c>DoTick</c> is not modified, and a visit does not go through it either: for a bucketed object the
	/// method reduces to <c>Tick()</c>, the increment, the condition and <c>TickInterval(delta)</c>, because
	/// the rest of it is the holder tail that the eligibility test proved is a no-op here. The visit runs
	/// those two phases itself with <c>TickInterval(period)</c>, which is exactly the delta vanilla passes on
	/// its phase tick, so the delta is right by construction instead of by landing a countdown on the right
	/// value. Every-tick objects keep the untouched method.
	/// </para>
	/// <para>
	/// That also makes the phase a pure staggering device, which is all vanilla uses it for: a wrong or
	/// shifted slot changes when an object is visited, never whether its interval phase runs. So the slot is
	/// computed once from the ID hash and a mismatch - an overridden getter, a wrap in the offset arithmetic -
	/// costs nothing but a different offset.
	/// </para>
	/// <para>
	/// One deviation is worth naming: the delta is always the full period, while vanilla passes whatever its
	/// countdown happened to reach on an object's first fire after it is created or loaded, which can be as
	/// low as 1. Only a reader that scales by the delta is affected, and only once per object; caravans are
	/// the group that scales by it most, since pathing, needs, foraging, beds and the tweener all take it.
	/// The alternative - reconstructing a partial first countdown - would need per-object state, which is
	/// the thing this design does not have.
	/// </para>
	/// <para>
	/// Anything that does per-tick work stays out of the ring: a type that overrides <c>Tick</c>, an object
	/// with a comp that overrides <c>CompTick</c>, any period other than the one the ring was built for, and
	/// any holder whose tail would reach a content list that is actually ticked. That last test is the precise
	/// form of "is a holder", and
	/// it is why settlements and caravans are both inside the ring: <c>Settlement</c> is a <c>MapParent</c>
	/// whose own non-virtual <c>GetDirectlyHeldThings</c> is null, the map it adds is skipped by owner, and its
	/// trader's stock is created with <c>dontTickContents</c>, so even a full stock ticks nothing; a caravan's
	/// <c>pawns</c> list is skipped by the caravan-owner rule, and everything a caravan does per tick lives in
	/// its interval phase. Membership is decided on rebuild, so a comp or a holder that changes afterwards is
	/// re-judged within <see cref="RefreshTicks"/> ticks rather than on the next visit.
	/// </para>
	/// </remarks>
	internal static class WorldObjectTickScheduler
	{
		/// <summary>
		/// Vanilla's off-map <c>WorldObject.UpdateRateTicks</c>: the smallest period the ring accepts, and the
		/// value everything reports when the slow-tick option is off.
		/// </summary>
		internal const int VanillaPeriod = 15;

		/// <summary>
		/// How often the ring is rebuilt even when nothing looks stale, as a backstop against an object whose
		/// holder answer changed without touching the list - contents that became tickable, a comp added at
		/// runtime - and against a mutation that bypasses <c>List._version</c>.
		/// </summary>
		/// <remarks>
		/// Vanilla never flips that answer for a world object: comps are built once from the def, and a
		/// settlement's trader stock is created with <c>dontTickContents</c>, so a full stock ticks nothing
		/// either way. The window is there for mods, and it bounds how long a wrong answer can survive rather
		/// than assuming it cannot happen. Shortening it trades a full pass over the object list (about 30 ns
		/// per object) for a tighter window; at 150 ticks the amortised cost is roughly 0.1 us per tick.
		/// </remarks>
		private const int RefreshTicks = 150;

		private const int InitialBucketCapacity = 32;

		/// <summary>
		/// The period the ring is currently built for. Also what the replaced <c>UpdateRateTicks</c> getter
		/// reports, so the phase test every object runs and the slice the ring walks cannot disagree.
		/// </summary>
		/// <remarks>
		/// Written by <see cref="Rebuild"/> before any slot is computed and read after that in the same tick,
		/// so a slider change lands as one unit - period, slots and getter together - at the next rebuild
		/// rather than part way through a tick.
		/// </remarks>
		private static int _period = VanillaPeriod;

		/// <summary>
		/// Objects the eligibility test rejected, visited through <c>DoTick</c> every tick so their own period,
		/// countdown and holder tail stay exactly as vanilla runs them.
		/// </summary>
		private static readonly List<WorldObject> Always = new List<WorldObject>(InitialBucketCapacity);

		/// <summary>
		/// The phase ring, sized to <see cref="_period"/>. A member is served by calling the two phases
		/// directly, which is what makes walking one slice per tick equivalent to calling <c>DoTick</c> on the
		/// whole list.
		/// </summary>
		private static List<WorldObject>[] _buckets;

		/// <summary>
		/// The period the ring is built for, for the replaced <c>WorldObject.UpdateRateTicks</c> getter.
		/// </summary>
		internal static int Interval => _period;

#if YAOPT_WORLDOBJECTS_PROBE
		/// <summary>
		/// How many objects the current ring holds, for the probe's volume cross-check.
		/// </summary>
		/// <remarks>
		/// Probe-only by design: the expected walks per tick is this divided by <see cref="Interval"/>, so a
		/// window that walked nothing - or the whole list - is visible as a number instead of as an
		/// unexplained fast tick.
		/// </remarks>
		internal static int RingCount => _ringCount;

		/// <summary>
		/// How many objects the current ring visits every tick, for the probe's volume cross-check.
		/// </summary>
		internal static int EveryTickCount => Always.Count;
#endif

		/// <summary>
		/// Puts <see cref="_period"/> back in step with the settings.
		/// </summary>
		/// <remarks>
		/// Called from <c>PrepatcherState.Refresh</c>, from the settings slider and from every rebuild. The
		/// refresh and the slider matter because the getter answers from this field, not from the settings, and
		/// the slow-tick option has to work whether or not the ring is the thing running the loop.
		/// </remarks>
		internal static void RefreshInterval()
		{
			var period = ResolvePeriod();
			if (period == _period)
				return;

			_period = period;

			// The buckets and every slot in them belong to the old period, and walking the new modulo over
			// them would index past the end. Forcing the next tick to rebuild is what keeps a slider move
			// from landing part way through.
			_built = false;
		}

		/// <summary>
		/// Reused by the holder-tail test on rebuild. Only <see cref="Rebuild"/> touches it, and that runs on
		/// the tick thread, so one instance is enough.
		/// </summary>
		private static readonly List<IThingHolder> HolderScratch = new List<IThingHolder>(8);

		/// <summary>
		/// Per-type answer to "does this type override <c>Tick</c>". Populated on rebuild only, so a type is
		/// reflected at most once.
		/// </summary>
		private static readonly Dictionary<Type, bool> TickOverrides = new Dictionary<Type, bool>(64);

		private static List<WorldObject> _source;

		private static int _version;

		private static int _builtAtTick;

		/// <summary>
		/// How many objects the ring holds. Zero means there is nothing to save and the caller should run the
		/// vanilla method rather than walk the same objects through two layers of indirection.
		/// </summary>
		private static int _ringCount;

		private static bool _built;

		private static bool _logged;

		/// <summary>
		/// Whether the conflict line has already been logged. The check itself is not cached: a mod that
		/// installs its patch from a settings toggle can do it long after the first tick, so the question is
		/// asked again on every rebuild and a late answer must be able to stand the ring down.
		/// </summary>
		private static bool _warnedConflict;

		/// <summary>
		/// Whether the holder prefix may take over. Set by <c>PrepatcherState.Refresh</c> once compatibility
		/// has settled; false leaves the vanilla method in charge.
		/// </summary>
		internal static bool Active;

		private static List<WorldObject>[] CreateBuckets(int count)
		{
			var buckets = new List<WorldObject>[count];
			for (var i = 0; i < buckets.Length; i++)
				buckets[i] = new List<WorldObject>(InitialBucketCapacity);
			return buckets;
		}

		/// <summary>
		/// The period this rebuild should use: vanilla's 15 unless the slow-tick option is on.
		/// </summary>
		/// <remarks>
		/// Reads the option's live <c>Enabled</c> rather than the load-time gate on purpose. The gate is what
		/// the replaced getter reads, and it is latched once the conflict set has settled; asking it here would
		/// initialize that latch from a refresh that may run before the bans exist.
		/// </remarks>
		private static int ResolvePeriod()
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || !settings.OptSlowWorldObjectTick.Enabled)
				return VanillaPeriod;

			return settings.WorldObjectTickPeriod;
		}

		/// <summary>
		/// Ticks the objects that are due. False means the caller must run the vanilla method, either because a
		/// foreign patch owns part of this and was only visible now, or because the ring holds nothing.
		/// </summary>
		internal static bool Tick(List<WorldObject> worldObjects)
		{
			var tick = GenTicks.TicksGame;
			if (!_built || !ReferenceEquals(_source, worldObjects) ||
				_version != WorldObjectCompTickCache.UVersion(worldObjects) ||
				tick - _builtAtTick >= RefreshTicks)
			{
				// The conflict check rides on the rebuild instead of a one-time flag. Refresh cannot see a
				// patch that is installed after it has run, and a rebuild is the only other moment this code
				// is asked to commit to an answer, so that is where the question is asked again.
				if (!Rebuild(worldObjects, tick))
					return false;
			}

			// Nothing was eligible, so the only thing walking would achieve is the indirection itself.
			if (_ringCount == 0)
				return false;

			// Two fixed runs: every-tick objects, then the due slice. Vanilla promises no order between world
			// objects - it walks whatever order the list happens to hold, and that order changes as soon as
			// one is added or removed - so any fixed choice is as good as the next, and unlike an index merge
			// it costs nothing. Order inside each run is the holder's own.
#if YAOPT_WORLDOBJECTS_PROBE
			// The probe's frame is opened here, not by its own prefix on the holder method. That prefix runs
			// after this one - Harmony keeps calling the prefixes that follow a prefix which returned false -
			// so a frame it opens encloses nothing of the walk, which is why a window with the ring running
			// used to report zero walks. RingFrameEnter returns false when a frame is already open, so this
			// costs nothing when the ordering happens to be the other way.
			var probeFrame = WorldObjectsHolderTickProbe.RingFrameEnter(worldObjects);
			try
			{
#endif
				if (Always.Count > 0)
					Walk(Always, due: false);

				var bucket = _buckets[tick % _period];
				if (bucket.Count > 0)
					Walk(bucket, due: true);
#if YAOPT_WORLDOBJECTS_PROBE
			}
			finally
			{
				WorldObjectsHolderTickProbe.RingFrameLeave(probeFrame);
			}
#endif
			return true;
		}

		/// <summary>
		/// Drops every reference to the objects of the world the ring was built for.
		/// </summary>
		/// <remarks>
		/// Called whenever the ring is not the one ticking. Without it a conflict or a settings change would
		/// leave the buckets holding a closed save's objects, and the size of that list is not small: the save
		/// this was measured on carries 431.
		/// </remarks>
		internal static void Forget()
		{
			if (_buckets != null)
			{
				for (var i = 0; i < _buckets.Length; i++)
					_buckets[i].Clear();
			}
			Always.Clear();
			HolderScratch.Clear();
			_source = null;
			_ringCount = 0;
			_built = false;

			// _logged is deliberately kept - it is one line per session, not per build. The conflict check
			// needs no reset for the same reason it is not cached: the next rebuild asks it again.
		}

		/// <summary>
		/// Names the first foreign patch that makes the ring unsound, or null when the loop is ours to take.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Two different concerns, deliberately answered by one list. A patch on
		/// <c>WorldObjectsHolderTick</c> means someone else already owns the loop and a prefix of ours would
		/// disable theirs - unless the patch only measures it, which is the one exception and is whitelisted
		/// by name. A patch on <c>DoTick</c>, <c>Tick</c> or <c>TickInterval</c> means someone is
		/// relying on a call per object per tick - a prefix that counts calls, or a postfix that accumulates
		/// state - which the ring would break by visiting each object once per period instead.
		/// </para>
		/// <para>
		/// Called from <c>PrepatcherState.Refresh</c> once compatibility has settled, and again from every
		/// rebuild: the first refresh runs before some mods have patched, and a mod that installs its patch
		/// from a settings toggle does it long after that, so neither call site can stand for the other.
		/// Checking during <c>Prepare</c> would race the patch order between mods.
		/// </para>
		/// </remarks>
		private static readonly MethodBase HolderTickTarget =
			AccessTools.Method(typeof(WorldObjectsHolder), nameof(WorldObjectsHolder.WorldObjectsHolderTick));

		private static readonly MethodBase DoTickTarget =
			AccessTools.Method(typeof(WorldObject), nameof(WorldObject.DoTick));

		private static readonly MethodBase TickTarget =
			AccessTools.Method(typeof(WorldObject), nameof(WorldObject.Tick));

		// TickInterval is an overload set, so only the int form is the one the loop reaches.
		private static readonly MethodBase TickIntervalTarget =
			AccessTools.Method(typeof(WorldObject), nameof(WorldObject.TickInterval), new[] { typeof(int) });

		// The getter is protected virtual, so it is resolved by its method name rather than through the
		// property API, which would need the same non-public flag spelled out.
		private static readonly MethodBase UpdateRateTicksTarget =
			AccessTools.Method(typeof(WorldObject), "get_" + nameof(WorldObject.UpdateRateTicks));

		internal static string DescribeForeignConflict()
		{
			// A prefix of ours skips every prefix after it, so a foreign loop owner here would be silenced.
			// GPP's profiler is the exception: it is installed unconditionally, measures instead of deciding,
			// and survives our skip with an untouched __state. See IsInertWorldObjectsHolderProfiler.
			var found = PatchConflictGuard.FindForeignConflict(HolderTickTarget, includeAll: true,
				IgnoreCompatibleHolderProfiler);
			if (found != null)
				return nameof(WorldObjectsHolder.WorldObjectsHolderTick) + " patched by " + found;

			found = PatchConflictGuard.FindForeignConflict(DoTickTarget, includeAll: true);
			if (found != null)
				return nameof(WorldObject) + "." + nameof(WorldObject.DoTick) + " patched by " + found;

			// GPP's empty-comp skip on Tick is whitelisted by the comp cache, and it is harmless here for the
			// same reason: it skips the comp phase this test has already proved empty, while the ring still
			// calls Tick on the phase tick exactly as vanilla does. Anything else on Tick is relying on a call
			// per object per tick, which the ring would break.
			found = PatchConflictGuard.FindForeignConflict(TickTarget, includeAll: true, IgnoreCompatibleTick);
			if (found != null)
				return nameof(WorldObject) + "." + nameof(WorldObject.Tick) + " patched by " + found;

			found = PatchConflictGuard.FindForeignConflict(TickIntervalTarget, includeAll: true);
			if (found != null)
				return nameof(WorldObject) + "." + nameof(WorldObject.TickInterval) + " patched by " + found;

			// The replaced getter is ours, not a Harmony patch, so it is not what this sees. A foreign patch
			// here means the period this ring is built for is not the period the objects report, which would
			// leave every one of them on the every-tick path - correct, but silently pointless.
			found = PatchConflictGuard.FindForeignConflict(UpdateRateTicksTarget, includeAll: true);
			if (found != null)
				return nameof(WorldObject) + "." + nameof(WorldObject.UpdateRateTicks) + " patched by " + found;

			return null;
		}

		private static bool IgnoreCompatibleTick(Patch patch)
		{
			return GppCompatibility.IsCompatibleWorldObjectTickPatch(TickTarget, patch);
		}

		private static bool IgnoreCompatibleHolderProfiler(Patch patch)
		{
			return GppCompatibility.IsInertWorldObjectsHolderProfiler(HolderTickTarget, patch);
		}

		private static void Walk(List<WorldObject> objects, bool due)
		{
			for (var i = 0; i < objects.Count; i++)
			{
				var worldObject = objects[i];
				if (!due)
				{
					// Every-tick object: vanilla, including its own period and countdown.
#if YAOPT_WORLDOBJECTS_PROBE
					var stamp = WorldObjectsHolderTickProbe.RingStart();
					worldObject.DoTick();
					WorldObjectsHolderTickProbe.RingAfterDoTick(stamp, worldObject);
#else
					worldObject.DoTick();
#endif
					continue;
				}

				// Exactly the two phases DoTick would reach, with the delta vanilla passes on a phase tick.
				// The tail and the cached-holder bookkeeping that follows it are skipped because SlotOf proved
				// the tail is a no-op for this object, and nothing else reads that bookkeeping. Vanilla's
				// Destroyed test sits between the phases and the tail and guards only the tail, so there is
				// nothing left here for it to do.
				//
				// The probe call sites are the only way it can see this path at all: it instruments the DoTick
				// call site inside the vanilla loop, which the ring never reaches.
#if YAOPT_WORLDOBJECTS_PROBE
				var start = WorldObjectsHolderTickProbe.RingStart();
				worldObject.Tick();
				start = WorldObjectsHolderTickProbe.RingAfterTick(start, worldObject);
				worldObject.TickInterval(_period);
				WorldObjectsHolderTickProbe.RingAfterInterval(start, worldObject);
#else
				worldObject.Tick();
				worldObject.TickInterval(_period);
#endif
				worldObject.tickDelta = 0;
			}
		}

		/// <summary>
		/// Sorts the list into the every-tick set and one bucket per phase.
		/// </summary>
		/// <returns>
		/// False when a foreign patch owns part of this, in which case nothing was bucketed and the caller must
		/// run the vanilla method.
		/// </returns>
		private static bool Rebuild(List<WorldObject> worldObjects, int tick)
		{
			var conflict = DescribeForeignConflict();
			if (conflict != null)
			{
				Active = false;
				if (!_warnedConflict)
				{
					_warnedConflict = true;

					// Not "the vanilla loop runs unchanged": when someone else owns WorldObjectsHolderTick,
					// it is their loop that runs, and saying otherwise sends the reader looking for a
					// whitelist that would not help.
					YaOptMod.Warning("Conflict: OptWorldObjectTickBuckets: world-object tick buckets inactive: " +
						conflict + "; the foreign patch keeps the loop and this option does nothing.");
				}

				// Same duties as the Refresh-side conflict: the settings row has to say why, and the buckets
				// must not keep a save's objects alive while it is not the one ticking.
				ReportSkipReason(conflict);
				Forget();
				return false;
			}

			ReportSkipReason(null);

			// The period is settled before any slot is computed, because SlotOf reads the same getter the
			// objects will read inside DoTick.
			RefreshInterval();
			if (_buckets == null || _buckets.Length != _period)
				_buckets = CreateBuckets(_period);
			else
			{
				for (var i = 0; i < _buckets.Length; i++)
					_buckets[i].Clear();
			}
			Always.Clear();

			var ring = 0;
			for (var i = 0; i < worldObjects.Count; i++)
			{
				var worldObject = worldObjects[i];
				if (worldObject == null)
					continue;

				var slot = SlotOf(worldObject);
				if (slot < 0)
				{
					Always.Add(worldObject);
					continue;
				}
				_buckets[slot].Add(worldObject);
				ring++;
			}

			_source = worldObjects;
			_version = WorldObjectCompTickCache.UVersion(worldObjects);
			_builtAtTick = tick;
			_built = true;
			_ringCount = ring;

			// One line per session, because the ratio is the whole claim this optimization makes: if the ring
			// ends up holding a tenth of the list, the eligibility test is wrong somewhere and the log says so
			// without needing a probe build. The ring total is divided by the period because that is how many
			// of them a single tick actually walks.
			if (!_logged)
			{
				_logged = true;
				YaOptMod.Log("World-object tick buckets: " + worldObjects.Count + " objects, " + ring +
					" in the ring (" + (ring / _period) + " per tick at period " + _period + "), " +
					Always.Count + " every tick.");
			}
			return true;
		}

		/// <summary>
		/// Writes the settings-row reason for this option, the same field <c>PrepatcherState.Refresh</c> writes.
		/// </summary>
		/// <remarks>
		/// Without it a conflict found here would only reach the log, while the same conflict found during a
		/// refresh puts an orange marker on the row; the player should see one answer, not two.
		/// </remarks>
		private static void ReportSkipReason(string reason)
		{
			var option = YaOptGlobal.Settings?.OptWorldObjectTickBuckets;
			if (option == null)
				return;

			var text = reason ?? string.Empty;
			if (option.RuntimeSkipReason == text)
				return;

			option.RuntimeSkipReason = text;
			YaOptGlobal.InvalidateMarkers();
		}

		/// <summary>
		/// The bucket an object belongs to, or -1 when it has to be visited every tick.
		/// </summary>
		private static int SlotOf(WorldObject worldObject)
		{
			// Anything with its own period phases differently, and the ring only knows the one period it was
			// built for. While the world map is drawn the rate is 1, and the caller does not take over at all.
			if (worldObject.UpdateRateTicks != _period)
				return -1;

			// Site overrides Tick and runs every part worker, including hostile-threat detection, per tick.
			if (OverridesTick(worldObject.GetType()))
				return -1;

			// A comp that overrides CompTick runs per tick, e.g. ImportantPawnComp driving its held pawn.
			if (WorldObjectCompTickCache.HasTickComps(worldObject))
				return -1;

			// The tail of DoTick ticks whatever this object holds. Most holders reach nothing - see the test.
			if (!TailIsInert(worldObject))
				return -1;

			// Staggering only: vanilla spreads the phase across objects with this hash, and any slot in the
			// ring is as good as another, so a shifted or misread offset costs nothing but the offset.
			// C# keeps the sign of the dividend, and HashOffset can be negative.
			var remainder = worldObject.UpdateRateTickOffset % _period;
			if (remainder < 0)
				remainder += _period;
			return remainder == 0 ? 0 : _period - remainder;
		}

		/// <summary>
		/// Whether the holder tail in <c>WorldObject.DoTick</c> reaches no code for this object.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The same decision the tail makes, asked once per rebuild instead of once per tick: skip the object
		/// itself when its own <c>GetDirectlyHeldThings</c> is null, then walk the child holders and skip any
		/// content list that is empty, refuses ticking, or belongs to a map or a caravan - those are the two
		/// owners the tail itself passes over. Only a non-empty list owned by something else would be ticked.
		/// </para>
		/// <para>
		/// This is what puts settlements in the ring. <c>Settlement</c> is a <c>MapParent</c> and
		/// <c>MapParent.GetDirectlyHeldThings</c> is non-virtual and returns null, so its own holder is always
		/// empty; the child holders it can add are the map, an owner the tail skips, and its trader, whose stock
		/// is created with <c>dontTickContents = true</c> and so ticks nothing even when full. The
		/// empty-interface test this replaces put all 360 settlements of the motivating save on the every-tick
		/// path and left the ring with under fifty objects.
		/// </para>
		/// <para>
		/// The answer is reconsidered on every rebuild rather than assumed permanent: a mod that gives a ring
		/// member contents vanilla would have ticked is caught within <see cref="RefreshTicks"/> ticks instead
		/// of never.
		/// </para>
		/// </remarks>
		private static bool TailIsInert(WorldObject worldObject)
		{
			var self = worldObject as IThingHolder;
			if (self == null)
				return true;

			// DoTick leaves before the tail for a holder that never wants its contents ticked.
			var tickable = self as IThingHolderTickable;
			if (tickable != null && !tickable.ShouldTickContents)
				return true;

			HolderScratch.Clear();
			HolderScratch.Add(self);
			self.GetChildHolders(HolderScratch);

			for (var i = 0; i < HolderScratch.Count; i++)
			{
				var directlyHeld = HolderScratch[i].GetDirectlyHeldThings();
				if (directlyHeld == null || directlyHeld.dontTickContents || directlyHeld.Count == 0)
					continue;

				var owner = directlyHeld.Owner;
				if (owner is Map || owner is Caravan)
					continue;

				return false;
			}
			return true;
		}

		private static bool OverridesTick(Type type)
		{
			if (TickOverrides.TryGetValue(type, out var overrides))
				return overrides;

			var method = type.GetMethod(
				nameof(WorldObject.Tick),
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
				null,
				Type.EmptyTypes,
				null);
			overrides = method != null && method.DeclaringType != typeof(WorldObject);
			TickOverrides[type] = overrides;
			return overrides;
		}
	}
}
