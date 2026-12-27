using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Single entry point for the BCL collection <c>_version</c> counters used as cache invalidation keys.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>Krafs.Publicizer</c> covers Assembly-CSharp, not System.Private.CoreLib, so the private
	/// <see cref="List{T}"/> and <see cref="HashSet{T}"/> <c>_version</c> fields cannot be read through the
	/// publicized reference. <see cref="UnsafeAccessorAttribute"/> compiles a field read into the same direct
	/// field access a publicized field gets, without a delegate hop, but a missing field only fails when the
	/// accessor is first called. Every caller therefore gates on <see cref="ResolveList"/> or
	/// <see cref="ResolveSet"/> before reading.
	/// </para>
	/// <para>
	/// The probes are cached and never throw. A false answer means the runtime layout did not match, and the
	/// caller must keep its vanilla path instead of serving stale cached data. All <c>_version</c> users in
	/// the mod share this one probe, so they agree on one answer for the session.
	/// </para>
	/// </remarks>
	internal static class CollectionVersion
	{
		/// <summary>Suffix appended to an option's name key for the skip reason this class writes.</summary>
		private const string SkippedKeySuffix = ".Skipped";

		/// <summary>
		/// Plain text used when the probe runs before the language database is loaded (mod construction).
		/// </summary>
		private const string FallbackReason =
			"The collection version counter could not be verified in this runtime; vanilla behavior is kept this session.";

		private static bool _listProbed;

		private static bool _listSupported;

		private static bool _setProbed;

		private static bool _setSupported;

		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
		internal static extern ref int ListVersion<T>(List<T> list);

		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
		internal static extern ref int SetVersion<T>(HashSet<T> set);

		/// <summary>
		/// Proves <c>List&lt;T&gt;._version</c> is readable and advances on mutation.
		/// </summary>
		internal static bool ResolveList()
		{
			if (_listProbed)
				return _listSupported;
			_listProbed = true;

			try
			{
				var list = new List<object>();
				var before = ListVersion(list);
				list.Add(null);
				_listSupported = ListVersion(list) != before;
			}
			catch (Exception)
			{
				_listSupported = false;
			}
			return _listSupported;
		}

		/// <summary>
		/// Proves <c>HashSet&lt;T&gt;._version</c> is readable and advances on insertion.
		/// </summary>
		internal static bool ResolveSet()
		{
			if (_setProbed)
				return _setSupported;
			_setProbed = true;

			try
			{
				var set = new HashSet<object>();
				var before = SetVersion(set);
				set.Add(null);
				_setSupported = SetVersion(set) != before;
			}
			catch (Exception)
			{
				_setSupported = false;
			}
			return _setSupported;
		}

		/// <summary>
		/// Shared <c>Prepare()</c> gate for a patch whose install depends on the collection version
		/// counters: returns the option state when the counters are readable, otherwise logs the failed
		/// stage and mirrors the reason into the option's settings row so an enabled option is not
		/// reported as active while vanilla behavior stays in place. Pass <c>null</c> for
		/// <paramref name="option"/> when the patch is one sub-path of a shared option and only the log
		/// line should name the failure.
		/// </summary>
		internal static bool PrepareOption(OptimizationOption option, bool optionEnabled, string feature,
			bool requireSet = false)
		{
			if (!optionEnabled)
			{
				if (option != null)
					ClearSkipReason(option, ReasonFor(option));
				return false;
			}

			if (ResolveList() && (!requireSet || ResolveSet()))
			{
				if (option != null)
					ClearSkipReason(option, ReasonFor(option));
				return true;
			}

			YaOptMod.Warning(feature + ": the collection version counter (List<T>._version" +
				(requireSet ? " / HashSet<T>._version" : string.Empty) +
				") could not be verified; vanilla behavior is kept this session.");
			if (option == null)
				return false;

			var reason = ReasonFor(option);
			if (option.RuntimeSkipReason != reason)
			{
				option.RuntimeSkipReason = reason;
				YaOptGlobal.InvalidateMarkers();
			}
			return false;
		}

		/// <summary>
		/// Resolves the option's <c>.Skipped</c> reason text. Falls back to plain text when the language
		/// database is not loaded yet, which is the case for the startup patch pass.
		/// </summary>
		private static string ReasonFor(OptimizationOption option)
		{
			if (option == null || LanguageDatabase.activeLanguage == null || string.IsNullOrEmpty(option.Name))
				return FallbackReason;

			return (option.Name + SkippedKeySuffix).Translate().ToString();
		}

		/// <summary>
		/// Clears a skip reason this class wrote once the option is off or the probe passes, without
		/// touching a note another detector owns.
		/// </summary>
		private static void ClearSkipReason(OptimizationOption option, string reason)
		{
			if (option.RuntimeSkipReason.Length == 0 ||
				(option.RuntimeSkipReason != reason && option.RuntimeSkipReason != FallbackReason))
				return;

			option.RuntimeSkipReason = string.Empty;
			YaOptGlobal.InvalidateMarkers();
		}
	}
}
