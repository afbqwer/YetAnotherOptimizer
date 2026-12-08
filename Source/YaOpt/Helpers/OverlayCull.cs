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
	/// Two decisions are made once per frame: whether the frame is skipped entirely because the camera is
	/// far enough out that an icon covers less than a pixel, and whether the per-thing test is worth its
	/// own cost. The second is why <see cref="MinHandlesForCull"/> exists: on a map with a few dozen
	/// overlays the extra comparison per thing costs more than the drawing it avoids.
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
		/// True when this frame's overlays are skipped wholesale because the camera is zoomed out past
		/// the configured limit.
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

			_skipFrame = SkippedByZoom(driver);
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

		private static bool SkippedByZoom(CameraDriver driver)
		{
			switch (YaOptGlobal.Settings?.OverlayZoomLimit ?? 0)
			{
				case 1:
					return driver.CurrentZoom >= CameraZoomRange.Furthest;
				case 2:
					return driver.CurrentZoom >= CameraZoomRange.Far;
				default:
					return false;
			}
		}
	}
}
