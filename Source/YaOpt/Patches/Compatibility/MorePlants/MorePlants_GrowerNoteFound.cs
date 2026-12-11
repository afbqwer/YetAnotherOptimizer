using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using YaOpt.Helpers;

namespace YaOpt.Patches.Compatibility.MorePlants
{
	/// <summary>
	/// Marks a More Plants settable as still holding work when one of its cells yields a harvest job.
	/// </summary>
	/// <seealso cref="GrowerScanThrottle.NoteFound"/>
	[HarmonyPatch]
	internal static class MorePlants_GrowerHarvestNoteFound
	{
		private static readonly string[] TypeNames =
		{
			"VanillaPlantsExpandedMorePlants.WorkGiver_GrowerHarvestSandy",
			"VanillaPlantsExpandedMorePlants.WorkGiver_GrowerHarvestAquatic",
			"VanillaPlantsExpandedMorePlants.WorkGiver_GrowerHarvestFlowerGarden",
		};

		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptGrowerScanThrottle.Enabled == true && CountTargets() > 0;
		}

		static IEnumerable<MethodBase> TargetMethods()
		{
			for (var i = 0; i < TypeNames.Length; i++)
			{
				var method = Resolve(TypeNames[i]);
				if (method != null)
					yield return method;
			}
		}

		static void Prefix(Pawn pawn, IntVec3 c)
		{
			GrowerScanThrottle.NoteCellAsked(pawn, c);
		}

		static void Postfix(WorkGiver __instance, Pawn pawn, IntVec3 c, bool __result)
		{
			if (__result)
				GrowerScanThrottle.NoteFound(__instance, pawn, c);
		}

		private static MethodBase Resolve(string typeName)
		{
			var type = TypeLookup.Get(typeName);
			return type == null ? null : AccessTools.DeclaredMethod(type, "HasJobOnCell");
		}

		private static int CountTargets()
		{
			var count = 0;
			for (var i = 0; i < TypeNames.Length; i++)
			{
				if (Resolve(TypeNames[i]) != null)
					count++;
			}
			return count;
		}
	}

	/// <summary>
	/// Marks a More Plants settable as still holding work when one of its cells yields a sow job.
	/// </summary>
	/// <seealso cref="GrowerScanThrottle.NoteFound"/>
	[HarmonyPatch]
	internal static class MorePlants_GrowerSowNoteFound
	{
		private static readonly string[] TypeNames =
		{
			"VanillaPlantsExpandedMorePlants.WorkGiver_GrowerSowSandy",
			"VanillaPlantsExpandedMorePlants.WorkGiver_GrowerSowAquatic",
			"VanillaPlantsExpandedMorePlants.WorkGiver_GrowerSowFlowerGarden",
		};

		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptGrowerScanThrottle.Enabled == true && CountTargets() > 0;
		}

		static IEnumerable<MethodBase> TargetMethods()
		{
			for (var i = 0; i < TypeNames.Length; i++)
			{
				var method = Resolve(TypeNames[i]);
				if (method != null)
					yield return method;
			}
		}

		static void Prefix(Pawn pawn, IntVec3 c)
		{
			GrowerScanThrottle.NoteCellAsked(pawn, c);
		}

		static void Postfix(WorkGiver __instance, Pawn pawn, IntVec3 c, Job __result)
		{
			if (__result != null)
				GrowerScanThrottle.NoteFound(__instance, pawn, c);
		}

		private static MethodBase Resolve(string typeName)
		{
			var type = TypeLookup.Get(typeName);
			return type == null ? null : AccessTools.DeclaredMethod(type, "JobOnCell");
		}

		private static int CountTargets()
		{
			var count = 0;
			for (var i = 0; i < TypeNames.Length; i++)
			{
				if (Resolve(TypeNames[i]) != null)
					count++;
			}
			return count;
		}
	}
}
