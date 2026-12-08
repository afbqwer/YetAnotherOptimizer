using System.Reflection;
using HarmonyLib;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches.Compatibility.HumanoidAlienRaces
{
	/// <summary>
	/// Answers Humanoid Alien Races' alien-slave-kind test from a per-race-and-kind cache instead of
	/// rescanning every <c>RaceSettings</c> def on each call.
	/// </summary>
	/// <remarks>
	/// HAR transpiles <c>TraderCaravanUtility.GetTraderCaravanRole</c> to call
	/// <c>AlienRace.HarmonyPatches.GetTraderCaravanRoleInfix</c> before each chattel return. That infix
	/// runs <c>DefDatabase&lt;RaceSettings&gt;.AllDefs.Any(...)</c> and allocates a
	/// <c>Predicate&lt;PawnKindEntry&gt;</c> closure every time, while its answer only depends on the
	/// pawn's race and kind. <see cref="Pawn.ThreatDisabled"/> calls it once per candidate in every
	/// target search, which turns the scan into a per-frame cost during raids.
	///
	/// The patch sits on HAR's infix rather than on the vanilla method: the original body and HAR's
	/// transpiler stay untouched, the inventory-dependent <c>packAnimal</c> branch is outside the infix
	/// so it never enters the cache, and the stored value is always HAR's own answer, which keeps a
	/// future change to its membership test authoritative.
	/// </remarks>
	/// <seealso cref="YaOpt.YaOptSettings.OptHARThreatRoleCache"/>
	/// <seealso cref="Helpers.HarTraderRoleCache"/>
	[HarmonyPatch]
	internal static class AlienRace_HarmonyPatches_GetTraderCaravanRoleInfix
	{
		private const string HarmonyTypeName = "AlienRace.HarmonyPatches";

		private const string InfixMethodName = "GetTraderCaravanRoleInfix";

		private static MethodInfo _infix;

		private static bool _clearCallbackRegistered;

		static MethodBase TargetMethod()
		{
			return _infix;
		}

		static bool Prepare()
		{
			if (!YaOptGlobal.Settings.OptHARThreatRoleCache.Enabled)
				return false;

			// A re-patch pass runs whenever an option changed, and a dev-mode def hot reload can replace
			// the identities the table is keyed on, so the table never outlives a patch pass.
			HarTraderRoleCache.Clear();

			var type = AccessTools.TypeByName(HarmonyTypeName);
			_infix = type == null
				? null
				: AccessTools.Method(type, InfixMethodName, new[] { typeof(Pawn) });

			if (_infix == null)
			{
				// Only worth a warning when HAR is present but its shape changed; a missing type simply
				// means the mod is not loaded.
				if (type != null)
				{
					YaOptMod.Warning($"{HarmonyTypeName}.{InfixMethodName} was not found; " +
									 "alien race trader roles keep using HAR's uncached lookup.");
				}

				return false;
			}

			if (!_clearCallbackRegistered)
			{
				UpdateCallbackHelper.RegisterClearCacheCallback(HarTraderRoleCache.Clear);
				_clearCallbackRegistered = true;
			}

			return true;
		}

		// Positional argument binding (__0) instead of HAR's parameter name: the name is an
		// implementation detail of another assembly and is not part of any contract.
		static bool Prefix(Pawn __0, ref bool __result)
		{
			return !HarTraderRoleCache.TryGet(__0, out __result);
		}

		static void Postfix(Pawn __0, bool __result, bool __runOriginal)
		{
			// A foreign prefix that skipped the body did not produce HAR's answer.
			if (__runOriginal)
				HarTraderRoleCache.Remember(__0, __result);
		}
	}
}
