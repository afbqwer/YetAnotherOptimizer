using UnityEngine;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Per-frame view-rect and zoom gate for the thing-overlay pass.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla draws every non-fogged overlay on the map regardless of camera position or zoom, and one
	/// overlay costs a dictionary insert, a <c>Matrix4x4.TRS</c>, a faded-material lookup keyed by a
	/// native <c>GetHashCode</c> and a draw-batch lookup. Unlike the map mesh, which is culled per
	/// section from <c>CameraDriver.CurrentViewRect</c>, nothing here looks at the camera.
	/// </para>
	/// <para>
	/// Two decisions are made once per frame: whether the frame is skipped entirely because a cell has
	/// shrunk to a handful of screen pixels, and whether the per-thing test is worth its own cost. The
	/// second is why <see cref="MinHandlesForCull"/> exists: on a map with a few dozen overlays the extra
	/// comparison per thing costs more than the drawing it avoids.
	/// </para>
	/// <para>
	/// The frame stamp is re-read lazily, so a caller of <c>OverlayDrawer.DrawOverlay</c> outside
	/// <c>DrawAllOverlays</c> still sees current state rather than last frame's.
	/// </para>
	/// </remarks>
	internal static class OverlayCull
	{
		/// <summary>
		/// Below this handle count the per-thing view test is not worth its own cost.
		/// </summary>
		internal const int MinHandlesForCull = 256;

		/// <summary>
		/// An overlay icon is one cell wide, but it is placed at the thing's centre, and a big building's
		/// centre can be a cell or two inside its own rect.
		/// </summary>
		private const int ViewMargin = 2;

		private static int _frame = -1;

		private static CellRect _view;

		private static bool _cullActive;

		private static bool _skipFrame;

		/// <summary>
		/// True when this frame's overlays are skipped wholesale because a cell has shrunk below the
		/// configured screen size.
		/// </summary>
		internal static bool SkipFrame => _skipFrame;

		/// <summary>
		/// Recomputes the frame state. Call once per frame, before any <see cref="InView"/> test.
		/// </summary>
		internal static void BeginFrame(int handleCount)
		{
			var frame = Time.frameCount;
			if (frame == _frame)
				return;
			_frame = frame;

			var driver = Find.CameraDriver;
			if (driver == null)
			{
				_cullActive = false;
				_skipFrame = false;
				return;
			}

			_skipFrame = SkippedByCellSize(driver);
			_cullActive = !_skipFrame && handleCount >= MinHandlesForCull;
			_view = driver.CurrentViewRect.ExpandedBy(ViewMargin);
		}

		/// <summary>
		/// True when the thing's own cell is inside the cached visible rect.
		/// </summary>
		internal static bool InView(Thing thing)
		{
			if (!_cullActive)
				return true;
			return _view.Contains(thing.PositionHeld);
		}

		/// <summary>
		/// Drops the cached frame so the next <see cref="BeginFrame"/> recomputes it.
		/// </summary>
		internal static void Reset()
		{
			_frame = -1;
			_cullActive = false;
			_skipFrame = false;
		}

		private static bool SkippedByCellSize(CameraDriver driver)
		{
			if (driver.ZoomRootSize <= 0f)
				return false;

			// Screen pixels, not world units: the point of the limit is how large an icon reads on the
			// display, and the same world zoom is twice as large on a 2160p screen as on a 1080p one.
			var pixelsPerCell = Screen.height / (2f * driver.ZoomRootSize);
			var limit = YaOptGlobal.Settings.OverlayPixelLimit;

			// Fully zoomed out always counts as small enough. On a high-resolution screen a cell is
			// still well above the threshold at the end of the zoom range, and the option would
			// otherwise never fire there at all.
			var fullyZoomedOut = Screen.height / (2f * driver.config.sizeRange.max);
			return pixelsPerCell <= Mathf.Max(limit, fullyZoomedOut);
		}
	}
}
