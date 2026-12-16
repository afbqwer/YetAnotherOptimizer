using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Serves the five-argument <c>SteadyEnvironmentEffects.FinalDeteriorationRate</c> overload from
	/// <see cref="DeteriorationFastPath"/> when the caller only asks for the rate.
	/// </summary>
	/// <remarks>
	/// <para>
	/// During steady effects the fast path on <c>TryDoDeteriorate</c> already computes the rate directly
	/// and never reaches this overload. Other callers with a null <c>reasons</c> list do: Vanilla
	/// Furniture Expanded - Factory's postfix on <c>TryDoDeteriorate</c> calls it for every item inside
	/// an unroofed conveyor, and each of those calls would otherwise run the full stat pipeline for an
	/// unspawned item.
	/// </para>
	/// <para>
	/// Calls that pass a <c>reasons</c> list (stat inspection in the UI) return true from the prefix so
	/// vanilla builds the reasons as before. The fast path contains no RNG; the caller still draws its
	/// own chance and applies its own damage.
	/// </para>
	/// </remarks>
	/// <seealso cref="DeteriorationFastPath"/>
	/// <seealso cref="YaOptSettings.OptDeteriorationFastPath"/>
	[HarmonyPatch(typeof(SteadyEnvironmentEffects))]
	[HarmonyPatch(nameof(SteadyEnvironmentEffects.FinalDeteriorationRate),
		new[] { typeof(Thing), typeof(bool), typeof(bool), typeof(TerrainDef), typeof(List<string>) })]
	internal static class RimWorld_SteadyEnvironmentEffects_FinalDeteriorationRate
	{
		static bool Prepare()
		{
			DeteriorationFastPath.Invalidate();
			return YaOptGlobal.Settings.OptDeteriorationFastPath.Enabled == true;
		}

		static bool Prefix(Thing t, bool roofed, bool roomUsesOutdoorTemperature, TerrainDef terrain,
			List<string> reasons, ref float __result)
		{
			if (reasons != null)
				return true;

			return !DeteriorationFastPath.TryGetRate(t, roofed, roomUsesOutdoorTemperature, terrain,
				out __result);
		}
	}
}