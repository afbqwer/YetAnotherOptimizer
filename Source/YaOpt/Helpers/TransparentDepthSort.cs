using System;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Stable LSD radix sort over (float keys, int payload) pairs, used in place of
	/// <c>Array.Sort&lt;float, int&gt;(float[], int[], int, int)</c> for the transparent depth order.
	/// </summary>
	/// <remarks>
	/// The depth keys are <c>-round(depth * 4096) / 4096</c>, so the whole set fits in a small
	/// negative range and every value is drawn from a quantized grid. Radix sorting the raw IEEE
	/// bits is still the cheapest option: four stable 8-bit passes are O(n), against O(n log n)
	/// delegate-free but branch-heavy comparisons plus swaps for the generic sort.
	///
	/// Floats are mapped to an unsigned key that sorts in the same order as the values
	/// (<see cref="Orderable"/>), then mapped back when writing the sorted keys out, so the caller
	/// sees exactly the same <c>float</c> values it put in.
	///
	/// Ties keep their input order because every pass is stable; the generic introsort is not
	/// stable and would permute equal keys arbitrarily. Both orders are valid under
	/// <c>TransparentDepthOrder</c>, which assigns one rank per distinct key value, but they are not
	/// the same permutation.
	///
	/// Main thread only. Scratch buffers are reused across frames and only grow.
	/// </remarks>
	internal static class TransparentDepthSort
	{
		private const int RadixBits = 8;

		private const int Radix = 1 << RadixBits;

		private const int RadixMask = Radix - 1;

		private static uint[] _keys = new uint[1024];

		private static uint[] _keysAlt = new uint[1024];

		private static int[] _items = new int[1024];

		private static int[] _itemsAlt = new int[1024];

		private static readonly int[] _counts = new int[Radix];

		public static void Sort(float[] keys, int[] items, int index, int length)
		{
			if (keys == null || items == null || index < 0 || length < 2)
				return;

			EnsureCapacity(length);

			for (var i = 0; i < length; i++)
			{
				_keys[i] = Orderable(BitConverter.SingleToUInt32Bits(keys[index + i]));
				_items[i] = items[index + i];
			}

			var sourceKeys = _keys;
			var sourceItems = _items;
			var targetKeys = _keysAlt;
			var targetItems = _itemsAlt;

			for (var shift = 0; shift < 32; shift += RadixBits)
			{
				Array.Clear(_counts, 0, Radix);

				var single = true;
				var firstBucket = (sourceKeys[0] >> shift) & RadixMask;
				_counts[firstBucket] = 1;
				for (var i = 1; i < length; i++)
				{
					var bucket = (int)((sourceKeys[i] >> shift) & RadixMask);
					_counts[bucket]++;
					if (bucket != firstBucket)
						single = false;
				}

				// A digit that is identical for every element cannot change the order.
				if (single)
					continue;

				var offset = 0;
				for (var bucket = 0; bucket < Radix; bucket++)
				{
					var count = _counts[bucket];
					_counts[bucket] = offset;
					offset += count;
				}

				for (var i = 0; i < length; i++)
				{
					var key = sourceKeys[i];
					var position = _counts[(int)((key >> shift) & RadixMask)]++;
					targetKeys[position] = key;
					targetItems[position] = sourceItems[i];
				}

				var swapKeys = sourceKeys;
				sourceKeys = targetKeys;
				targetKeys = swapKeys;

				var swapItems = sourceItems;
				sourceItems = targetItems;
				targetItems = swapItems;
			}

			for (var i = 0; i < length; i++)
			{
				keys[index + i] = BitConverter.UInt32BitsToSingle(Unorderable(sourceKeys[i]));
				items[index + i] = sourceItems[i];
			}
		}

		/// <summary>
		/// Maps IEEE bits to an unsigned value with the same ordering as the float, so a plain
		/// unsigned radix pass sorts numerically.
		/// </summary>
		private static uint Orderable(uint bits)
		{
			return bits ^ ((uint)((int)bits >> 31) | 0x80000000u);
		}

		private static uint Unorderable(uint ordered)
		{
			return (ordered & 0x80000000u) != 0
				? ordered ^ 0x80000000u
				: ~ordered;
		}

		private static void EnsureCapacity(int length)
		{
			if (_keys.Length >= length)
				return;

			var capacity = _keys.Length;
			while (capacity < length)
				capacity <<= 1;

			_keys = new uint[capacity];
			_keysAlt = new uint[capacity];
			_items = new int[capacity];
			_itemsAlt = new int[capacity];
		}
	}
}
