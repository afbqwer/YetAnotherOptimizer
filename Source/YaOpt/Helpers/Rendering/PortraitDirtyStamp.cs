using System.Collections.Generic;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Remembers which pawns were already marked dirty during the current frame.
	/// </summary>
	/// <remarks>
	/// <c>PortraitsCache.SetDirty</c> walks every parameter set's dictionary and sets a flag on each
	/// cached portrait of that pawn. It is idempotent, so a second call inside the same frame changes
	/// nothing but still pays the full walk; mods that call it from a per-frame path are a common source
	/// of that repeat. Only "same frame" matters, so the set is dropped as a whole when the frame
	/// changes instead of being scanned, which keeps it small and leaves nothing to clean up later.
	/// </remarks>
	internal static class PortraitDirtyStamp
	{
		private static readonly HashSet<Pawn> Marked = new HashSet<Pawn>();

		private static int _frame = -1;

		/// <summary>
		/// True when this pawn has not been marked dirty yet on <paramref name="frame"/>.
		/// </summary>
		internal static bool MarkOnce(Pawn pawn, int frame)
		{
			if (pawn == null)
				return true;
			if (frame != _frame)
			{
				_frame = frame;
				Marked.Clear();
			}
			return Marked.Add(pawn);
		}

		/// <summary>
		/// Forgets the current frame's marks.
		/// </summary>
		internal static void Reset()
		{
			_frame = -1;
			Marked.Clear();
		}
	}
}
