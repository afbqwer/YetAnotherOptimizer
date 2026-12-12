using System;
using System.Collections.Generic;
using Verse;

namespace YaOpt.Defines
{
	/// <summary>
	/// How an optimization became unavailable because of another mod.
	/// </summary>
	public enum ConflictKind
	{
		/// <summary>
		/// A known mod or XML conflict. The option is locked off and cannot be enabled.
		/// </summary>
		Ban,

		/// <summary>
		/// A foreign patch was detected on a method the optimization touches. The option defaults to
		/// off but the player may still enable it by hand.
		/// </summary>
		Patch
	}

	public static class CompatibilityDefines
	{
		/// <summary>
		/// Options a specific mod or XML compatibility def locked off.
		/// </summary>
		public static readonly HashSet<string> CachedBannedOptimizations = new HashSet<string>();

		public static readonly Dictionary<string, string> CachedBannedBy = new Dictionary<string, string>();

		/// <summary>Which detector placed each ban, so one detector cannot lift another detector's ban.</summary>
		public static readonly Dictionary<string, string> CachedBanAuthority = new Dictionary<string, string>();

		/// <summary>
		/// Options a detected foreign patch disabled by default. Unlike a ban they can be enabled.
		/// </summary>
		public static readonly HashSet<string> CachedPatchConflicts = new HashSet<string>();

		/// <summary>
		/// Every foreign patch that conflicts with each option, so the settings can list them all.
		/// </summary>
		public static readonly Dictionary<string, List<string>> CachedPatchConflictsBy =
			new Dictionary<string, List<string>>();

		public static readonly HashSet<Type> CachedIgnoredToggleTabCaching = new HashSet<Type>();

		/// <summary>
		/// Locks an option off because of a known mod or XML conflict.
		/// </summary>
		/// <param name="authority">
		/// Which detector placed the ban. <see cref="Unban"/> only lifts a ban this same detector placed, so
		/// two detectors on one option cannot take turns cancelling each other. Null means "XML data or a
		/// one-shot check", and only a null-authority unban can lift it.
		/// </param>
		public static void Ban(string settingId, string reason, string authority = null)
		{
			CachedPatchConflicts.Remove(settingId);
			CachedPatchConflictsBy.Remove(settingId);
			var added = CachedBannedOptimizations.Add(settingId);
			var changed = !CachedBannedBy.TryGetValue(settingId, out var previous) || previous != reason;
			CachedBannedBy[settingId] = reason;
			CachedBanAuthority[settingId] = authority;
			if (added || changed)
				LogConflict(settingId, "banned: " + reason);
			YaOptGlobal.InvalidateMarkers();
		}

		/// <summary>
		/// Clears a hard ban after the external conflict disappears.
		/// </summary>
		/// <returns>True when the option was actually banned by <paramref name="authority"/>.</returns>
		public static bool Unban(string settingId, string authority = null)
		{
			if (!CachedBannedOptimizations.Contains(settingId))
				return false;

			CachedBanAuthority.TryGetValue(settingId, out var placedBy);
			if (placedBy != authority)
				return false;

			CachedBannedOptimizations.Remove(settingId);
			CachedBannedBy.Remove(settingId);
			CachedBanAuthority.Remove(settingId);
			YaOptGlobal.InvalidateMarkers();
			return true;
		}

		/// <summary>
		/// Detector authorities whose ban only restates that a foreign patch is attached. Writing the
		/// foreign switch off removes the patch, and the detector then lifts its own ban on its next pass,
		/// so a ban from one of these is answerable by the compatibility window.
		/// </summary>
		private static readonly HashSet<string> ForeignConflictAuthorities =
			new HashSet<string>(StringComparer.Ordinal)
			{
				"gpp",
				"empty-comp",
				"empty-hediff-comp",
				"verb-tick",
				"world-object-tick"
			};

		/// <summary>
		/// True when the only thing holding an option down is a ban placed because a foreign patch is
		/// attached - the exact kind that a switch write clears.
		/// </summary>
		internal static bool IsForeignConflictBan(string settingId)
		{
			if (string.IsNullOrEmpty(settingId))
				return false;
			if (!CachedBannedOptimizations.Contains(settingId))
				return false;
			if (!CachedBanAuthority.TryGetValue(settingId, out var authority))
				return false;
			return authority != null && ForeignConflictAuthorities.Contains(authority);
		}

