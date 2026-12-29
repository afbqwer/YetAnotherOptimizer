using System.Collections.Generic;
using System.Runtime.CompilerServices;
using RimWorld;
using UnityEngine;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Read-side throttle for repeated dirty-driven portrait rebuilds of one pawn.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The expensive part of <c>PortraitsCache.Get</c> is not the dictionary lookup but the
	/// <c>RenderPortrait</c> camera render that runs once the cached entry is dirty. A settled colony
	/// reads every colonist's portrait sixty times a second, so a burst of invalidation - wounds, or a
	/// mod that dirties the pawn every frame - turns straight into one render per read. This helper lets
	/// a dirty rebuild wait out a short real-time window before it runs.
	/// </para>
	/// <para>
	/// The throttle never drops an update. A suppressed rebuild does not clear the cached entry's dirty
	/// bit: the transpiler records the throttle decision in a fresh local and hands that local to the
	/// reinserted <c>CachedPortrait</c> in place of vanilla's hard-coded <c>dirty: false</c>. The entry
	/// stays dirty, so the read after the window renders the current appearance. The window is therefore
	/// the worst-case staleness, not a permanent repaint loss.
	/// </para>
	/// <para>
	/// State is keyed by <see cref="Thing.thingIDNumber"/>. <see cref="Thing.GetHashCode"/> returns that
	/// ID, falling back to the object hash only before the ID has been assigned, and vanilla's own
	/// portrait dictionary keys pawns through the same default equality, so an ID match identifies the
	/// same pawn the vanilla cache would match. The ID is assigned once in <c>ThingIDMaker.GiveIDTo</c>
	/// and is immutable for the thing's life; it is also what every vanilla thing dictionary and hash
	/// set keys on, so a mod that rewrote it would break its own lookups first.
	/// </para>
	/// <para>
	/// Each entry holds only a timestamp and a pawn back-reference used for reaping. Dead or destroyed
	/// pawns are dropped when the table reaches the prune threshold; a second pass that still does not
	/// shrink clears the table outright. The table also empties on game load through the clear-cache
	/// callback. The inlined decision reads only the configured window and the pawn reference; the
	/// dictionary lookup and the clock read stay in the non-inlined slow path that a rebuild already
	/// pays for.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptPortraitRebuildThrottle"/>
	internal static class PortraitRebuildThrottle
	{
		private const int PruneThreshold = 256;

		private struct Entry
		{
			public float LastRebuildTime;

			public Pawn Owner;
		}

		private static readonly Dictionary<int, Entry> _entries = new Dictionary<int, Entry>(128);

		private static readonly List<int> _pruneScratch = new List<int>(64);

		static PortraitRebuildThrottle()
		{
			UpdateCallbackHelper.RegisterClearCacheCallback(Reset);
		}

		/// <summary>
		/// Whether the dirty portrait rebuild for <paramref name="pawn"/> may run on this read.
		/// </summary>
		/// <remarks>
		/// Inlined into the patched body; the option-off, zero-window and null fallbacks are plain
		/// comparisons. Everything dictionary- or clock-related lives in the non-inlined slow path.
		/// </remarks>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		internal static bool ShouldRebuild(Pawn pawn)
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || settings.PortraitRebuildWindowMs <= 0 || pawn == null)
				return true;
			return ShouldRebuildSlow(pawn);
		}

		/// <summary>
		/// Reads the throttle decision for <paramref name="pawn"/> without writing its timestamp, so a
		/// pre-draw pass can mirror the read-side gate without consuming a rebuild window.
		/// </summary>
		[MethodImpl(MethodImplOptions.NoInlining)]
		internal static bool WouldRebuild(Pawn pawn)
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || settings.PortraitRebuildWindowMs <= 0 || pawn == null)
				return true;

			if (Find.WindowStack != null && Find.WindowStack.IsOpen(typeof(Dialog_StylingStation)))
				return true;

			var id = pawn.thingIDNumber;
			if (id < 0)
				return true;

			if (!_entries.TryGetValue(id, out var entry))
				return true;

			var now = Time.realtimeSinceStartup;
			var window = settings.PortraitRebuildWindowMs * 0.001f;
			return now - entry.LastRebuildTime >= window;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool ShouldRebuildSlow(Pawn pawn)
		{
			// The styling station redraws its preview on every slider move and reads the same portrait
			// cache right after marking it dirty. Throttling that read would make the preview lag behind
			// the control the player is dragging, so the interactive window always renders immediately.
			var stack = Find.WindowStack;
			if (stack != null && stack.IsOpen(typeof(Dialog_StylingStation)))
				return true;

			var id = pawn.thingIDNumber;
			if (id < 0)
				return true;

			var now = Time.realtimeSinceStartup;
			var window = YaOptGlobal.Settings.PortraitRebuildWindowMs * 0.001f;

			if (!_entries.TryGetValue(id, out var entry))
			{
				if (_entries.Count >= PruneThreshold)
					Prune();
				_entries[id] = new Entry { LastRebuildTime = now, Owner = pawn };
				return true;
			}

			if (now - entry.LastRebuildTime >= window)
			{
				entry.LastRebuildTime = now;
				entry.Owner = pawn;
				_entries[id] = entry;
				return true;
			}

			return false;
		}

		/// <summary>
		/// Drops every entry. Called when a game is loaded.
		/// </summary>
		internal static void Reset()
		{
			_entries.Clear();
			_pruneScratch.Clear();
		}

		private static void Prune()
		{
			_pruneScratch.Clear();
			foreach (var pair in _entries)
			{
				var owner = pair.Value.Owner;
				if (owner == null || owner.Destroyed || owner.Dead)
					_pruneScratch.Add(pair.Key);
			}

			for (var i = 0; i < _pruneScratch.Count; i++)
				_entries.Remove(_pruneScratch[i]);

			// A map change or a long session can leave entries that no longer belong to anything; start
			// over rather than let the table keep growing.
			if (_entries.Count >= PruneThreshold * 2)
				_entries.Clear();

			_pruneScratch.Clear();
		}
	}
}
