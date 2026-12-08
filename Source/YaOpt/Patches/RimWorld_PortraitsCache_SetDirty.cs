using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Collapses repeated <c>PortraitsCache.SetDirty</c> calls for one pawn inside one frame.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>SetDirty</c> walks every parameter set's dictionary and flags the pawn's portrait in each.
	/// Nothing in it is incremental, so a second call in the same frame repeats the whole walk to set a
	/// flag that is already set. Vanilla calls it on appearance and health changes; mods that call it
	/// from a per-frame path are the reason this is worth collapsing.
	/// </para>
	/// <para>
	/// Skipping the repeat is observationally identical: a parameter set created later in the same frame
	/// renders its portrait on creation, so it cannot be left stale by a mark that never happened.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptPortraitSetDirtyDedup"/>
	[HarmonyPatch(typeof(PortraitsCache), nameof(PortraitsCache.SetDirty))]
	internal static class RimWorld_PortraitsCache_SetDirty
	{
		private static bool _warnedConflict;

		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || !settings.OptPortraitSetDirtyDedup.Enabled)
				return false;

			var target = AccessTools.Method(typeof(PortraitsCache), nameof(PortraitsCache.SetDirty));
			if (target == null)
				return false;

			var conflicts = new List<string>(1);
			PatchConflictGuard.CollectForeignSkippedByPrefix(target, Priority.Normal, conflicts);
			if (conflicts.Count != 0)
			{
				if (!_warnedConflict)
				{
					_warnedConflict = true;
					YaOptMod.Warning("Portrait dirty deduplication declined, a foreign patch would be " +
						"skipped by it: " + string.Join("; ", conflicts));
				}
				return false;
			}

			PortraitDirtyStamp.Reset();
			return true;
		}

		static bool Prefix(Pawn pawn)
		{
			return PortraitDirtyStamp.MarkOnce(pawn, Time.frameCount);
		}
	}
}
