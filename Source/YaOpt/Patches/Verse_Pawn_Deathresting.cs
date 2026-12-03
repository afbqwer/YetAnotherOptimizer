using HarmonyLib;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Serves <c>Pawn.Deathresting</c> from the cached answer until the hediff set changes.
	/// </summary>
	/// <seealso cref="YaOptSettings.OptSleepHediffCache"/>
	/// <seealso cref="SleepWakeCache"/>
	[HarmonyPatch(typeof(Pawn), nameof(Pawn.Deathresting), MethodType.Getter)]
	internal static class Verse_Pawn_Deathresting
	{
		static bool Prepare()
		{
			return PrepatcherState.SleepWakeActive;
		}

		static bool Prefix(Pawn __instance, ref bool __result)
		{
			// Without Biotech the vanilla getter is a single static bool read; caching would only add
			// work on that path.
			if (!ModsConfig.BiotechActive)
				return true;
			return !SleepWakeCache.TryGetDeathrest(__instance.health?.hediffSet, out __result);
		}

		static void Postfix(Pawn __instance, bool __result, bool __runOriginal)
		{
			if (__runOriginal && ModsConfig.BiotechActive)
				SleepWakeCache.StoreDeathrest(__instance.health?.hediffSet, __result);
		}
	}
}
