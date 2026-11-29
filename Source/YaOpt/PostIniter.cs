using Verse;
using YaOpt.Defines;
using YaOpt.Helpers;
using YaOpt.Patches;

namespace YaOpt
{
	[StaticConstructorOnStartup]
	internal static class PostIniter
	{
		static PostIniter()
		{
			YaOptGlobal.MarkAsMainThread();

			var start = StartupTiming.Now();
			DefInjectionHelper.ClearCache();
			StartupTiming.Report("DefInjectionHelper.ClearCache", start);

			start = StartupTiming.Now();
			CompatibilityDefines.Load();
			StartupTiming.Report("CompatibilityDefines.Load", start);

			start = StartupTiming.Now();
			WorldMapOptimizationHelper.CheckConflicts();
			StartupTiming.Report("WorldMapOptimizationHelper.CheckConflicts (startup)", start);

			start = StartupTiming.Now();
			DefLookupCacheHelper.CheckConflicts();
			StartupTiming.Report("DefLookupCacheHelper.CheckConflicts (startup)", start);

			TypeSearcher.Init(); // Must init before patcher. Some patchers depend it.
			DebugHelper.Init();
			Patcher.Init();

			start = StartupTiming.Now();
			CacheWarmer.PostInit();
			StartupTiming.Report("CacheWarmer.PostInit", start);
		}
	}
}
