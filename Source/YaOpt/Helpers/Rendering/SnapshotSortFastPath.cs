using System;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Drop-in replacement for <c>MemoryExtensions.Sort&lt;T&gt;(Span&lt;T&gt;, Comparison&lt;T&gt;)</c>
	/// that skips the sort when the span is already ordered.
	/// </summary>
	/// <remarks>
	/// <c>MeshDrawSubmission.CaptureSnapshot()</c> sorts the whole submission list every frame with a
	/// delegate comparer. That comparer compares <c>Order</c> first and <c>Sequence</c> second;
	/// <c>Enqueue</c> assigns <c>Order</c> from a monotonically increasing counter and <c>Sequence</c>
	/// is globally unique, so the comparer never returns 0 and an already ordered span sorts to
	/// itself. Skipping the sort is therefore an exact equivalent, not an approximation: it costs
	/// one delegate call per element instead of O(n log n).
	///
	/// In the steady state the submission list arrives already ordered, so the scan succeeds and the
	/// sort is skipped entirely. Scoped submission orders can arrive out of order; those frames fall
	/// back to the normal sort after a single failed comparison.
	/// </remarks>
	internal static class SnapshotSortFastPath
	{
		public static void SortIfNeeded<T>(Span<T> span, Comparison<T> comparison)
		{
			for (var i = 1; i < span.Length; i++)
			{
				if (comparison(span[i - 1], span[i]) > 0)
				{
					span.Sort(comparison);
					return;
				}
			}
		}
	}
}
