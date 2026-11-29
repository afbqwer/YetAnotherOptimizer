using System.Diagnostics;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Low-overhead timing for the startup phases the XML probe does not cover.
	/// </summary>
	/// <remarks>
	/// Callers capture <see cref="Now" /> before the phase and pass it to <see cref="Report" />. The
	/// log line is only built while debug logging is enabled, so a normal session pays just one
	/// timestamp read per instrumented phase.
	/// </remarks>
	internal static class StartupTiming
	{
		internal static long Now()
		{
			return Stopwatch.GetTimestamp();
		}

		internal static void Report(string name, long start)
		{
			if (!YaOptGlobal.IsDebug)
				return;

			var elapsed = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
			YaOptMod.Debug($"[Startup] {name}: {elapsed:F1} ms");
		}
	}
}
