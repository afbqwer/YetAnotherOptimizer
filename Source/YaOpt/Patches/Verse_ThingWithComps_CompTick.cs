using System;
using HarmonyLib;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Swaps the four <see cref="ThingWithComps"/> tick walks for the cached per-phase comp masks.
	/// </summary>
	/// <remarks>
	/// Installed manually rather than declaratively because the walk depends on an injected field: the
	/// patches may only be applied after <see cref="PrepatcherState"/> confirms both the stamp field and
	/// the raw list accessors, and a conflict found later has to be able to take them off again. Each
	/// prefix answers only for its own phase, and returning <c>false</c> leaves the vanilla loop running.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptSkipEmptyCompTick"/>
	/// <seealso cref="ThingCompTickCache"/>
	[ManualPatch]
	internal static class Verse_ThingWithComps_CompTick
	{
		private static readonly string[] PrefixNames =
		{
			nameof(PrefixTick),
			nameof(PrefixTickInterval),
			nameof(PrefixTickRare),
			nameof(PrefixTickLong),
		};

		/// <summary>
		/// Returns false only when installing a prefix threw, which the patcher reports as a patching
		/// failure. A declined or unresolved target leaves the vanilla walk in place and is not an error.
		/// </summary>
		internal static bool Patch(Harmony harmony)
		{
			ThingCompTickCache.Reset();
			if (harmony == null)
				return false;

			if (!PrepatcherState.ThingCompTickActive)
				return true;

			var conflict = ThingCompTickCache.FindConflict();
			if (conflict != null)
			{
				YaOptMod.Warning("Empty comp tick skipping stays inactive: " + conflict);
				return true;
			}

			try
			{
				for (var i = 0; i < ThingCompTickCache.Targets.Length; i++)
				{
					var target = ThingCompTickCache.Targets[i];
					if (target == null)
					{
						ThingCompTickCache.BlockedByFailure = true;
						YaOptMod.Warning("Empty comp tick skipping is inactive: ThingWithComps." +
							ThingCompTickCache.TargetNames[i] + " could not be resolved.");
						return true;
					}

					harmony.Patch(target, prefix: new HarmonyMethod(
						typeof(Verse_ThingWithComps_CompTick), PrefixNames[i]));
				}
			}
			catch (Exception ex)
			{
				ThingCompTickCache.BlockedByFailure = true;
				YaOptMod.Error(ex.ToString());
				return false;
			}
			return true;
		}

		private static bool PrefixTick(ThingWithComps __instance, bool __runOriginal)
		{
			if (!__runOriginal)
				return false;
			return !ThingCompTickCache.Tick(__instance);
		}

		private static bool PrefixTickInterval(ThingWithComps __instance, int delta, bool __runOriginal)
		{
			if (!__runOriginal)
				return false;
			return !ThingCompTickCache.TickInterval(__instance, delta);
		}

		private static bool PrefixTickRare(ThingWithComps __instance, bool __runOriginal)
		{
			if (!__runOriginal)
				return false;
			return !ThingCompTickCache.TickRare(__instance);
		}

		private static bool PrefixTickLong(ThingWithComps __instance, bool __runOriginal)
		{
			if (!__runOriginal)
				return false;
			return !ThingCompTickCache.TickLong(__instance);
		}
	}
}
