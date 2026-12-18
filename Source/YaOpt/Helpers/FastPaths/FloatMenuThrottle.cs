using UnityEngine;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Decides when <see cref="FloatMenuMap"/> rebuilds its option list.
	/// </summary>
	/// <remarks>
	/// A rebuild is not a fixed cost. The flat part is the context construction (two
	/// <c>GenUI.ThingsUnderMouse</c> scans plus the provider sweep over every thing under the cursor),
	/// and the growing part is the options themselves: each one formats its label, allocates the option
	/// and the action closure, and measures the label. A fixed interval therefore makes a menu with
	/// forty options cost proportionally more per second than a menu with five; stretching the interval
	/// with the option count keeps the per-second cost roughly flat up to the cap instead.
	///
	/// The floor is fifteen frames - vanilla's four, stretched to something a player cannot react to -
	/// so a small menu keeps a refresh rate close to the original. The ceiling bounds how long an option
	/// that has just become invalid can stay enabled. That matters less than it sounds: a refresh never
	/// adds or removes entries from the displayed list, it only updates their disabled state, and
	/// choosing an option re-validates it against a freshly built list before it runs.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptFloatMenuThrottle"/>
	public static class FloatMenuThrottle
	{
		/// <summary>The interval a menu refreshes at up to <see cref="FreeOptions"/> options.</summary>
		public const int BaseInterval = 15;

		/// <summary>Option count that fits into the base interval without stretching it.</summary>
		public const int FreeOptions = 8;

		/// <summary>Upper bound on the interval: half a second at 60 FPS.</summary>
		public const int MaxInterval = 30;

		/// <summary>
		/// Replacement for vanilla's <c>frameCount % 4 == 0</c> test in
		/// <see cref="FloatMenuMap.DoWindowContents"/>.
		/// </summary>
		/// <remarks>
		/// The answer is inverted on purpose. Vanilla compiles the test to <c>brfalse</c> against the
		/// remainder, and that branch jumps to the rebuild, so the value consumed by the branch must be
		/// false when the frame should rebuild. Returning "skip?" instead of "rebuild?" therefore lets the
		/// original <c>brfalse</c> stay untouched.
		/// </remarks>
		public static bool SkipRefreshThisFrame(FloatMenuMap menu)
		{
			var optionCount = menu?.options?.Count ?? 0;
			return Time.frameCount % IntervalFor(optionCount) != 0;
		}

		/// <summary>
		/// One extra frame of staleness per option above <see cref="FreeOptions"/>. One rebuild costs
		/// roughly <c>constant + optionCount</c>, so dividing by <c>optionCount + 7</c> keeps the
		/// per-second cost almost flat up to the cap; past it the cost grows with the menu again, which is
		/// the accepted price for never letting a stale option stay clickable for longer than
		/// <see cref="MaxInterval"/> frames.
		/// </summary>
		public static int IntervalFor(int optionCount)
		{
			if (optionCount <= FreeOptions)
				return BaseInterval;

			var interval = BaseInterval + (optionCount - FreeOptions);
			return interval > MaxInterval ? MaxInterval : interval;
		}
	}
}
