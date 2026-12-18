using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Reports how long the graphics queue mutex was held, by whom, and how much of each lock entry was
	/// spent waiting to acquire it instead of working under it.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>GraphicsDevice</c> guards the graphics queue with a single monitor, and every path that touches
	/// the queue takes it: a submit, a device-idle wait, and the frame's own submit-and-present. The present
	/// runs inside that monitor, so while a frame waits for its image to reach the screen the mutex is
	/// unavailable, and a submit raised from the main thread in that window pays the rest of it. Measured
	/// from the call site that is indistinguishable from "the GPU was slow", which is why the owner and the
	/// split matter more than the total.
	/// </para>
	/// <para>
	/// Every entry is timed twice: total, and the parts recorded while holding the mutex (queue submit,
	/// present, device idle). The difference is the acquisition wait. The holder is published as well, so a
	/// waiter that reports a stall can name the call that was holding it and what that call was doing.
	/// </para>
	/// <para>
	/// Measurement only: two timestamp reads per entry, and the line is written only for an entry over
	/// <see cref="Threshold"/>, at most twice a second.
	/// </para>
	/// </remarks>
	/// <seealso cref="SyncStallLog"/>
	internal static class QueueLockWatch
	{
		private const float Threshold = 4f;

		/// <summary>
		/// One line per entry per half second. The budget is per label: the frame's own present is slow on
		/// every frame, and a single shared budget let it spend the whole allowance, so a submit that waited
		/// behind it never got reported - which is exactly the line this probe exists to produce.
		/// </summary>
		private static readonly ConcurrentDictionary<string, long> _lastReportByLabel =
			new ConcurrentDictionary<string, long>();

		/// <summary>
		/// The lock holder, published for waiters. Only the thread holding the mutex writes these, and it
		/// writes them before it enters and after it leaves, so a reader sees either no holder or a real
		/// one - maybe a stale label for one frame, which the age it is printed with makes obvious.
		/// </summary>
		private static volatile string _holderLabel = string.Empty;

		private static volatile string _holderThreadName = string.Empty;

		private static volatile string _stageLabel = string.Empty;

		private static long _holderSince;

		private static long _stageSince;

		private static int _holderThread = -1;

		[ThreadStatic]
		private static int _depth;

		[ThreadStatic]
		private static long _outerStart;

		[ThreadStatic]
		private static long _segmentStart;

		[ThreadStatic]
		private static long _insideTicks;

		[ThreadStatic]
		private static string _largestLabel;

		[ThreadStatic]
		private static long _largestTicks;

		[ThreadStatic]
		private static string _seenHolder;

		[ThreadStatic]
		private static string _seenHolderName;

		[ThreadStatic]
		private static string _seenStage;

		[ThreadStatic]
		private static float _seenHeldMs;

		[ThreadStatic]
		private static float _seenStageMs;

		/// <summary>
		/// Opens one entry into the queue mutex. A second entry on the same thread - a submit made while
		/// holding it, which is re-entrant and cannot wait - is measured as a part of the first instead of
		/// being reported on its own.
		/// </summary>
		internal static void LockedBegin(string label)
		{
			if (_depth > 0)
			{
				// A submit made while this thread already holds the mutex re-enters it and cannot wait, so
				// there is nothing to time: the parts it makes are already charged to the enclosing entry.
				_depth++;
				return;
			}

			_depth = 1;
			_outerStart = Stopwatch.GetTimestamp();
			_insideTicks = 0L;
			_largestLabel = null;
			_largestTicks = 0L;
			_seenHolder = null;
			_seenHolderName = null;
			_seenStage = null;
			_seenHeldMs = 0f;
			_seenStageMs = 0f;

			var thread = Environment.CurrentManagedThreadId;
			var holder = _holderLabel;
			if (holder.Length != 0 && _holderThread != thread)
			{
				_seenHolder = holder;
				_seenHolderName = _holderThreadName;
				_seenHeldMs = Elapsed(_holderSince);
				var stage = _stageLabel;
				if (stage.Length != 0)
				{
					_seenStage = stage;
					_seenStageMs = Elapsed(_stageSince);
				}
			}

			_holderLabel = label;
			_holderSince = _outerStart;
			_holderThread = thread;
			_holderThreadName = ThreadName(Thread.CurrentThread);
			_stageLabel = string.Empty;
		}

		internal static void LockedEnd(string label)
		{
			if (_depth == 0)
				return;

			if (_depth > 1)
			{
				_depth--;
				return;
			}

			_depth = 0;
			_holderLabel = string.Empty;
			_stageLabel = string.Empty;
			_holderThread = -1;

			var total = Elapsed(_outerStart);
			if (total < Threshold)
				return;

			var inside = _insideTicks * 1000f / Stopwatch.Frequency;
			var waited = total - inside;
			var text = $"sync lock: {label} {total:F1} ms on {ThreadName(Thread.CurrentThread)}, " +
				$"inside {inside:F1} ms ({Largest()}), waited {waited:F1} ms";
			if (_seenHolder != null)
			{
				var name = _seenHolderName;
				if (string.IsNullOrEmpty(name))
					name = "another thread";
				text += $", blocked behind {_seenHolder} ({name}) for {_seenHeldMs:F1} ms";
				if (_seenStage != null)
					text += $" in {_seenStage} {_seenStageMs:F1} ms";
			}

			if (TryReport(label))
				YaOptMod.Debug(text);
		}

		/// <summary>
		/// Opens one call that runs while the mutex is held. Only the parts recorded inside a lock entry are
		/// charged to it; a call that runs outside one - the device idle wait during teardown - is not.
		/// </summary>
		internal static void SegmentBegin(string label)
		{
			if (_depth == 0)
				return;

			_segmentStart = Stopwatch.GetTimestamp();
			if (_holderThread == Environment.CurrentManagedThreadId)
			{
				_stageLabel = label;
				_stageSince = _segmentStart;
			}
		}

		internal static void SegmentEnd(string label)
		{
			if (_depth == 0)
				return;

			AddInside(label, Stopwatch.GetTimestamp() - _segmentStart);
			if (_holderThread == Environment.CurrentManagedThreadId)
				_stageLabel = string.Empty;
		}

		/// <summary>
		/// What another thread is doing with the mutex right now, for a stall line printed by
		/// <see cref="SyncStallLog"/>. Empty when this thread is the holder, or when nobody is.
		/// </summary>
		internal static string Describe()
		{
			var holder = _holderLabel;
			if (holder.Length == 0 || _holderThread == Environment.CurrentManagedThreadId)
				return string.Empty;

			var text = $", queue locked by {_holderThreadName} in {holder} for {Elapsed(_holderSince):F1} ms";
			var stage = _stageLabel;
			if (stage.Length != 0)
				text += $" ({stage} {Elapsed(_stageSince):F1} ms)";
			return text;
		}

		private static void AddInside(string label, long ticks)
		{
			_insideTicks += ticks;
			if (ticks > _largestTicks)
			{
				_largestTicks = ticks;
				_largestLabel = label;
			}
		}

		private static string Largest()
		{
			if (_largestLabel == null)
				return "nothing timed";
			return $"largest {_largestLabel} {_largestTicks * 1000f / Stopwatch.Frequency:F1} ms";
		}

		private static float Elapsed(long since)
		{
			return (Stopwatch.GetTimestamp() - since) * 1000f / Stopwatch.Frequency;
		}

		private static string ThreadName(Thread thread)
		{
			return thread.Name ?? ("thread " + thread.ManagedThreadId);
		}

		private static bool TryReport(string label)
		{
			var now = Stopwatch.GetTimestamp();
			var window = Stopwatch.Frequency / 2;
			var stored = _lastReportByLabel.AddOrUpdate(
				label,
				now,
				(_, last) => now - last >= window ? now : last);
			return stored == now;
		}
	}
}
