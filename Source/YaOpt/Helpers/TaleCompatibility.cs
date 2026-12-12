using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using YaOpt.Defines;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Stands each of the three Tale options down when another mod short-circuits or rewrites a Tale
	/// method that option patched.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The collector is <see cref="PatchConflictGuard.CollectForeignConflicts"/> with
	/// <c>includeAll: false</c>. Its rule (PatchConflictGuard.cs 38-67) is: every foreign transpiler
	/// counts, and a foreign prefix counts only when it can skip the original body, i.e. it returns
	/// <c>bool</c> and sits at or below Normal priority. Void prefixes, postfixes and finalizers are
	/// never collected. GPP is exactly that shape on all six targets — <c>PreIn</c> (800, void) plus the
	/// <c>FinIn</c> finalizer on <c>GetLatestTale</c>, <c>PreTale</c>/<c>PostTale</c> on
	/// <c>TaleManagerTick</c>, <c>TBump</c>/<c>TdGrowBump</c> (800, void) and the <c>Bump</c>/
	/// <c>TdGrowVal</c> postfixes on <c>Add</c>/<c>RemoveTale</c>/<c>ExposeData</c> — so GPP never
	/// stands a Tale option down. That is intended: GPP only measures these methods.
	/// </para>
	/// <para>
	/// <c>TaleManagerTick</c> must not be routed through
	/// <see cref="PatchConflictGuard.CollectForeignSkippedByPrefix"/>: that collector applies no
	/// return-type filter, so GPP's <c>void PreTale</c> at Normal priority would read as a conflict and
	/// would hard-ban the expiry gate that in fact coexists with it.
	/// </para>
	/// <para>
	/// Each option records the reason it applied and only lifts a ban it placed itself, the same pattern
	/// as <see cref="EmptyCompTickCompatibility"/>. A ban closes the option through
	/// <see cref="OptimizationOption.Enabled"/>, so the next patch pass leaves those patches uninstalled;
	/// <see cref="CompatibilityDefines.Ban"/> also carries the reason to the settings row, and
	/// <see cref="CompatibilityDefines.Unban"/> re-enables the option once the foreign patch is gone.
	/// </para>
	/// </remarks>
	internal static class TaleCompatibility
	{
		private const string Authority = "tale-foreign-patch";

		private const string IndexId = nameof(YaOptSettings.OptTaleIndex);
		private const string ExpiryId = nameof(YaOptSettings.OptTaleExpiryGate);
		private const string CullId = nameof(YaOptSettings.OptTaleCullWatermark);

		/// <summary>What this pass decided for one option, so a repeated pass stays silent.</summary>
		private sealed class AppliedState
		{
			internal bool Banned;
			internal string Reason;
		}

		private static readonly AppliedState _index = new AppliedState();
		private static readonly AppliedState _expiry = new AppliedState();
		private static readonly AppliedState _cull = new AppliedState();

		private static MethodBase _latestTale;
		private static MethodBase _add;
		private static MethodBase _removeTale;
		private static MethodBase _exposeData;
		private static MethodBase _tick;
		private static MethodBase _cullUnused;

		/// <summary>
		/// Re-reads the patch tables and bans or unbans the three Tale options.
		/// </summary>
		/// <returns>True when an option was newly banned or unbanned, i.e. a re-patch is required.</returns>
		internal static bool Refresh()
		{
			if (YaOptMod.Instance == null)
				return false;

			ResolveTargets();

			// Every option is checked against the targets it actually patches, so a conflict on one
			// method does not silently disable an unrelated Tale option.
			var changed = Apply(IndexId, _index, Gather(_latestTale, _add, _removeTale, _exposeData));
			changed |= Apply(ExpiryId, _expiry, Gather(_tick, _add, _removeTale, _exposeData));
			changed |= Apply(CullId, _cull, Gather(_cullUnused, _add, _exposeData));
			return changed;
		}

		private static List<string> Gather(params MethodBase[] targets)
		{
			var reasons = new List<string>();
			for (var i = 0; i < targets.Length; i++)
			{
				// A target that does not resolve means the vanilla method is gone; that is a patching
				// failure reported elsewhere, not a foreign-patch conflict.
				if (targets[i] == null)
					continue;
				PatchConflictGuard.CollectForeignConflicts(targets[i], false, reasons);
			}
			return reasons;
		}

		private static bool Apply(string settingId, AppliedState state, List<string> reasons)
		{
			if (reasons.Count == 0)
			{
				if (!state.Banned)
					return false;

				state.Banned = false;
				state.Reason = null;
				return CompatibilityDefines.Unban(settingId, Authority);
			}

			var reason = string.Join("; ", reasons);
			if (state.Banned && state.Reason == reason)
				return false;

			CompatibilityDefines.Ban(settingId, reason, Authority);
			state.Banned = true;
			state.Reason = reason;
			return true;
		}

		private static void ResolveTargets()
		{
			if (_latestTale == null)
				_latestTale = AccessTools.Method(typeof(TaleManager), nameof(TaleManager.GetLatestTale));
			if (_add == null)
				_add = AccessTools.Method(typeof(TaleManager), nameof(TaleManager.Add));
			if (_removeTale == null)
				_removeTale = AccessTools.Method(typeof(TaleManager), nameof(TaleManager.RemoveTale));
			if (_exposeData == null)
				_exposeData = AccessTools.Method(typeof(TaleManager), nameof(TaleManager.ExposeData));
			if (_tick == null)
				_tick = AccessTools.Method(typeof(TaleManager), nameof(TaleManager.TaleManagerTick));
			if (_cullUnused == null)
				_cullUnused = AccessTools.Method(typeof(TaleManager), nameof(TaleManager.CheckCullUnusedVolatileTales));
		}
	}
}
