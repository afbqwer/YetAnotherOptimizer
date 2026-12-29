using System;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Writes and clears the <see cref="OptimizationOption.RuntimeSkipReason"/> owned by one detector.
	/// </summary>
	/// <remarks>
	/// Each detector remembers the exact string it wrote and only clears (or replaces) that string, so a
	/// note written by another detector, such as the duplicate-capability resolver, is never clobbered.
	/// The translated text follows the option's <c>.Skipped</c> language key; when the language database
	/// is not ready yet the English fallback is written instead.
	/// </remarks>
	internal static class RuntimeSkipNote
	{
		private const string Suffix = ".Skipped";

		internal static string Resolve(OptimizationOption option, string fallback)
		{
			if (option == null || LanguageDatabase.activeLanguage == null || string.IsNullOrEmpty(option.Name))
				return fallback;

			try
			{
				return (option.Name + Suffix).Translate().ToString();
			}
			catch (Exception)
			{
				return fallback;
			}
		}

		internal static void Apply(OptimizationOption option, bool active, ref string appliedNote, string fallback)
		{
			if (option == null)
				return;

			if (active)
			{
				if (!string.IsNullOrEmpty(appliedNote) && option.RuntimeSkipReason == appliedNote)
				{
					option.RuntimeSkipReason = string.Empty;
					YaOptGlobal.InvalidateMarkers();
				}
				appliedNote = null;
				return;
			}

			if (!option.Enabled)
			{
				if (!string.IsNullOrEmpty(appliedNote) && option.RuntimeSkipReason == appliedNote)
				{
					option.RuntimeSkipReason = string.Empty;
					YaOptGlobal.InvalidateMarkers();
				}
				appliedNote = null;
				return;
			}

			var previous = appliedNote;
			var reason = Resolve(option, fallback);
			if (option.RuntimeSkipReason.Length == 0 || option.RuntimeSkipReason == previous)
			{
				if (option.RuntimeSkipReason != reason)
				{
					option.RuntimeSkipReason = reason;
					YaOptGlobal.InvalidateMarkers();
				}
			}
			appliedNote = reason;
		}
	}
}