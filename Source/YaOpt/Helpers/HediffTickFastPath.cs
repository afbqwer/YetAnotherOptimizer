using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Verse;
using YaOpt.Prepatch;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Per-pawn in-place hediff snapshot used by the health-tracker fast path.
	/// </summary>
	/// <remarks>
	/// The snapshot is keyed to the live <see cref="List{Hediff}"/> by reference plus
	/// <c>List._version</c>, the same signature as the comp plan stamp. The backing array is reused in
	/// place and only grown when the live list outgrows it; the walk upper bound is the snapshot count,
	/// so a list that shrank inside a callback cannot throw.
	/// </remarks>
	public struct HediffTickSnapshot
	{
		/// <summary>The list the snapshot was copied from, null until the first tick.</summary>
		public List<Hediff> Source;

		/// <summary><c>List._version</c> of that list when the snapshot was taken.</summary>
		public int Version;

		/// <summary>Reused backing array; grown only when too small.</summary>
		public Hediff[] Items;

		/// <summary>Number of entries valid in <see cref="Items"/> for the current snapshot.</summary>
		public int Count;
	}

	/// <summary>
	/// Fast-path bodies for <c>Pawn_HealthTracker.HealthTick</c> and <c>HealthTickInterval</c>.
	/// </summary>
	/// <remarks>
	/// Each entry reads the gate once, before the per-hediff walk. The vanilla static
	/// <c>tmpHediffs</c>/<c>tmpRemovedHediffs</c> sets are reused exactly as the original loops do, so a
	/// hediff removed by a comp during the walk is skipped just like vanilla. A helper exception never
	/// propagates into the game tick: pre-loop acquisition failures decline to the vanilla loop; once
	/// the walk starts, per-hediff exceptions are handled inside the loop and no second vanilla walk runs.
	///
	/// The hediff virtuals are classified through <see cref="HediffCompTickCache"/>: a base-empty
	/// <see cref="Hediff.Tick"/> is skipped, while <see cref="Hediff.TickInterval"/> keeps its real
	/// logic. <c>ShouldRemove</c> follows the vanilla order - comps first, then the base severity test -
	/// and only falls back to the virtual when the plan says a comp overrides it.
	/// </remarks>
	internal static class HediffTickFastPath
	{
		/// <summary>The caller keeps the original vanilla loop for this pass.</summary>
		public const int Fallback = 0;

		/// <summary>The fast path completed; proceed to the health tracker's post-loop logic.</summary>
		public const int DoneContinue = 1;

		/// <summary>The fast path hit a dead pawn; the tracker returns without sweeping or immunity.</summary>
		public const int DoneReturn = 2;

		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
		private static extern ref int UVersion<T>(List<T> list);

		/// <summary>
		/// Fast path for <c>HealthTick</c>. Returns true when the whole vanilla body is handled; false
		/// only when a pre-walk acquisition failed, so the caller may take the vanilla fallback.
		/// </summary>
		public static bool TryRunTick(Pawn_HealthTracker tracker)
		{
			if (tracker == null)
				return false;
			if (tracker.Dead)
				return true;

			var live = tracker.hediffSet?.hediffs;
			if (live == null)
				return true;
			if (live.Count == 0)
				return true;

			HediffTickSnapshot snap;
			if (!TryAcquireSnapshot(tracker, live, out snap))
				return false;

			// The walk and sweep are self-contained: an unexpected failure after the first hediff is
			// logged and the pass is left at whatever state it reached; the vanilla loop must not be
			// rerun over hediffs that were already ticked.
			try
			{
				// Matches the vanilla pass: the removed set starts clean, and every hediff removed during
				// the walk lands in it through RemoveHediff.
				Pawn_HealthTracker.tmpRemovedHediffs.Clear();

				for (var i = 0; i < snap.Count; i++)
				{
					var hediff = snap.Items[i];
					if (hediff == null)
						continue;
					if (Pawn_HealthTracker.tmpRemovedHediffs.Count != 0 &&
						Pawn_HealthTracker.tmpRemovedHediffs.Contains(hediff))
						continue;

					try
					{
						RunTick(hediff);
					}
					catch (Exception ex)
					{
						Log.Error("Exception ticking hediff " + hediff.ToStringSafe() + " for pawn " +
							tracker.pawn.ToStringSafe() + ". Removing hediff... Exception: " + ex);
						RemoveSafely(tracker, hediff);
					}

					if (tracker.Dead)
						return true;
				}

				SweepShouldRemove(tracker);
			}
			catch (Exception ex)
			{
				YaOptMod.Error("YaOpt HealthTick fast path failed: " + ex);
			}
			return true;
		}

		/// <summary>
		/// Fast path for <c>HealthTickInterval</c>. Returns one of <see cref="Fallback"/>,
		/// <see cref="DoneContinue"/> or <see cref="DoneReturn"/>. The inserted branch keeps the original
		/// loop untouched when the answer is <see cref="Fallback"/>; after the walk starts the result is
		/// only <see cref="DoneContinue"/> or <see cref="DoneReturn"/>.
		/// </summary>
		public static int RunTickInterval(Pawn_HealthTracker tracker, int delta)
		{
			if (tracker == null)
				return Fallback;
			if (tracker.Dead)
				return DoneReturn;

			var live = tracker.hediffSet?.hediffs;
			if (live == null)
				return DoneReturn;
			if (live.Count == 0)
				return DoneContinue;

			HediffTickSnapshot snap;
			if (!TryAcquireSnapshot(tracker, live, out snap))
				return Fallback;

			try
			{
				Pawn_HealthTracker.tmpRemovedHediffs.Clear();

				for (var i = 0; i < snap.Count; i++)
				{
					var hediff = snap.Items[i];
					if (hediff == null)
						continue;
					if (Pawn_HealthTracker.tmpRemovedHediffs.Count != 0 &&
						Pawn_HealthTracker.tmpRemovedHediffs.Contains(hediff))
						continue;

					try
					{
						hediff.TickInterval(delta);
						RunPostTickInterval(hediff, delta);
					}
					catch (Exception ex)
					{
						Log.Error("Exception interval ticking hediff " + hediff.ToStringSafe() + " for pawn " +
							tracker.pawn.ToStringSafe() + ". Removing hediff... Exception: " + ex);
						RemoveSafely(tracker, hediff);
					}

					if (tracker.Dead)
						return DoneReturn;
				}

				SweepShouldRemove(tracker);
				return tracker.Dead ? DoneReturn : DoneContinue;
			}
			catch (Exception ex)
			{
				// Once the walk has started the original loop must not be rerun; fall back to the
				// post-sweep state the helper can still report.
				YaOptMod.Error("YaOpt HealthTickInterval fast path failed: " + ex);
				return tracker.Dead ? DoneReturn : DoneContinue;
			}
		}

		/// <summary>
		/// Vanilla-equivalent body for the replaced <c>HealthTick</c>, used when the gate is closed.
		/// Semantics match the vanilla loop: per-hediff try/catch that logs and removes the hediff, an
		/// early return once the pawn is dead, and the backwards <c>ShouldRemove</c> sweep afterwards.
		/// </summary>
		public static void RunVanillaTick(Pawn_HealthTracker tracker)
		{
			if (tracker == null || tracker.Dead)
				return;

			var live = tracker.hediffSet?.hediffs;
			if (live == null)
				return;

			Pawn_HealthTracker.tmpRemovedHediffs.Clear();
			Pawn_HealthTracker.tmpHediffs.Clear();
			Pawn_HealthTracker.tmpHediffs.AddRange(live);

			for (var i = 0; i < Pawn_HealthTracker.tmpHediffs.Count; i++)
			{
				var hediff = Pawn_HealthTracker.tmpHediffs[i];
				if (Pawn_HealthTracker.tmpRemovedHediffs.Contains(hediff))
					continue;

				try
				{
					hediff.Tick();
					hediff.PostTick();
				}
				catch (Exception ex)
				{
					Log.Error("Exception ticking hediff " + hediff.ToStringSafe() + " for pawn " +
						tracker.pawn.ToStringSafe() + ". Removing hediff... Exception: " + ex);
					RemoveSafely(tracker, hediff);
				}

				if (tracker.Dead)
					return;
			}

			SweepVanillaShouldRemove(tracker);
		}

		private static void RunTick(Hediff hediff)
		{
			if (!(hediff is HediffWithComps compsHediff))
			{
				// Non-comps hediffs stay on the conservative vanilla virtuals.
				hediff.Tick();
				hediff.PostTick();
				return;
			}

			var flags = HediffCompTickCache.GetKindFlags(compsHediff);
			if ((flags & HediffCompTickCache.KindTickOverride) != 0)
				compsHediff.Tick();

			if ((flags & HediffCompTickCache.KindPostTickOverride) != 0)
				compsHediff.PostTick();
			else
				HediffCompTickCache.RunPostTickCore(compsHediff);
		}

		private static void RunPostTickInterval(Hediff hediff, int delta)
		{
			if (!(hediff is HediffWithComps compsHediff))
			{
				hediff.PostTickInterval(delta);
				return;
			}

			var flags = HediffCompTickCache.GetKindFlags(compsHediff);
			if ((flags & HediffCompTickCache.KindPostTickIntervalOverride) != 0)
				compsHediff.PostTickInterval(delta);
			else
				HediffCompTickCache.RunPostTickIntervalCore(compsHediff, delta);
		}

		/// <summary>
		/// Backwards sweep that mirrors the vanilla <c>ShouldRemove</c> pass. The comps-bearing hediff
		/// evaluates comps first, then the base severity test; anything classified conservative goes
		/// through the virtual. A per-hediff sweep failure is logged and that hediff is left in place,
		/// matching the per-hediff isolation the walk uses.
		/// </summary>
		private static void SweepShouldRemove(Pawn_HealthTracker tracker)
		{
			var live = tracker.hediffSet.hediffs;
			for (var i = live.Count - 1; i >= 0; i--)
			{
				var hediff = live[i];
				if (hediff == null)
					continue;

				try
				{
					if (ShouldRemove(tracker, hediff))
						tracker.RemoveHediff(hediff);
				}
				catch (Exception ex)
				{
					Log.Error("Exception checking removal of hediff " + hediff.ToStringSafe() +
						" for pawn " + tracker.pawn.ToStringSafe() + ": " + ex);
				}
			}
		}

		/// <summary>Vanilla sweep: the virtual <c>ShouldRemove</c> is called for every hediff.</summary>
		private static void SweepVanillaShouldRemove(Pawn_HealthTracker tracker)
		{
			var live = tracker.hediffSet.hediffs;
			for (var i = live.Count - 1; i >= 0; i--)
			{
				var hediff = live[i];
				if (hediff == null)
					continue;
				if (hediff.ShouldRemove)
					tracker.RemoveHediff(hediff);
			}
		}

		private static bool ShouldRemove(Pawn_HealthTracker tracker, Hediff hediff)
		{
			if (!(hediff is HediffWithComps compsHediff))
				return hediff.ShouldRemove;

			// A foreign patch on ShouldRemove or CompShouldRemove must still observe every call;
			// fall back to the virtual getter and keep the rest of the fast path active.
			if (!HediffCompTickCache.ShouldRemoveInline)
				return hediff.ShouldRemove;

			var flags = HediffCompTickCache.GetKindFlags(compsHediff);
			if ((flags & HediffCompTickCache.KindShouldRemoveOverride) != 0)
				return hediff.ShouldRemove;

			// When the comp check cannot be quick-decided, keep the vanilla virtual body, which still
			// runs comps-first then the severity test.
			if (!HediffCompTickCache.TryAnyCompShouldRemove(compsHediff, out var compRemove))
				return hediff.ShouldRemove;
			if (compRemove)
				return true;
			return hediff.Severity <= 0f;
		}

		private static void RemoveSafely(Pawn_HealthTracker tracker, Hediff hediff)
		{
			try
			{
				tracker.RemoveHediff(hediff);
			}
			catch (Exception ex)
			{
				Log.Error("Error while removing hediff: " + ex);
			}
		}

		/// <summary>
		/// Refills the per-pawn snapshot in place. A failing accessor (injection missing, probe failed)
		/// declines so the caller keeps the vanilla loop; it must never throw out of the tick. The
		/// snapshot is only copied when the source list or its version changed, so a clean tick pays
		/// zero copy and zero allocation.
		/// </summary>
		private static bool TryAcquireSnapshot(Pawn_HealthTracker tracker, List<Hediff> live,
			out HediffTickSnapshot snap)
		{
			try
			{
				ref var snapRef = ref PrepatcherFields.HediffTickSnapshot(tracker);
				var n = live.Count;
				var version = UVersion(live);
				var fresh = ReferenceEquals(snapRef.Source, live) && snapRef.Version == version &&
					snapRef.Items != null && snapRef.Items.Length >= n;

				if (!fresh)
				{
					var items = snapRef.Items;
					if (items == null || items.Length < n)
						items = new Hediff[n];
					live.CopyTo(items, 0);
					snapRef.Source = live;
					snapRef.Version = version;
					snapRef.Items = items;
				}

				snapRef.Count = n;
				snap = snapRef;
				return true;
			}
			catch (Exception)
			{
				snap = default;
				return false;
			}
		}
	}
}
