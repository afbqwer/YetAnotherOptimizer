using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using Verse;
using Verse.AI;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <seealso cref="YaOptSettings.OptAttackTargetFinder"/>
	/// <seealso cref="YaOptSettings.OptFightTargetReuse"/>
	internal static class Verse_AI_AttackTargetFinder_BestAttackTarget
	{
		[ThreadStatic]
		private static Dictionary<int, bool> _validationCache;

		[HarmonyPatch(typeof(AttackTargetFinder))]
		[HarmonyPatch(nameof(AttackTargetFinder.BestAttackTarget))]
		private static class MainPart
		{
			static bool Prepare()
			{
				return YaOptGlobal.Settings.OptAttackTargetFinder.Enabled &&
					   !YaOptGlobal.HasMod("Vortex.Kingfisher");
			}

			static void Prefix()
			{
				if (_validationCache == null)
					_validationCache = new Dictionary<int, bool>();
				_validationCache.Clear();
			}

			static void Postfix()
			{
				_validationCache.Clear();
			}
		}

		[HarmonyPatch]
		private static class ClosurePart
		{
			static MethodBase TargetMethod()
			{
				MethodInfo method = null;
				foreach (var nestedType in typeof(AttackTargetFinder).GetNestedTypes(
							 BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic))
				{
					if (nestedType.GetField("searcher",
							BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) == null)
						continue;

					method = nestedType.GetMethod("<BestAttackTarget>b__1",
						BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
					if (method != null)
					{
						YaOptMod.Debug("Verse_AI_AttackTargetFinder_BestAttackTarget " +
									   $"found a method from BestAttackTarget: {method.FullName()}");
						break;
					}
				}
				if (method == null)
				{
					throw new MissingMethodException("Cannot find closure method for " +
													 "AttackTargetFinder.BestAttackTarget");
				}
				return method;
			}

			static bool Prepare()
			{
				return YaOptGlobal.Settings.OptAttackTargetFinder.Enabled &&
					   !YaOptGlobal.HasMod("Vortex.Kingfisher");
			}

			static bool Prefix(IAttackTarget __0, ref bool __result)
			{
				return !_validationCache.TryGetValue(__0.Thing.thingIDNumber, out __result);
			}

			static void Postfix(IAttackTarget __0, ref bool __result, bool __runOriginal)
			{
				if (__runOriginal)
				{
					_validationCache[__0.Thing.thingIDNumber] = __result;
				}
			}
		}

		/// <summary>
		/// Hands back the target the same searcher picked last time while it is still usable, so the
		/// candidate scan runs once per period instead of once per call.
		/// </summary>
		/// <seealso cref="Helpers.FightTargetReuse"/>
		[HarmonyPatch(typeof(AttackTargetFinder))]
		[HarmonyPatch(nameof(AttackTargetFinder.BestAttackTarget))]
		private static class ReusePart
		{
			static bool Prepare()
			{
				return YaOptGlobal.Settings.OptFightTargetReuse.Enabled;
			}

			static bool Prefix(IAttackTargetSearcher searcher, TargetScanFlags flags, Predicate<Thing> validator,
				float minDist, float maxDist, IntVec3 locus, float maxTravelRadiusFromLocus, bool canBashDoors,
				bool canTakeTargetsCloserThanEffectiveMinRange, bool canBashFences, bool onlyRanged,
				ref IAttackTarget __result)
			{
				// A hit fills __result and skips the original; every other case falls through so the
				// search runs exactly as vanilla wrote it.
				return !FightTargetReuse.TryReuse(searcher, flags, validator, minDist, maxDist, locus,
					maxTravelRadiusFromLocus, canBashDoors, canTakeTargetsCloserThanEffectiveMinRange,
					canBashFences, onlyRanged, out __result);
			}

			static void Postfix(IAttackTargetSearcher searcher, TargetScanFlags flags,
				Predicate<Thing> validator, float minDist, float maxDist, IntVec3 locus,
				float maxTravelRadiusFromLocus, bool canBashDoors,
				bool canTakeTargetsCloserThanEffectiveMinRange, bool canBashFences, bool onlyRanged,
				IAttackTarget __result, bool __runOriginal)
			{
				// A reused result is already in the table, and a foreign prefix that skipped the
				// original did not produce a search result worth remembering.
				if (!__runOriginal)
					return;

				FightTargetReuse.Remember(searcher, flags, validator, minDist, maxDist, locus,
					maxTravelRadiusFromLocus, canBashDoors, canTakeTargetsCloserThanEffectiveMinRange,
					canBashFences, onlyRanged, __result);
			}
		}
	}
}