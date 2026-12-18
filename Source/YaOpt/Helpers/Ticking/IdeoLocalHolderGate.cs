using System;
using System.Collections.Generic;
using RimWorld;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Skips <c>Ideo.IdeoTick</c> for ideoligions that have no pawn spawned on any map.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>IdeoManagerTick</c> ticks every ideoligion in the world table, including NPC faction
	/// ideoligions whose precepts cannot affect anything currently on a map. Their obligation
	/// triggers never fire (<c>Ideo.ObligationsActive</c> is false for a non-player ideoligion with
	/// fewer than three player believers) and their roles have no local pawn to act on, so the whole
	/// precept walk has no local consumer.
	/// </para>
	/// <para>
	/// The holders are rebuilt by a full map scan every <see cref="ScanIntervalTicks"/> ticks instead
	/// of being maintained on events: the scan is one pass over the spawned pawns, while the work it
	/// removes is a virtual tick per precept per ideoligion per tick. A believer who enters a map can
	/// therefore see the skipped updates resume up to that interval later. The player's primary
	/// ideoligion is never skipped, and a failed scan keeps every ideoligion ticking.
	/// </para>
	/// </remarks>
	/// <seealso cref="Prepatch.PrepatcherMethods.IdeoManagerTick"/>
	internal static class IdeoLocalHolderGate
	{
		/// <summary>How often the local-holder table is rebuilt; bounds the resume delay.</summary>
		internal const int ScanIntervalTicks = 250;

		private static readonly Dictionary<Ideo, int> LocalCounts = new Dictionary<Ideo, int>(32);

		private static int _nextScanTick = -1;

		private static bool _broken;

		/// <summary>Number of ideoligions recorded as held by at least one spawned pawn.</summary>
		internal static int LocalIdeoCount => LocalCounts.Count;

		/// <summary>
		/// Rebuilds the holder table when the scan interval elapsed. Called once per
		/// <c>IdeoManagerTick</c>, before the ideoligion loop.
		/// </summary>
		internal static void RefreshIfDue()
		{
			var ticks = Find.TickManager;
			if (ticks == null)
				return;

			var now = ticks.TicksGame;
			if (_nextScanTick >= 0 && now < _nextScanTick)
				return;

			_nextScanTick = now + ScanIntervalTicks;
			Rebuild();
		}

		/// <summary>
		/// True when this ideoligion still has to tick. Null, the player's primary ideoligion and a
		/// broken scan all keep the vanilla call.
		/// </summary>
		internal static bool HasLocalHolders(Ideo ideo)
		{
			if (_broken || ideo == null)
				return true;

			var player = Faction.OfPlayerSilentFail;
			if (player?.ideos != null && ReferenceEquals(player.ideos.PrimaryIdeo, ideo))
				return true;

			return LocalCounts.ContainsKey(ideo);
		}

		private static void Rebuild()
		{
			LocalCounts.Clear();
			try
			{
				var maps = Find.Maps;
				if (maps != null)
				{
					for (var m = 0; m < maps.Count; m++)
					{
						var pawns = maps[m].mapPawns.AllPawnsSpawned;
						for (var i = 0; i < pawns.Count; i++)
						{
							var ideo = pawns[i].Ideo;
							if (ideo == null)
								continue;

							LocalCounts.TryGetValue(ideo, out var count);
							LocalCounts[ideo] = count + 1;
						}
					}
				}

				_broken = false;
			}
			catch (Exception)
			{
				// A half-built table must never hide a live ideoligion: keep the vanilla calls until a
				// later scan succeeds.
				LocalCounts.Clear();
				_broken = true;
			}
		}
	}
}
