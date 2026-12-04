using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Folds the two per-tick date computations in <c>RitualObligationTrigger_Date.Tick</c>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla calls <c>CurrentTickRelative</c> and <c>OccursOnTick</c> and compares the results. Both
	/// add the same longitude-derived time-zone offset, so the offset cancels out of the comparison.
	/// Each call reads <c>Find.AnyPlayerHomeMap</c>, the home tile longitude and the time-zone table;
	/// the replacement computes the same two values with one modulo and one integer multiply.
	/// </para>
	/// <para>
	/// The comparison is unchanged: <c>(a + offset) == (b + offset)</c> is exactly <c>a == b</c> for the
	/// two bounded non-negative values involved, and both calls see the same home map because they are
	/// adjacent in one tick. The patch declines when a foreign transpiler already rewrites this method,
	/// and on any unexpected IL shape it returns the untouched instruction list.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptIdeoCheck"/>
	[HarmonyPatch(typeof(RitualObligationTrigger_Date))]
	[HarmonyPatch(nameof(RitualObligationTrigger_Date.Tick))]
	internal static class RimWorld_RitualObligationTrigger_Date_Tick
	{
		private static bool _warnedShape;

		private static bool _logged;

		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || !settings.OptIdeoCheck.Enabled)
				return false;

			var tick = AccessTools.Method(typeof(RitualObligationTrigger_Date),
				nameof(RitualObligationTrigger_Date.Tick));
			if (tick == null)
				return false;

			// The other mods that already fold this method are correct and complete; stacking a second
			// transpiler on the same two calls would only make the result depend on patch order.
			var foreign = new List<string>(1);
			PatchConflictGuard.CollectForeignTranspilers(tick, foreign);
			if (foreign.Count != 0)
				return false;

			if (!_logged)
			{
				_logged = true;
				YaOptMod.Log("Date ritual tick folding active: CurrentTickRelative/OccursOnTick " +
					"replaced with their offset-free forms (the time-zone offset cancels in the comparison).");
			}
			return true;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var list = new List<CodeInstruction>(instructions);
			var now = AccessTools.Method(typeof(RitualObligationTrigger_Date),
				nameof(RitualObligationTrigger_Date.CurrentTickRelative));
			var day = AccessTools.Method(typeof(RitualObligationTrigger_Date),
				nameof(RitualObligationTrigger_Date.OccursOnTick));
			if (now == null || day == null)
				return list;

			var nowIndex = -1;
			var dayIndex = -1;
			var nowCount = 0;
			var dayCount = 0;
			for (var i = 0; i < list.Count; i++)
			{
				var instruction = list[i];
				// Vanilla emits `call` on `this`; a changed opcode means the shape is not the one this
				// replacement was validated against.
				if (instruction.opcode != OpCodes.Call || !(instruction.operand is MethodInfo method))
					continue;
				if (method == now)
				{
					nowCount++;
					nowIndex = i;
				}
				else if (method == day)
				{
					dayCount++;
					dayIndex = i;
				}
			}

			// Each call must be preceded by `ldarg.0` so the static replacement keeps the stack balanced
			// with its single instance argument.
			if (nowCount != 1 || dayCount != 1 ||
				!IsThisPush(list, nowIndex - 1) || !IsThisPush(list, dayIndex - 1))
			{
				if (!_warnedShape)
				{
					_warnedShape = true;
					YaOptMod.Warning("Date ritual tick folding: unexpected IL shape (CurrentTickRelative=" +
						nowCount + ", OccursOnTick=" + dayCount + "); the vanilla body is kept.");
				}
				return list;
			}

			var foldedNow = AccessTools.Method(typeof(RimWorld_RitualObligationTrigger_Date_Tick),
				nameof(Now));
			var foldedDay = AccessTools.Method(typeof(RimWorld_RitualObligationTrigger_Date_Tick),
				nameof(Day));
			if (foldedNow == null || foldedDay == null)
				return list;

			// Operand-only replacement: labels and exception blocks stay on their instructions.
			list[nowIndex].operand = foldedNow;
			list[dayIndex].operand = foldedDay;
			return list;
		}

		private static bool IsThisPush(List<CodeInstruction> instructions, int index)
		{
			return index >= 0 && instructions[index].opcode == OpCodes.Ldarg_0;
		}

		/// <summary>Offset-free form of <c>CurrentTickRelative</c>; the offset cancels in the comparison.</summary>
		internal static int Now(RitualObligationTrigger_Date trigger)
		{
			return GenTicks.TicksAbs % 3600000;
		}

		/// <summary>Offset-free form of <c>OccursOnTick</c>; the offset cancels in the comparison.</summary>
		internal static int Day(RitualObligationTrigger_Date trigger)
		{
			return trigger.triggerDaysSinceStartOfYear * 60000;
		}
	}
}
