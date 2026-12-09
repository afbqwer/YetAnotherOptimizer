using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace YaOpt.Helpers.Pathfinding
{
	/// <summary>
	/// Per-NativeArray scratch bookkeeping for the sparse "clear only what was written" replacements
	/// of the per-path full array clears in the vanilla path jobs.
	/// </summary>
	/// <remarks>
	/// Keyed by the unmanaged buffer pointer. A pointer can be reused by a differently sized allocation
	/// after a map change, so <see cref="Length"/> is validated; on a mismatch the caller performs a
	/// one-off full clear and tracking restarts (resetting already-zero memory is a no-op, so stale
	/// pointers from a same-sized reuse are harmless).
	/// </remarks>
	internal sealed class ScratchTouch
	{
		/// <summary>
		/// Fraction of the array, in eighths, that a sparse reset still costs less than a full clear. Past
		/// it the recorded set is larger than the clear it replaces, so tracking stops and the next run
		/// clears the whole array instead.
		/// </summary>
		private const int SpansPerEighth = 8;

		private const int MinLimit = 1024;

		public readonly List<int> Indices = new List<int>();

		public int Length = -1;

		public int Limit;

		public bool Initialized;

		/// <summary>
		/// Set when the last run gave up tracking because it touched too much of the array. The next run
		/// must clear the whole array, since <see cref="Indices"/> no longer describes its contents.
		/// </summary>
		public bool Saturated;

		/// <summary>
		/// Records a cell this run wrote. Past <see cref="Limit"/> the set is dropped and the next run pays
		/// a full clear, which is cheaper than carrying tens of thousands of indices through a reset.
		/// </summary>
		public void Add(int index)
		{
			if (Saturated)
				return;

			if (Indices.Count >= Limit)
			{
				Saturated = true;
				Indices.Clear();
				return;
			}

			Indices.Add(index);
		}

		public void Reset()
		{
			Indices.Clear();
			Saturated = false;
		}

		/// <summary>
		/// Sizes the tracking for an array of <paramref name="length"/> elements.
		/// </summary>
		public void Configure(int length)
		{
			Initialized = true;
			Length = length;
			Limit = Math.Max(MinLimit, length / SpansPerEighth);
			Reset();
		}
	}

	internal static class ScratchTouchRegistry
	{
		private static readonly ConcurrentDictionary<IntPtr, ScratchTouch> _map =
			new ConcurrentDictionary<IntPtr, ScratchTouch>();

		/// <summary>
		/// Returns the scratch entry for <paramref name="array"/>. When <paramref name="fullClearRequired"/>
		/// is true the caller must clear the whole array: on first use, on a changed allocation size, and
		/// after a run whose touched set outgrew <see cref="ScratchTouch.Limit"/>.
		/// </summary>
		internal static unsafe ScratchTouch Get<T>(NativeArray<T> array, out bool fullClearRequired) where T : struct
		{
			var ptr = (IntPtr)NativeArrayUnsafeUtility.GetUnsafePtr(array);
			var length = array.Length;
			var touch = _map.GetOrAdd(ptr, _ => new ScratchTouch());
			if (!touch.Initialized || touch.Length != length)
			{
				touch.Configure(length);
				fullClearRequired = true;
			}
			else
			{
				fullClearRequired = touch.Saturated;
			}
			return touch;
		}

		/// <summary>
		/// Zeroes the whole buffer in one native call. <c>NativeArray&lt;T&gt;.Clear()</c> is not available for
		/// every element type in the Unity.Collections build the game loads, so the memset is issued directly.
		/// </summary>
		internal static unsafe void ClearRaw<T>(NativeArray<T> array) where T : struct
		{
			if (!array.IsCreated || array.Length == 0)
				return;
			UnsafeUtility.MemClear(NativeArrayUnsafeUtility.GetUnsafePtr(array),
				(long)array.Length * UnsafeUtility.SizeOf<T>());
		}

		/// <summary>
		/// Drops every entry, e.g. when a <see cref="PathFinder"/> is disposed and its buffers are freed.
		/// </summary>
		/// <remarks>
		/// Safe to call while jobs run on other maps: a buffer is only ever used by one in-flight job at a
		/// time, and a entry created after the clear starts with <c>Initialized == false</c>, so the first
		/// run following the clear still performs a full clear and cannot inherit stale values from a write
		/// whose bookkeeping was discarded.
		/// </remarks>
		internal static void Clear()
		{
			_map.Clear();
		}
	}
}