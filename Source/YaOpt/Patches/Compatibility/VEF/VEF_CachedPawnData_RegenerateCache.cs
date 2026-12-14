using System.Reflection;
using HarmonyLib;
using YaOpt.Helpers;

namespace YaOpt.Patches.Compatibility.VEF
{
	/// <summary>
	/// Answers VEF's per-pawn scaling rebuild with the neutral set when the pawn carries no scaling
	/// content, so the eight stat aggregations behind <c>CachedPawnData.RegenerateCache</c> never run
	/// for pawns that would have produced that neutral answer anyway.
	/// </summary>
	/// <remarks>
	/// <para>
	/// VEF's rebuild is reached from three places: the 25-tick slow queue, the per-frame drain of the
	/// dirty set, and any consumer's <c>ScalingData()</c> call while the cache is uncomputed. Skipping
	/// at the method itself covers all three at once, and it is the only one of the three that can
	/// never leave a stale value behind: the prefix either writes the exact neutral state or lets the
	/// vanilla body run.
	/// </para>
	/// <para>
	/// Skipping the body leaves the method's bool result at its default <c>false</c>: a prefix returning
	/// false does not pass its own return value through. VEF's body would have returned <c>true</c>, but
	/// all five call sites discard the result (<c>VEF:48040 / 48461 / 84883 / 85353 / 85384</c>), so
	/// the difference cannot be observed.
	/// </para>
	/// </remarks>
	/// <seealso cref="VEFScalingCleanPawn"/>
	/// <seealso cref="YaOptSettings.OptVEFCleanPawnCache"/>
	[HarmonyPatch]
	internal static class VEF_CachedPawnData_RegenerateCache
	{
		private const string TypeName = "VEF.AestheticScaling.CachedPawnData";

		static MethodBase TargetMethod()
		{
			var type = TypeLookup.Get(TypeName);
			return type == null ? null : AccessTools.DeclaredMethod(type, "RegenerateCache");
		}

		static bool Prepare()
		{
			if (!YaOptGlobal.Settings.OptVEFCleanPawnCache.Enabled)
				return false;
			if (!VEFScalingCleanPawn.TryInit())
				return false;

			var target = TargetMethod();
			return target != null && !VEFScalingCleanPawn.HasCompetingPatches(target);
		}

		/// <summary>
		/// Returns false when the neutral set was written, which skips the vanilla body.
		/// </summary>
		static bool Prefix(object __instance)
		{
			return !VEFScalingCleanPawn.TryShortCircuit(__instance);
		}
	}
}
