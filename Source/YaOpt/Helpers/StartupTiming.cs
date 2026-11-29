using System;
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
		private static readonly DateTime? ProcessStart = ReadProcessStart();
		private static readonly long ModLoadStart = Stopwatch.GetTimestamp();
		private static bool _mainMenuReported;

		internal static long Now()
		{
			return Stopwatch.GetTimestamp();
		}

		internal static void Report(string name, long start)
		{
			if (!YaOptGlobal.IsDebug)
				return;

			YaOptMod.Debug($"[Startup] {name}: {ElapsedMs(start):F1} ms");
		}

		/// <summary>
		/// Logs the total startup time once, when the main menu is first drawn.
		/// </summary>
		internal static void ReportMainMenu()
		{
			if (_mainMenuReported)
				return;
			_mainMenuReported = true;

			if (!YaOptGlobal.IsDebug)
				return;

			YaOptMod.Debug("[Startup] ===== main menu reached =====");
			if (ProcessStart.HasValue)
				YaOptMod.Debug(
					$"[Startup] total since process start: {(DateTime.Now - ProcessStart.Value).TotalMilliseconds:F0} ms");
			YaOptMod.Debug($"[Startup] total since YaOpt mod load: {ElapsedMs(ModLoadStart):F0} ms");
		}

		private static double ElapsedMs(long start)
		{
			return (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
		}

		private static DateTime? ReadProcessStart()
		{
			try
			{
				using var process = Process.GetCurrentProcess();
				return process.StartTime;
			}
			catch (Exception)
			{
				// Process start time is unavailable on some locked-down environments.
				return null;
			}
		}
	}
}
