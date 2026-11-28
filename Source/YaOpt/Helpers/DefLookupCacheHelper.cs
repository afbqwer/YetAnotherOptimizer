using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Defines;
using YaOpt.Patches;
using YaOpt.Settings;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Shared guards and startup conflict checks for the def lookup indexes and the third-party
	/// startup accelerations.
	/// </summary>
	internal static class DefLookupCacheHelper
	{
		/// <summary>
		/// Another def-index provider; running both would install duplicate patches on the same
		/// lookups and serve two competing caches.
		/// </summary>
		internal const string DuplicateProviderModId = "assssssqwww.allrecipescache";

		/// <summary>
		/// Set once the conflict pass ran, cleared by <see cref="InvalidateAll" />.
		/// </summary>
		/// <remarks>
		/// <see cref="BuildAll" /> is called from the Loading Progress constructor loop, i.e. once
		/// per <c>MoveNext</c> of its iterator and therefore twice per
		/// <c>[StaticConstructorOnStartup]</c> type. The conflict pass reflects over every guard
		/// target, so it must not be reachable from that loop more than once.
		/// </remarks>
		private static bool _conflictsChecked;

		private static bool _buildDone;

		private static bool _rebuildQueued;

		/// <summary>
		/// Whether a patch may serve results for <paramref name="option" /> right now.
		/// </summary>
		/// <remarks>
		/// Callers run on getters that are hit during normal gameplay, so this must stay free of
		/// string lookups: the option state is the only input, and reading it is a handful of field
		/// and flag checks.
		/// </remarks>
		internal static bool CanUse(OptimizationOption option)
		{
			return option != null && option.Enabled;
		}

		/// <summary>
		/// Whether an optimization may be installed from the mod constructor.
		/// </summary>
		/// <remarks>
		/// The bans that cover a duplicate def-index provider are added by
		/// <see cref="CheckConflicts" />, which runs from <c>PostIniter</c>, and its own bans come from
		/// <c>CompatibilityDef</c> defs that are only loaded there. A patch installed straight from the
		/// mod constructor therefore sees an empty ban set, and the mod lookup is its only signal.
		/// Nothing installed later needs this: by then <see cref="CanUse" /> already answers false
		/// through the ban, and this method hashes a string.
		/// </remarks>
		internal static bool CanInstall(OptimizationOption option)
		{
			return CanUse(option) && !YaOptGlobal.HasMod(DuplicateProviderModId);
		}

		/// <summary>
		/// Builds every enabled index. Called once per load, before the first
		/// <c>[StaticConstructorOnStartup]</c> constructor runs.
		/// </summary>
		/// <remarks>
		/// The Loading Progress hook calls this from its iterator, i.e. twice per constructor, for the
		/// whole pass. The flag keeps that steady state down to one read instead of two option lookups
		/// per call; <see cref="InvalidateAll" /> clears it so a rebuild still happens.
		/// </remarks>
		internal static void BuildAll(string source)
		{
			if (_buildDone)
				return;

			if (!_conflictsChecked)
			{
				CheckConflicts();
				_conflictsChecked = true;
			}

			if (CanUse(YaOptGlobal.Settings.OptDefLookupCache))
				DefLookupIndex.Build(source);

			if (CanUse(YaOptGlobal.Settings.OptBiomeAnimalIndex))
				BiomeAnimalIndex.Build();

			_buildDone = true;
		}

		internal static void InvalidateAll()
		{
			DefLookupIndex.Invalidate();
			DefLookupIndex.ResetSessionState();
			BiomeAnimalIndex.Invalidate();
			_conflictsChecked = false;
			_buildDone = false;

			// A queued rebuild that never ran (its events were cleared) must not swallow the next
			// request: the indexes are invalid and the getters are already falling back to vanilla.
			_rebuildQueued = false;
		}

		/// <summary>
		/// Queues one rebuild of the indexes. The constructor loop and the CallAll postfix both
		/// report the end of the pass, so a second request while one is pending is dropped.
		/// </summary>
		/// <remarks>
		/// The rebuild covers constructors that change the membership of an existing def's
		/// <c>recipes</c>, <c>recipeUsers</c> or research prerequisite lists. Vanilla reads those
		/// through lazily cached getters, so without the rebuild our snapshot, taken before the
		/// first constructor, could be the stale one.
		/// <para>
		/// It is not a safety net for defs created during the pass. The base game calls
		/// <see cref="Def.ResolveReferences" /> and hands out short hashes before the constructors
		/// run, and <c>DefDatabase.Add</c> does neither, so a def added there is already broken
		/// without us.
		/// </para>
		/// </remarks>
		internal static void QueueRebuild(string source)
		{
			if (_rebuildQueued)
				return;

			_rebuildQueued = true;
			LongEventHandler.QueueLongEvent(() =>
			{
				_rebuildQueued = false;
				if (!PlayDataLoader.Loaded)
					return;

				InvalidateAll();
				BuildAll(source);
			}, "YaOpt.Loading.Patching".Translate(), false, null, false);
		}

		/// <summary>
		/// Disables the affected options when the indexed lookups are already patched by another
		/// mod, or when a second def-index provider is active. Returns true when a new ban was
		/// added.
		/// </summary>
		internal static bool CheckConflicts()
		{
			var changed = false;

			if (YaOptGlobal.HasMod(DuplicateProviderModId))
			{
				changed |= HardBan(nameof(YaOptSettings.OptDefLookupCache), "重复的 Def 查找缓存 Mod");
				changed |= HardBan(nameof(YaOptSettings.OptBiomeAnimalIndex), "重复的 Def 查找缓存 Mod");
				changed |= HardBan(nameof(YaOptSettings.OptRecipeUsersCache), "重复的 Def 查找缓存 Mod");
				changed |= HardBan(nameof(YaOptSettings.OptGiddyUpOffsetCache), "重复的 Def 查找缓存 Mod");
				changed |= HardBan(nameof(YaOptSettings.OptExosuitXmlFast), "重复的 Def 查找缓存 Mod");
				InvalidateAll();
				return changed;
			}

			var reasons = new List<string>();
			CollectCompatible(reasons, IsCompatibleDefLookupPatch,
				AccessTools.PropertyGetter(typeof(ThingDef), nameof(ThingDef.AllRecipes)),
				AccessTools.PropertyGetter(typeof(RecipeDef), nameof(RecipeDef.AllRecipeUsers)),
				AccessTools.PropertyGetter(typeof(RecipeDef), nameof(RecipeDef.IsSurgery)),
				AccessTools.PropertyGetter(typeof(ResearchProjectDef), nameof(ResearchProjectDef.UnlockedDefs)));
			if (reasons.Count > 0)
				changed |= DefaultOff(nameof(YaOptSettings.OptDefLookupCache), reasons);

			reasons = new List<string>();
			Collect(reasons, AccessTools.PropertyGetter(typeof(RecipeDef), nameof(RecipeDef.AllRecipeUsers)));
			if (reasons.Count > 0)
				changed |= DefaultOff(nameof(YaOptSettings.OptRecipeUsersCache), reasons);

			reasons = new List<string>();
			CollectCompatible(reasons, IsCompatibleBiomePatch,
				AccessTools.PropertyGetter(typeof(BiomeDef), nameof(BiomeDef.AllWildAnimals)),
				AccessTools.Method(typeof(BiomeDef), nameof(BiomeDef.CommonalityOfAnimal)),
				AccessTools.Method(typeof(BiomeDef), nameof(BiomeDef.CommonalityOfPollutionAnimal)),
				AccessTools.Method(typeof(BiomeDef), nameof(BiomeDef.CommonalityOfCoastalAnimal)));
			if (reasons.Count > 0)
				changed |= DefaultOff(nameof(YaOptSettings.OptBiomeAnimalIndex), reasons);

			// The GiddyUp patch only seeds and saves around the original pass, so it stays compatible
			// with other patches on ProcessPawnKinds. The Exosuit prefix replaces the original
			// implementation, so a foreign patch there would be skipped.
			var exosuitReasons = new List<string>();
			Collect(exosuitReasons, ExosuitWorker());
			if (exosuitReasons.Count > 0)
				changed |= DefaultOff(nameof(YaOptSettings.OptExosuitXmlFast), exosuitReasons);

			// A ban added from XML (CompatibilityDef) or a disabled option must also drop data that
			// was built earlier in the load.
			if (!YaOptGlobal.Settings.OptDefLookupCache.Enabled)
				DefLookupIndex.Invalidate();

			if (!YaOptGlobal.Settings.OptBiomeAnimalIndex.Enabled)
				BiomeAnimalIndex.Invalidate();

			if (!YaOptGlobal.Settings.OptRecipeUsersCache.Enabled)
				Verse_RecipeDef_AllRecipeUsers.ClearCache();

			return changed;
		}

		/// <summary>
		/// Resolves the Exosuit worker method. The name lookup is the most expensive one the
		/// conflict pass does, so it goes through <see cref="TypeLookup" />.
		/// </summary>
		private static MethodBase ExosuitWorker()
		{
			var type = TypeLookup.Get("Exosuit.XmlBackCompat");
			return type == null ? null : AccessTools.Method(type, "ApplyWorker");
		}

		/// <summary>
		/// A duplicate def-index provider is a known mod conflict, so the option is locked off.
		/// </summary>
		private static bool HardBan(string settingId, string reason)
		{
			if (CompatibilityDefines.CachedBannedOptimizations.Contains(settingId))
				return false;

			CompatibilityDefines.Ban(settingId, reason);
			YaOptMod.Debug($"{settingId} banned: {reason}");

			// Drop the built data so the getter patches immediately fall back to vanilla.
			InvalidateData(settingId);
			return true;
		}

		/// <summary>
		/// A foreign patch disables the option by default, but the player may enable it. Data is
		/// dropped by the enabled checks that follow the detection pass.
		/// </summary>
		private static bool DefaultOff(string settingId, IReadOnlyList<string> reasons)
		{
			var added = CompatibilityDefines.PatchConflict(settingId, reasons);
			YaOptMod.Debug($"{settingId} disabled by default: {string.Join(", ", reasons)}");
			return added;
		}

		private static void InvalidateData(string settingId)
		{
			if (settingId == nameof(YaOptSettings.OptDefLookupCache))
				DefLookupIndex.Invalidate();
			else if (settingId == nameof(YaOptSettings.OptBiomeAnimalIndex))
				BiomeAnimalIndex.Invalidate();
			else if (settingId == nameof(YaOptSettings.OptRecipeUsersCache))
				Verse_RecipeDef_AllRecipeUsers.ClearCache();
		}

		private static bool IsCompatibleDefLookupPatch(MethodBase target, Patch patch)
		{
			var method = patch.PatchMethod;
			if (target == null || method == null)
				return false;

			if (target == AccessTools.PropertyGetter(typeof(ThingDef), nameof(ThingDef.AllRecipes)))
			{
				return IsPatch(patch, "XeoNovaDan.CarpenterTable", "ThingDef_AllRecipes_Getter", "Prefix") ||
					   IsPatch(patch, "XeoNovaDan.CarpenterTable", "ThingDef_AllRecipes_Getter", "Postfix") ||
					   IsPatch(patch, "zal.xenobionicpatcher", "HarmonyPatches", "AllRecipes_Postfix");
			}

			if (target != AccessTools.PropertyGetter(typeof(ResearchProjectDef), nameof(ResearchProjectDef.UnlockedDefs)))
				return false;

			return IsPatch(patch, "com.Axolotl.rimworld.mod", "MoeLotlResearchProjectDefPatch", "Postfix") ||
				   IsPatch(patch, "DMSE", "Patch_ResearchProjectDef_UnlockedDefs", "Postfix") ||
				   IsPatch(patch, "Kikohi.PipeSystem", "ResearchProjectDef_UnlockedDefs_Patch", "Postfix") ||
				   IsPatch(patch, "OskarPotocki.VEF",
					   "VanillaExpandedFramework_ResearchProjectDef_UnlockedDefs_Patch", "Postfix") ||
				   IsPatch(patch, "com.VQETheGenerator",
					   "VanillaQuestsExpandedTheGenerator_ResearchProjectDef_UnlockedDefs_Patch", "Postfix");
		}

		private static bool IsPatch(Patch patch, string owner, string typeName, string methodName)
		{
			return patch.owner == owner && patch.PatchMethod?.DeclaringType?.Name == typeName &&
				   patch.PatchMethod.Name == methodName;
		}

		private static bool IsCompatibleBiomePatch(MethodBase target, Patch patch)
		{
			return target == AccessTools.Method(typeof(BiomeDef), nameof(BiomeDef.CommonalityOfAnimal)) &&
				   IsPatch(patch, "com.alphaanimals", "AlphaAnimals_BiomeDef_CommonalityOfAnimal_Patch",
					   "MultiplyAlphaAnimalCommonality");
		}

		private static void CollectCompatible(List<string> results, Func<MethodBase, Patch, bool> compatiblePatch,
			params MethodBase[] targets)
		{
			for (var i = 0; i < targets.Length; i++)
				PatchConflictGuard.CollectForeignConflicts(targets[i], true, results, compatiblePatch);
		}

		/// <summary>
		/// Collects every foreign patch on the targets, including postfixes, matching the old
		/// has-any-patch check.
		/// </summary>
		private static void Collect(List<string> results, params MethodBase[] targets)
		{
			for (var i = 0; i < targets.Length; i++)
				PatchConflictGuard.CollectForeignConflicts(targets[i], includeAll: true, results);
		}
	}
}