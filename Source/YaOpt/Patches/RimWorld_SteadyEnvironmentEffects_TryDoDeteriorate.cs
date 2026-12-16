using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Replaces <see cref="SteadyEnvironmentEffects.TryDoDeteriorate"/> with <see cref="DeteriorationFastPath"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Steady effects visit every mapped cell about 36 times per game day and run the full
	/// <c>DeteriorationRate</c> stat calculation for each non-filth thing in every cell that has a room.
	/// The patch computes the same rate from def-level tables, keeps vanilla's
	/// <c>num &lt; 0.001f</c> gate, its <c>Rand.Chance(num / 36f)</c> draw and its one-point damage, and
	/// handles the corpse's worn apparel recursion the same way.
	/// </para>
	/// <para>
	/// Any other mod's patch on this private method would be bypassed while the option is enabled.
	/// <see cref="PatchConflictDetector"/> lowers the option's default when such a patch is seen; the
	/// patch itself only honours the option state.
	/// </para>
	/// </remarks>
	/// <seealso cref="DeteriorationFastPath"/>
	/// <seealso cref="YaOptSettings.OptDeteriorationFastPath"/>
	[HarmonyPatch(typeof(SteadyEnvironmentEffects))]
	[HarmonyPatch("TryDoDeteriorate")]
	internal static class RimWorld_SteadyEnvironmentEffects_TryDoDeteriorate
	{
		static bool Prepare()
		{
			DeteriorationFastPath.Invalidate();
			return YaOptGlobal.Settings.OptDeteriorationFastPath.Enabled == true;
		}

		static bool Prefix(Thing t, bool roofed, bool roomUsesOutdoorTemperature, TerrainDef terrain)
		{
			return !DeteriorationFastPath.TryDoDeteriorate(t, roofed, roomUsesOutdoorTemperature, terrain);
		}
	}
}