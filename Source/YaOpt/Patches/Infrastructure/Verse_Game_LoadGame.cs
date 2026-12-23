using HarmonyLib;
using System;
using Verse;

namespace YaOpt.Patches
{
	[HarmonyPatch(typeof(Game), nameof(Game.LoadGame))]
	internal static class Verse_Game_LoadGame
	{
		static void Prefix()
		{
			DeathThoughtsHelper.BeginLoadGame();
		}

		static void Postfix()
		{
			DeathThoughtsHelper.CompleteLoadGame();
			if (YaOptGlobal.Settings.OptGcAfterLoadGame.Applied)
			{
				// LoadGame runs on the background long-event thread. ExecuteWhenFinished defers the
				// collection to the main-thread callback pass, after vanilla's UnloadUnusedAssets.
				LongEventHandler.ExecuteWhenFinished(CollectAfterLoad);
			}
		}

		private static void CollectAfterLoad()
		{
			GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
		}

		static void Finalizer()
		{
			DeathThoughtsHelper.AbortLoadGame();
		}
	}
}
