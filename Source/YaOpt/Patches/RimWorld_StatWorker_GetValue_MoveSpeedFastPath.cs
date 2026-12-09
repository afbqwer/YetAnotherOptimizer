using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Answers <see cref="StatDefOf.MoveSpeed"/> from a per-pawn accumulator, then runs vanilla's own
	/// <see cref="StatWorker.FinalizeValue"/> on top so every position-dependent term stays live.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Patched on the <see cref="StatRequest"/> overload because that is the single point every
	/// caller funnels into: <c>GetValue(Thing, bool, int)</c> reaches it after its own cache misses,
	/// and every direct caller reaches it too. Patching per call site would miss whichever site the
	/// next vanilla version adds.
	/// </para>
	/// <para>
	/// The prefix never invents a value: on any false return vanilla runs untouched. The only state
	/// it reads outside vanilla is <see cref="MoveSpeedFastPath"/>'s accumulator, and it hands that
	/// straight back to vanilla's finalizer.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMoveSpeedStatCache"/>
	/// <seealso cref="MoveSpeedFastPath"/>
	[HarmonyPatch(typeof(StatWorker))]
	[HarmonyPatch(nameof(StatWorker.GetValue), typeof(StatRequest), typeof(bool))]
	internal static class RimWorld_StatWorker_GetValue_MoveSpeedFastPath
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			return settings != null && settings.OptMoveSpeedStatCache.Enabled;
		}

		static bool Prefix(StatDef ___stat, StatRequest req, bool applyPostProcess, ref float __result)
		{
			if (___stat != StatDefOf.MoveSpeed)
				return true;

			// Shape before options: a request without a pawn can never reach the accumulator, and this test
			// is one type comparison against a two-load settings chain.
			if (!(req.Thing is Pawn pawn))
				return true;

			// The gate is the value the installed patch set was built from; editing the option while the
			// game runs only takes effect on the next patch pass, exactly like the patch itself.
			var settings = YaOptGlobal.Settings;
			if (settings == null || !settings.OptMoveSpeedStatCache._applied)
				return true;

			if (!MoveSpeedFastPath.TryCompute(pawn, applyPostProcess, out var value))
				return true;

			__result = value;
			return false;
		}
	}
}
