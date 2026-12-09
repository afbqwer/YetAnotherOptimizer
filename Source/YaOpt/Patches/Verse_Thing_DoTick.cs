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
	/// current zoom plus one while the thing is drawn, and 15 otherwise. The rate only decides how often
	/// the caller runs <c>TickInterval</c>; <c>Tick</c> runs every tick either way. For a minified thing
	/// <c>TickInterval</c> ends in <c>ThingWithComps.TickInterval</c>, and the two comps that def carries
	/// (<c>Forbiddable</c> and <c>Styleable</c>) override neither <c>CompTick</c> nor
	/// <c>CompTickInterval</c>, so the walk being shortened does nothing.
	/// </para>
	/// <para>
	/// The test is the def, not the type: <c>thing.def == ThingDefOf.MinifiedThing</c>. The argument above
	/// is a statement about that def's comp list, so the selector has to be the def as well - a subclass or
	/// a custom <c>ThingDef.minifiedDef</c> can carry comps nobody has checked. Under-applying costs a
	/// handful of rare items a microsecond; over-applying changes their behaviour, so the narrower test is
	/// the correct one even though it is less general.
	/// </para>
	/// <para>
	/// The substitute returns the vanilla maximum tick interval and leaves the caller's own
	/// <c>Mathf.Min(Mathf.Max(rate, MinTickIntervalRate), MaxTickIntervalRate)</c> clamp in place, so a mod
	/// that widens either bound still gets its bound respected. A spawned stack of minified furniture is
	/// exactly the case that is on screen and therefore at rate 1-6, which is why the saving shows up most
	/// where the stockpile is largest.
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
		private const int SlowestRate = GenTicks.MaxTickInterval;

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
			if (thing.def == ThingDefOf.MinifiedThing)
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
			// The patch is named so the log says which mod the substitution would displace.
			var conflict = PatchConflictGuard.FindForeignConflict(getter, includeAll: true);
			if (conflict != null)
			{
				YaOptMod.Warning("Minified tick rate declined, " + conflict + " is attached to " +
					"Thing.UpdateRateTicks and the substitute would bypass it.");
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
