using HarmonyLib;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Answers <see cref="Thing.UpdateRateTicks"/> for a minified thing without the camera test.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>Thing.UpdateRateTicks</c> forwards to <c>GenTicks.GetCameraUpdateRate</c>, which returns the
	/// current zoom plus one while the thing is drawn, and 15 otherwise. For a <c>MinifiedThing</c> the
	/// result cannot matter: <c>MinifiedThing</c> overrides neither <c>Tick</c> nor anything
	/// <c>Tick</c> reaches, and its <c>TickInterval</c> only checks that <c>InnerThing</c> is still
	/// there. So the entity pays a map lookup, a <c>MapHeld</c> comparison and a draw-rect intersection
	/// every tick to decide how often it should run a body that does nothing.
	/// </para>
	/// <para>
	/// The substitute returns 15 - the slowest rate the caller's own
	/// <c>Mathf.Min(Mathf.Max(rate, MinTickIntervalRate), MaxTickIntervalRate)</c> clamp allows - and
	/// leaves that clamp in place, so a mod that widens either bound still gets its bound respected.
	/// A spawned stack of minified furniture is exactly the case that is on screen and therefore at
	/// rate 1-6, which is why the saving shows up most where the stockpile is largest.
	/// </para>
	/// <para>
	/// Only the operand of the getter call is replaced, so the rest of <c>DoTick</c> - including any
	/// foreign patch on it - stays byte for byte as it was. Declines when a mod patches
	/// <c>UpdateRateTicks</c> itself, since the substitute would answer in its place.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMinifiedTickRate"/>
	[HarmonyPatch(typeof(Thing), nameof(Thing.DoTick))]
	internal static class Verse_Thing_DoTick
	{
		/// <summary>The rate a minified thing reports, equal to the vanilla maximum tick interval.</summary>
		private const int SlowestRate = 15;

		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptMinifiedTickRate.Enabled;
		}

		/// <summary>
		/// Returns the update rate for a thing, skipping the camera test for a minified one.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static int UpdateRateTicks(Thing thing)
		{
			if (thing is MinifiedThing)
				return SlowestRate;
			return thing.UpdateRateTicks;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
			MethodBase method)
		{
			var list = instructions.ToList();
			var getter = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.UpdateRateTicks));
			var replacement = AccessTools.Method(typeof(Verse_Thing_DoTick), nameof(UpdateRateTicks));
			if (getter == null || replacement == null)
			{
				YaOptMod.Warning($"Could not resolve the update rate getter in {method}; leaving it unchanged.");
				return list;
			}

			// A mod that patches the getter owns the answer; the substitute would answer instead of it.
			if (PatchConflictGuard.HasForeignPatch(getter))
			{
				YaOptMod.Warning("Minified tick rate declined, Thing.UpdateRateTicks carries a foreign patch " +
					"the substitute would bypass.");
				return list;
			}

			var index = -1;
			for (var i = 0; i < list.Count; i++)
			{
				var instruction = list[i];
				if (instruction.opcode != OpCodes.Callvirt || !Equals(instruction.operand, getter))
					continue;
				if (index >= 0)
				{
					YaOptMod.Warning($"Found more than one UpdateRateTicks read in {method}; leaving it unchanged.");
					return list;
				}
				index = i;
			}
			if (index < 0)
			{
				YaOptMod.Warning($"Could not find the UpdateRateTicks read in {method}; leaving it unchanged.");
				return list;
			}

			// Mutate in place so labels and exception blocks stay attached to the instruction. The
			// receiver becomes the single argument, so the stack shape is unchanged.
			list[index].opcode = OpCodes.Call;
			list[index].operand = replacement;
			return list;
		}
	}
}