		/// <summary>
		/// Removes a patch-conflict marker so an explicit compatibility choice can make the option usable
		/// again. A hard ban is never cleared here: it answers a different question.
		/// </summary>
		internal static void ClearPatchConflict(string settingId)
		{
			if (CachedBannedOptimizations.Contains(settingId))
				return;

			var removed = CachedPatchConflicts.Remove(settingId);
			removed |= CachedPatchConflictsBy.Remove(settingId);
			YaOptMod.Instance?.Settings?.ClearPatchConflictDefault(settingId);
			if (removed)
				YaOptGlobal.InvalidateMarkers();
		}

		/// <summary>
		/// Disables an option by default because a foreign patch was detected. The player can still
		/// enable it; the settings remember that decision.
		/// </summary>
		/// <returns>True when the conflict was recorded for the first time this session.</returns>
		public static bool PatchConflict(string settingId, string reason)
		{
			// A hard ban always wins: never downgrade it to an enableable default.
			if (CachedBannedOptimizations.Contains(settingId))
				return false;

			var added = CachedPatchConflicts.Add(settingId);
			var addedReason = AddConflictReason(settingId, reason);
			if (added || addedReason)
				LogConflict(settingId, reason);
			YaOptMod.Instance?.Settings?.ApplyPatchConflictDefault(settingId);
			YaOptGlobal.InvalidateMarkers();
			return added;
		}

		/// <summary>
		/// Records every conflicting patch for the option so the settings can list them all.
		/// </summary>
		/// <returns>True when the option was recorded as conflicted for the first time this session.</returns>
		public static bool PatchConflict(string settingId, IReadOnlyList<string> reasons)
		{
			if (CachedBannedOptimizations.Contains(settingId))
				return false;
			if (reasons == null || reasons.Count == 0)
				return false;

			var added = CachedPatchConflicts.Add(settingId);
			var addedReason = false;
			for (var i = 0; i < reasons.Count; i++)
				addedReason |= AddConflictReason(settingId, reasons[i]);
			if (addedReason)
				LogConflict(settingId, string.Join("; ", reasons));
			YaOptMod.Instance?.Settings?.ApplyPatchConflictDefault(settingId);
			YaOptGlobal.InvalidateMarkers();
			return added;
		}

		private static bool AddConflictReason(string settingId, string reason)
		{
			if (string.IsNullOrEmpty(reason))
				return false;

			if (!CachedPatchConflictsBy.TryGetValue(settingId, out var list))
			{
				list = new List<string>();
				CachedPatchConflictsBy[settingId] = list;
			}

			if (list.Contains(reason))
				return false;
			list.Add(reason);
			return true;
		}

		private static void LogConflict(string settingId, string reason)
		{
			YaOptMod.Warning("Conflict: " + settingId + ": " + reason);
		}

		/// <summary>
		/// Returns whether an option has an active conflict. Allocation free; used by the per-frame
		/// label marker.
		/// </summary>
		public static bool TryGetConflict(string settingId, out ConflictKind kind)
		{
			if (CachedBannedOptimizations.Contains(settingId))
			{
				kind = ConflictKind.Ban;
				return true;
			}

			if (CachedPatchConflicts.Contains(settingId))
			{
				kind = ConflictKind.Patch;
				return true;
			}

			kind = ConflictKind.Ban;
			return false;
		}

		/// <summary>
		/// Returns the active conflict for an option together with every recorded reason.
		/// </summary>
		public static bool TryGetConflict(string settingId, out ConflictKind kind,
			out IReadOnlyList<string> reasons)
		{
			if (CachedBannedOptimizations.Contains(settingId))
			{
				kind = ConflictKind.Ban;
				var reason = CachedBannedBy.TryGetValue(settingId, out var stored) ? stored : string.Empty;
				reasons = new[] { reason };
				return true;
			}

			if (CachedPatchConflicts.Contains(settingId))
			{
				kind = ConflictKind.Patch;
				reasons = CachedPatchConflictsBy.TryGetValue(settingId, out var list) && list.Count > 0
					? list
					: Array.Empty<string>();
				return true;
			}

			kind = ConflictKind.Ban;
			reasons = Array.Empty<string>();
			return false;
		}

		public static void Load()
		{
			foreach (var def in DefDatabase<CompatibilityDef>.AllDefs)
			{
				var owner = def.modContentPack.Name;

				try
				{
					def.Cache();
				}
				catch (Exception e)
				{
					YaOptMod.Error($"Error when parsing CompatibilityDef {def.defName} from {owner}. " +
								   $"{e.ToStringSafe()}");
				}
			}
		}
	}
}