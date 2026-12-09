using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Answers the normal ticker's interval test without an integer divide.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>Thing.DoTick</c> advances <c>tickDelta</c> and then asks
	/// <c>GenTicks.IsTickInterval(UpdateRateTickOffset, num)</c>, which is
	/// <c>(TicksGame + offset) % num == 0</c>. <c>num</c> is a runtime value, so the JIT has to emit
	/// <c>idiv</c> - roughly 20-26 cycles on a current core - for every normal thing on every tick where
	/// <c>tickDelta &lt; num</c>, which is nearly all of them. Nothing else in the method costs that much.
	/// </para>
	/// <para>
	/// The remainder is answered instead with Lemire's reciprocal: the product of the dividend and
	/// <c>floor(2^64 / period) + 1</c> stays below that reciprocal exactly when the period divides the
	/// dividend. One 64-bit multiply and a compare, with no multiply-high and no subtraction. Only periods of
	/// 2 to 31 are taken; anything else, including a period a mod has driven out of that range, falls through
	/// to the original call, so a zero or negative period still fails the way vanilla fails.
	/// </para>
	/// <para>
	/// The reciprocal is built and then checked against the hardware remainder over a deterministic sample
	/// set for its period; a period that fails its own check is marked unsupported and keeps the divide.
	/// A negative dividend is folded to its magnitude first, because divisibility does not depend on the
	/// sign, and folding avoids relying on how a signed remainder rounds.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptFastTickInterval"/>
	[HarmonyPatch(typeof(Thing), nameof(Thing.DoTick))]
	internal static class Verse_Thing_DoTick_TickInterval
	{
		/// <summary>The largest period the reciprocal table covers.</summary>
		private const int MaxSupportedPeriod = 31;

		/// <summary>
		/// Lemire reciprocals indexed by period; zero means the period keeps the vanilla divide.
		/// </summary>
		private static readonly ulong[] Reciprocals = BuildReciprocals();

		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptFastTickInterval.Enabled;
		}

		/// <summary>
		/// Builds one reciprocal per supported period and rejects any that fails its own sample check.
		/// </summary>
		private static ulong[] BuildReciprocals()
		{
			var reciprocals = new ulong[MaxSupportedPeriod + 1];
			for (var period = 2; period <= MaxSupportedPeriod; period++)
			{
				// floor(2^64 / period) + 1. The addend is not optional: for a period that divides 2^64 the
				// quotient is exact, and the reciprocal has to sit one above it or the product wraps to zero
				// for a non-multiple. Computed in 128 bits so the quotient itself cannot overflow.
				var reciprocal = (ulong)(((UInt128)1 << 64) / (ulong)period) + 1UL;
				if (!ReproducesRemainder(reciprocal, (uint)period))
				{
					YaOptMod.Warning($"Fast tick interval declined for period {period}; the reciprocal did not " +
						"reproduce the remainder on its sample set.");
					continue;
				}
				reciprocals[period] = reciprocal;
			}
			return reciprocals;
		}

		/// <summary>
		/// Checks the reciprocal against the hardware remainder over multiples, neighbours and a spread of
		/// magnitudes up to the largest magnitude an <see cref="int"/> can fold to.
		/// </summary>
		private static bool ReproducesRemainder(ulong reciprocal, uint period)
		{
			const uint Limit = 1u << 31;
			for (var value = 0u; value <= 4096u; value++)
			{
				if (Divides(reciprocal, period, value) != (value % period == 0u))
					return false;
			}
			for (var multiple = 1UL; multiple * period < 1UL << 20; multiple++)
			{
				var exact = (uint)(multiple * period);
				if (!Divides(reciprocal, period, exact))
					return false;
				if (Divides(reciprocal, period, exact - 1u))
					return false;
				if (exact + 1u < Limit && Divides(reciprocal, period, exact + 1u))
					return false;
			}
			var state = 0x9E3779B9u;
			for (var i = 0; i < 65536; i++)
			{
				state ^= state << 13;
				state ^= state >> 17;
				state ^= state << 5;
				var value = state & (Limit - 1u);
				if (Divides(reciprocal, period, value) != (value % period == 0u))
					return false;
			}
			foreach (var edge in new[] { Limit - 1u, Limit, Limit - 2u })
			{
				if (Divides(reciprocal, period, edge) != (edge % period == 0u))
					return false;
			}
			return true;
		}

		/// <summary>
		/// Compares the reciprocal answer with the hardware remainder for one value.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static bool Divides(ulong reciprocal, uint period, uint value)
		{
			var fast = value * reciprocal < reciprocal;
			return fast == (value % period == 0u);
		}

		/// <summary>
		/// Returns whether the period divides the current tick plus the offset.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static bool IsTickInterval(int offset, int period)
		{
			if ((uint)(period - 1) >= MaxSupportedPeriod)
				return GenTicks.IsTickInterval(offset, period);
			if (period == 1)
				return true;
			var reciprocal = Reciprocals[period];
			if (reciprocal == 0UL)
				return GenTicks.IsTickInterval(offset, period);
			var tick = GenTicks.TicksGame + offset;
			var sign = tick >> 31;
			var magnitude = (uint)((tick ^ sign) - sign);
			// Divisibility is the wrapped product staying below the reciprocal: one 64-bit multiply and a
			// compare, with no multiply-high and no subtraction, which is what the divide-free form is for.
			return magnitude * reciprocal < reciprocal;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
			MethodBase method)
		{
			var list = instructions.ToList();
			var original = AccessTools.Method(typeof(GenTicks), nameof(GenTicks.IsTickInterval),
				new[] { typeof(int), typeof(int) });
			var replacement = AccessTools.Method(typeof(Verse_Thing_DoTick_TickInterval), nameof(IsTickInterval));
			if (original == null || replacement == null)
			{
				YaOptMod.Warning($"Could not resolve the tick interval anchors in {method}; leaving it unchanged.");
				return list;
			}

			// Another mod's patch on the test would be bypassed by answering it here.
			if (PatchConflictGuard.HasForeignPatch(original))
			{
				YaOptMod.Warning("Fast tick interval declined, GenTicks.IsTickInterval carries a foreign patch " +
					"the call-site answer would bypass.");
				return list;
			}

			var index = -1;
			for (var i = 0; i < list.Count; i++)
			{
				var instruction = list[i];
				if (instruction.opcode != OpCodes.Call || !Equals(instruction.operand, original))
					continue;
				if (index >= 0)
				{
					YaOptMod.Warning($"Found more than one IsTickInterval call in {method}; leaving it unchanged.");
					return list;
				}
				index = i;
			}
			if (index < 0)
			{
				YaOptMod.Warning($"Could not find the IsTickInterval call in {method}; leaving it unchanged.");
				return list;
			}

			// Two ints in, one bool out on both sides, so the stack shape does not change. Mutate in place
			// so labels and exception blocks stay attached to the instruction.
			list[index].operand = replacement;
			return list;
		}
	}
}
