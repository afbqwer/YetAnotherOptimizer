using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Maintains the tale index on <see cref="TaleManager.Add"/>.
	/// </summary>
	/// <remarks>
	/// Vanilla <c>Add</c> appends the tale, then runs <c>CheckCullTales</c>, which may call
	/// <c>RemoveTale</c> on the newly added tale. The Prefix records the pending tale; the RemoveTale
	/// Postfix marks it culled, and the Add Postfix consumes that marker so a removed entry never
	/// leaves a stale slot. The hook judges only its own fields and never assumes the call context, so
	/// a future batch cull that invokes <c>RemoveTale</c> from an Add postfix keeps working.
	/// </remarks>
	[HarmonyPatch(typeof(TaleManager), nameof(TaleManager.Add))]
	internal static class RimWorld_TaleManager_Add
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptTaleIndex.Enabled;
		}

		static void Prefix(TaleManager __instance, Tale tale)
		{
			if (!YaOptGlobal.Settings.OptTaleIndex.Applied)
				return;

			TaleLatestIndex.BeginAdd(__instance, tale);
		}

		static void Postfix(TaleManager __instance, Tale tale)
		{
			if (!YaOptGlobal.Settings.OptTaleIndex.Applied)
				return;

			TaleLatestIndex.EndAdd(__instance, tale);
		}
	}
}
