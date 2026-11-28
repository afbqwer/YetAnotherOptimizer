using RimWorld;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Verse;

namespace YaOpt.Helpers
{
	public static class MapPawnsHelper
	{
		private static readonly List<Pawn> _emptyList = new List<Pawn>(0);

		private const string KyulenAmpBodyTypeName = "Ninetail.AMP_SpecialBody";
		private const string NemiAmpBodyTypeName = "Nemi.AMP_SpecialBody";

		private static Type _kyulenAmpBodyType;
		private static Type _nemiAmpBodyType;
		private static bool _kyulenCompatibilityInitialized;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool IsFreeHumanlike(Pawn pawn, Faction faction)
		{
			return (!ModsConfig.AnomalyActive || !pawn.IsSubhuman) && pawn.Faction == faction &&
				   (pawn.HostFaction == null || pawn.IsSlave) && IsHumanlikeOrAmp(pawn);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static bool IsHumanlikeOrAmp(Pawn pawn)
		{
			if (pawn.RaceProps.Humanlike)
				return true;

			if (!_kyulenCompatibilityInitialized)
				InitializeKyulenCompatibility();

			var thingClass = pawn.def.thingClass;
			return thingClass != null &&
				   (thingClass == _kyulenAmpBodyType || thingClass == _nemiAmpBodyType);
		}

		private static void InitializeKyulenCompatibility()
		{
			_kyulenCompatibilityInitialized = true;
			if (!YaOptGlobal.HasMod("bichang.kyulen"))
				return;

			// Kyulen's FreeHumanlikesOfFaction prefix accepts both AMP body classes.
			_kyulenAmpBodyType = TypeLookup.Get(KyulenAmpBodyTypeName);
			_nemiAmpBodyType = TypeLookup.Get(NemiAmpBodyTypeName);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool IsColonySubhumanControllable(Pawn pawn, Faction faction)
		{
			return pawn.Faction == faction && pawn.IsColonySubhuman && pawn.mutant.Def.canBeDrafted;
		}

		public static List<Pawn> Nothing()
		{
			return _emptyList;
		}

		public static List<Pawn> Nothing(MapPawns _)
		{
			return _emptyList;
		}

		public static List<Pawn> FreeColonistsAndSubhumansControllable(MapPawns mapPawns)
		{
			var faction = Faction.OfPlayer;
			var pawnList = TransientPool<List<Pawn>>.Borrow();
			pawnList.Clear();
			foreach (var pawn in mapPawns.AllPawns)
			{
				if (IsFreeHumanlike(pawn, faction) || IsColonySubhumanControllable(pawn, faction))
				{
					pawnList.Add(pawn);
				}
			}
			return pawnList;
		}

		public static List<Pawn> FreeColonistsAndPrisoners(MapPawns mapPawns)
		{
			var faction = Faction.OfPlayer;
			var pawnList = TransientPool<List<Pawn>>.Borrow();
			pawnList.Clear();
			foreach (var pawn in mapPawns.AllPawns)
			{
				if (IsFreeHumanlike(pawn, faction) || pawn.IsPrisonerOfColony)
				{
					pawnList.Add(pawn);
				}
			}
			return pawnList;
		}

		public static List<Pawn> AllMapsCaravansAndTravellingTransporters_Alive_FreeColonistsAndPrisoners()
		{
			var pawnList = TransientPool<List<Pawn>>.Borrow();
			pawnList.Clear();
			foreach (var pawn in PawnsFinder.AllMaps)
			{
				if (pawn.IsFreeColonist || pawn.IsPrisonerOfColony)
				{
					pawnList.Add(pawn);
				}
			}
			foreach (var pawn in PawnsFinder.AllCaravansAndTravellingTransporters_Alive)
			{
				if (pawn.IsFreeColonist || pawn.IsPrisonerOfColony)
				{
					pawnList.Add(pawn);
				}
			}
			return pawnList;
		}
	}
}