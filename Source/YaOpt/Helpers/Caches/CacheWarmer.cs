using HarmonyLib;
using System;
using System.Collections.Generic;
using Verse;

namespace YaOpt.Helpers
{
	internal static class CacheWarmer
	{
		public static void PostInit()
		{
			try
			{
				WarmPawnRenderNodeWorker();
				WarmDubsBadHygiene();
			}
			catch (Exception ex)
			{
				YaOptMod.Error($"Error when warm up the caches: {ex.ToString()}");
			}
		}

		private static void WarmPawnRenderNodeWorker()
		{
			// Gated on the same active flag the replaced getter reads, so the warm only runs when the
			// cached getter actually reads workerInt. With the option off, vanilla's lazy GenWorker.Get
			// is used instead.
			if (!PrepatcherState.PawnRenderNodeWorkerActive)
				return;

			var count = 0;
			foreach (Type type in typeof(PawnRenderNodeWorker).AllSubclassesNonAbstract())
			{
				try
				{
					GenWorker<PawnRenderNodeWorker>.Get(type);
					count++;
				}
				catch (Exception ex)
				{
					YaOptMod.Warning($"CacheWarmer: could not warm {type.FullName}: {ex.Message}");
				}
			}
			YaOptMod.Debug($"CacheWarmer: Warm {count} PawnRenderNodeWorkers");
		}

		private static void WarmDubsBadHygiene()
		{
			if (!YaOptGlobal.HasMod("dubwise.dubsbadhygiene"))
				return;

			var typeCompWaterFillable = TypeLookup.Get("DubsBadHygiene.CompWaterFillable");
			var typeBuildingWashBucket = TypeLookup.Get("DubsBadHygiene.Building_washbucket");
			var fieldCachedRefillableDefs = AccessTools.Field(
				TypeLookup.Get("DubsBadHygiene.WorkGiver_RefillWater"),
				"cachedRefillableDefs"
			);
			var cachedRefillableDefs = new List<ThingDef>();
			foreach (ThingDef thingDef in DefDatabase<ThingDef>.AllDefsListForReading)
			{
				if (thingDef.HasComp(typeCompWaterFillable))
				{
					cachedRefillableDefs.Add(thingDef);
				}
				if (typeBuildingWashBucket.IsAssignableFrom(thingDef.thingClass))
				{
					cachedRefillableDefs.Add(thingDef);
				}
			}
			fieldCachedRefillableDefs.SetValue(null, cachedRefillableDefs);
			YaOptMod.Debug("CacheWarmer: Warm Dubs Bad Hygiene water storage cache");
		}
	}
}