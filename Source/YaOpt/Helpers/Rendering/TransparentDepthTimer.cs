#if YAOPT_RENDER_PROBE
using System.Diagnostics;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Times the sort call inside <c>TransparentDepthOrder.Compute</c> and nothing else.
	/// </summary>
	/// <remarks>
	/// The stage is O(n) filtering plus O(k) key building plus O(k log k) sorting, and a profiler
	/// scope over the whole method cannot tell those apart. The sort is called once per frame, so a
	/// timestamp pair around it costs nothing; timing the key building per command would cost more
	/// than the work being measured.
	///
	/// Measured at 35-46µs against a stage of 530-600µs, which is why the sort stopped being the
	/// place to look: the radix replacement did its job and what remains is per-command pointer
	/// chasing.
	/// </remarks>
	internal static class TransparentDepthTimer
	{
		private static long _started;

		public static long Ticks;

		public static int Frames;

		/// <summary>
		/// Emitted immediately before the sort call. A void call with no arguments leaves the
		/// arguments already on the evaluation stack untouched, so this is verifier-safe.
		/// </summary>
		public static void Begin()
		{
			_started = Stopwatch.GetTimestamp();
		}

		public static void End()
		{
			Ticks += Stopwatch.GetTimestamp() - _started;
			Frames++;
		}

		public static void Reset()
		{
			Ticks = 0L;
			Frames = 0;
		}
	}
}
#endif
