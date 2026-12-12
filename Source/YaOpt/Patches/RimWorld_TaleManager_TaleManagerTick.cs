using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Gates the per-tick <see cref="TaleManager.RemoveExpiredTales"/> scan behind the earliest due tick.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The Prefix asks <see cref="TaleExpiryGate"/> whether any eligible tale has reached its expiry tick.
	/// Before that tick the vanilla scan cannot remove anything (see the helper's equivalence note), so
	/// the round is skipped. When the gate opens, the unmodified vanilla body runs; the Postfix then
	/// rebuilds the next due tick from the list vanilla left behind.
	/// </para>
	/// <para>
	/// GPP only attaches a timing probe to <c>TaleManagerTick</c> (<c>GppTicks.cs:872</c>) and changes no
	/// behavior; this prefix/postfix coexist with it. Pure prefix/postfix — no transpiler, and no
	/// <c>Rand</c> value is consumed on either side.
	/// </para>
	/// <para>
	/// The hand-off between the two functions is a pair of private static fields, not <c>__state</c>.
	/// GPP's <c>PreTale</c>/<c>PostTale</c> on the same method are declared as
	/// <c>void PreTale(out long __state)</c> / <c>void PostTale(long __state)</c>
	/// (<c>GppTicks.cs:2427-2435</c>), and Harmony keeps a single <c>__state</c> local per patched method,
	/// so two <c>out long __state</c> pairs write over each other: whichever Prefix runs last owns the
	/// value both pairs then read. That would either feed GPP's stopwatch a count (its Tale row would
	/// report an absurd duration) or hand our Postfix a raw timestamp, which reads as "vanilla ran" on
	/// every skipped round and silently re-arms the gate each tick. Ticks are single-threaded and
	/// <c>TaleManagerTick</c> is not re-entrant, so a static slot carries the same information without
	/// touching the shared local.
	/// </para>
	/// </remarks>
	[HarmonyPatch(typeof(TaleManager), nameof(TaleManager.TaleManagerTick))]
	internal static class RimWorld_TaleManager_TaleManagerTick
	{
		/// <summary>Whether the Prefix let vanilla run this round. Written by Prefix, read by Postfix.</summary>
		private static bool _runThisRound;

		/// <summary>List count before vanilla ran, for the probe's deletion accounting.</summary>
		private static int _beforeThisRound;

		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptTaleExpiryGate.Enabled;
		}

		static bool Prefix(TaleManager __instance)
		{
			if (!YaOptGlobal.Settings.OptTaleExpiryGate.Applied)
			{
				_runThisRound = true;
				return true;
			}

			var before = __instance.AllTalesListForReading.Count;
			var run = TaleExpiryGate.ShouldRun(__instance, Find.TickManager.TicksAbs);

			_beforeThisRound = before;
			_runThisRound = run;

#if YAOPT_TALE_PROBE
			TaleExpiryProbe.RecordDecision(run, __instance);
#endif

			return run;
		}

		static void Postfix(TaleManager __instance)
		{
			if (!YaOptGlobal.Settings.OptTaleExpiryGate.Applied)
				return;

			var after = __instance.AllTalesListForReading.Count;
#if YAOPT_TALE_PROBE
			TaleExpiryProbe.RecordDeletions(_runThisRound, _beforeThisRound, after);
#endif

			if (!_runThisRound)
				return;

			TaleExpiryGate.OnTickPassed(__instance, Find.TickManager.TicksAbs);
		}
	}
}
