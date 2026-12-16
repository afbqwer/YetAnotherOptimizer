using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches.Compatibility.AutomaticSubcoreScanning
{
	/// <summary>
	/// Replaces Automatic Subcore Scanning's whole-colony building scan with the maintained
	/// <see cref="AutoSubcoreScannerIndex"/> candidate list.
	/// </summary>
	/// <remarks>
	/// <c>FindScannerUtils.FindValidAndReadyEnterables</c> is an iterator that walks every colonist
	/// building and calls <c>TryGetComp&lt;CompBuildingEnterableAutoload&gt;</c> on each one before
	/// applying the mod's readiness and acceptance predicates. The prefix returns the same matches in
	/// the same order from a per-map index and lets the mod's own predicates decide each entry. If
	/// the expected type or signature is absent the option stays inactive and the original method
	/// runs unchanged.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptAutoSubcoreScannerIndex"/>
	/// <seealso cref="AutoSubcoreScannerIndex"/>
	[HarmonyPatch]
	internal static class AutomaticSubcoreScanning_FindScannerUtils_FindValidAndReadyEnterables
	{
		private const string ModTypeName = "Lomzie.AutomaticSubcoreScanning.AI.FindScannerUtils";

		private const string SkippedKey = "YaOpt.Setting.Option.AutoSubcoreScannerIndex.Skipped";

		static MethodBase TargetMethod()
		{
			return AutoSubcoreScannerIndex.EnsureResolved(out _)
				? AutoSubcoreScannerIndex.FindValidAndReadyEnterablesMethod
				: null;
		}

		static bool Prepare()
		{
			var option = YaOptGlobal.Settings?.OptAutoSubcoreScannerIndex;
			if (option == null || !option.Enabled)
			{
				ReportSkip(string.Empty);
				return false;
			}

			if (TypeLookup.Get(ModTypeName) == null)
			{
				ReportSkip(string.Empty);
				return false;
			}

			if (!AutoSubcoreScannerIndex.EnsureResolved(out var failure))
			{
				YaOptMod.Warning("Automatic Subcore Scanning scanner index: " + failure +
					"; the option is inactive.");
				ReportSkipped();
				return false;
			}

			ReportSkip(string.Empty);
			return true;
		}

		static bool Prefix(Pawn pawn, ref IEnumerable<Building_Enterable> __result)
		{
			return !AutoSubcoreScannerIndex.TryFindValidAndReadyEnterables(pawn, out __result);
		}

		private static void ReportSkipped()
		{
			ReportSkip(SkippedKey.Translate().ToString());
		}

		private static void ReportSkip(string reason)
		{
			var option = YaOptGlobal.Settings?.OptAutoSubcoreScannerIndex;
			if (option == null)
				return;

			var text = reason ?? string.Empty;
			if (option.RuntimeSkipReason == text)
				return;

			option.RuntimeSkipReason = text;
			YaOptGlobal.InvalidateMarkers();
		}
	}

	[HarmonyPatch(typeof(ListerBuildings), nameof(ListerBuildings.Add))]
	internal static class AutomaticSubcoreScanning_ListerBuildings_Add
	{
		static bool Prepare()
		{
			var option = YaOptGlobal.Settings?.OptAutoSubcoreScannerIndex;
			return option != null && option.Enabled && AutoSubcoreScannerIndex.EnsureResolved(out _);
		}

		static void Postfix(ListerBuildings __instance, Building b, bool __runOriginal)
		{
			if (__runOriginal)
				AutoSubcoreScannerIndex.OnAdded(__instance, b);
		}
	}

	[HarmonyPatch(typeof(ListerBuildings), nameof(ListerBuildings.Remove))]
	internal static class AutomaticSubcoreScanning_ListerBuildings_Remove
	{
		static bool Prepare()
		{
			var option = YaOptGlobal.Settings?.OptAutoSubcoreScannerIndex;
			return option != null && option.Enabled && AutoSubcoreScannerIndex.EnsureResolved(out _);
		}

		static void Postfix(ListerBuildings __instance, Building b, bool __runOriginal)
		{
			if (__runOriginal)
				AutoSubcoreScannerIndex.OnRemoved(__instance, b);
		}
	}

	[HarmonyPatch(typeof(ListerBuildings), nameof(ListerBuildings.Dispose))]
	internal static class AutomaticSubcoreScanning_ListerBuildings_Dispose
	{
		static bool Prepare()
		{
			var option = YaOptGlobal.Settings?.OptAutoSubcoreScannerIndex;
			return option != null && option.Enabled && AutoSubcoreScannerIndex.EnsureResolved(out _);
		}

		static void Postfix(ListerBuildings __instance, bool __runOriginal)
		{
			if (__runOriginal)
				AutoSubcoreScannerIndex.OnDisposed(__instance);
		}
	}
}