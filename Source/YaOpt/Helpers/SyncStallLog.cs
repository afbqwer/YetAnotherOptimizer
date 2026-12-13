using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Reports main-thread stalls in the engine's synchronizing calls, with the managed caller, so a spike
	/// that the built-in profiler only labels as a feature can be attributed to one call site.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The profiler wraps every feature's capture in one scope, so a wait inside it - a texture batch fence,
	/// a mesh upload retirement, a render thread idle wait, the present - is reported as the feature. This
	/// logs the call that took the time instead, but only when it took long enough to matter, at most a
	/// couple of lines per second.
	/// </para>
	/// <para>
	/// Calls nest - a texture flush runs inside a submit, a submit inside a present - so each thread keeps
	/// its own stack of start times rather than one slot, and every call reports its own duration. The
	/// stack walk and the log line only happen on a slow call, so the cost while everything is healthy is a
	/// timestamp pair per call.
	/// </para>
	/// <para>
	/// The rate limit is kept per label, not per log. One shared budget meant the render thread's present -
	/// which is slow on every frame - spent it before any main-thread stall could report, so the stall that
	/// mattered was the one that never appeared.
	/// </para>
	/// </remarks>
	internal static class SyncStallLog
	{
		private const float Threshold = 4f;

		private const int MaxDepth = 8;

		private static readonly ConcurrentDictionary<string, long> _lastReportByLabel =
			new ConcurrentDictionary<string, long>();

		[ThreadStatic]
		private static long[] _starts;

		[ThreadStatic]
		private static int _depth;

		internal static void Begin()
		{
			var starts = _starts;
			if (starts == null)
			{
				starts = new long[MaxDepth];
				_starts = starts;
			}

			var depth = _depth;
			if (depth < starts.Length)
			{
				starts[depth] = Stopwatch.GetTimestamp();
				_depth = depth + 1;
			}
		}

		internal static void End(string where)
		{
			End(where, null);
		}

		internal static void End(string where, string extra)
		{
			var depth = _depth;
			if (depth == 0)
				return;

			depth--;
			_depth = depth;

			var started = _starts[depth];
			if (started == 0L)
				return;

			_starts[depth] = 0L;
			var elapsed = Stopwatch.GetTimestamp() - started;
			var milliseconds = elapsed * 1000f / Stopwatch.Frequency;
			if (milliseconds < Threshold)
				return;

			if (!TryReport(where))
				return;

			var caller = "<unknown>";
			try
			{
				// Frames: this method, the patch's postfix, the patched method, then its caller.
				var frame = new StackTrace(3, false).GetFrame(0);
				var method = frame?.GetMethod();
				if (method != null)
					caller = $"{method.DeclaringType?.Name}.{method.Name}";
			}
			catch
			{
				// A stack walk is diagnostic only; losing it must not lose the measurement.
			}

			var thread = Thread.CurrentThread;
			YaOptMod.Debug($"sync stall: {where} took {milliseconds:F1} ms on " +
				$"{thread.Name ?? ("thread " + thread.ManagedThreadId)}, called from {caller}" +
				(extra ?? string.Empty) + QueueLockWatch.Describe());
		}

		/// <summary>
		/// One line per label per half second. The check and the write are one atomic step on the label's
		/// slot, so a reader either reports once or not at all, never twice.
		/// </summary>
		private static bool TryReport(string where)
		{
			var now = Stopwatch.GetTimestamp();
			var window = Stopwatch.Frequency / 2;
			var stored = _lastReportByLabel.AddOrUpdate(
				where,
				now,
				(_, last) => now - last >= window ? now : last);
			return stored == now;
		}
	}
}
