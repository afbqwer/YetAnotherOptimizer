using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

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

		private const string DuplicateProviderReason = "重复的 Def 查找缓存 Mod";

		/// <summary>
		/// Gene Fabrication generates one RecipeDef per GeneDef in a static constructor and appends
		/// them directly to ThingDef.AllRecipes (vanilla's private cache), without setting
		/// RecipeDef.recipeUsers or ThingDef.recipes. The index tracks external appends now, but
		/// those recipes stay invisible to its other answers (AllRecipeUsers, research unlocks), so
		/// the option remains off for that mod list. Checked before the first index build, like
		/// <see cref="DuplicateProviderModId"/>, because compatibility defs load too late to prevent it.
		/// </summary>
		private const string GeneFabricationModId = "AmCh.Eragon.HCGeneFabrication";

		private const string GeneFabricationReason = "Gene Fabrication";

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

		private static bool _providerChecked;

		private static bool _buildDone;

		private static bool _rebuildQueued;

		/// <summary>
		/// Whether a patch may serve results for <paramref name="option" /> right now.
		/// </summary>
		/// <remarks>
		/// Only <c>Prepare()</c> calls this. The runtime getters read
		/// <see cref="OptimizationOption.Applied" /> directly, so the property chain here is paid once
		/// per patch pass instead of once per lookup.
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

			// Only the early mod-id bans are needed before the first build; the full foreign
			// patch scan runs once, after the static-constructor pass.
			ApplyEarlyBans();

			if (CanUse(YaOptGlobal.Settings.OptDefLookupCache))
				DefLookupIndex.Build(source);

			if (CanUse(YaOptGlobal.Settings.OptBiomeAnimalIndex))
				BiomeAnimalIndex.Build();

			_buildDone = true;
#if YAOPT_DEF_LOOKUP_PROBE
			DefLookupProbe.OnBuildAll(source);
#endif
		}

		internal static void InvalidateAll()
		{
			DefLookupIndex.Invalidate();
			DefLookupIndex.ResetSessionState();
			BiomeAnimalIndex.Invalidate();
			_conflictsChecked = false;
			_providerChecked = false;
			_buildDone = false;

			// Clearing the play data may bring a different patch set, so compatibility detection
			// has to run again on the next patching pass.
			YaOptGlobal.InvalidateCompatibility();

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
#if YAOPT_DEF_LOOKUP_PROBE
			DefLookupProbe.OnConstructorPassEnd(source);
#endif
			// Its own title: this is an index rebuild, not the settings pass, and sharing the pass title
			// made every launch look like it re-applied settings.
			YaOptMod.Debug("Queueing an index rebuild: " + source);
			LongEventHandler.QueueLongEvent(() =>
			{
				_rebuildQueued = false;
				if (!PlayDataLoader.Loaded)
					return;

				RebuildAfterConstructors(source);
			}, "YaOpt.Loading.RebuildingIndexes".Translate(), false, null, false);
		}

		/// <summary>
		/// Runs after the static-constructor pass. The full conflict scan is repeated only when the
		/// startup patching pass has not settled it yet; the expensive def index is rebuilt only when
		/// its recorded input shape changed.
		/// </summary>
		private static void RebuildAfterConstructors(string source)
		{
			if (!YaOptGlobal.CompatibilitySettled)
			{
				CheckConflicts();
				YaOptGlobal.MarkCompatibilitySettled();
			}

			// The biome index is cheap and has no shape guard, so refresh it unconditionally.
			if (CanUse(YaOptGlobal.Settings.OptBiomeAnimalIndex))
			{
				BiomeAnimalIndex.Invalidate();
				BiomeAnimalIndex.Build();
			}

			var useDefLookup = CanUse(YaOptGlobal.Settings.OptDefLookupCache);
			if (!useDefLookup || !DefLookupIndex.IsBuilt || !DefLookupIndex.ShapeMatches() ||
				!DefLookupIndex.CompatStateMatches())
			{
				if (useDefLookup)
				{
					// A rebuild follows at once; Invalidate keeps the published lists for PrefillAllRecipes
					// to refresh in place. Build releases them itself if it cannot complete.
					DefLookupIndex.Invalidate();
					DefLookupIndex.Build(source);
				}
				else
				{
					// The index is not going to be used: hand its published AllRecipes lists back to
					// vanilla instead of leaving the startup snapshot in place.
					DefLookupIndex.Release();
				}
			}

			// Until the pass ends, ThingDef.AllRecipes is served on first access from the index by the
			// early prefix, so a constructor that changes a def's recipes before reading it still sees
			// the live list. Detach that prefix before filling the remaining caches, or the runtime
			// getter would carry a Harmony call forever. PrefillAllRecipes re-checks the index state,
			// so an unavailable index simply leaves the caches empty and the getter builds them lazily
			// as vanilla does.
			if (useDefLookup)
			{
				DefLookupIndex.PrefillAllRecipes();
				if (!DefLookupIndex.IsBuilt)
					DefLookupIndex.Release();
			}

			Verse_ThingDef_AllRecipes_Index.Uninstall();
#if YAOPT_DEF_LOOKUP_PROBE
			DefLookupProbe.OnAfterConstructors();
#endif

			_buildDone = true;
		}

		/// <summary>
		/// Disables the affected options when the indexed lookups are already patched by another
		/// mod, or when a second def-index provider is active. Returns true when a new ban was
		/// added.
		/// </summary>
		internal static bool CheckConflicts()
		{
			if (_conflictsChecked)
				return false;

			if (ApplyEarlyBans())
			{
				_conflictsChecked = true;
				return true;
			}

			var changed = false;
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
			// was built earlier in the load. Release, not Invalidate: nothing is going to rebuild here,
			// so the published AllRecipes lists must go back to vanilla.
			if (!YaOptGlobal.Settings.OptDefLookupCache.Enabled)
				DefLookupIndex.Release();

			if (!YaOptGlobal.Settings.OptBiomeAnimalIndex.Enabled)
				BiomeAnimalIndex.Invalidate();

			if (!YaOptGlobal.Settings.OptRecipeUsersCache.Enabled)
				Verse_RecipeDef_AllRecipeUsers.ClearCache();

			_conflictsChecked = true;
			return changed;
		}

		/// <summary>
		/// Applies the mod-id bans without any patch reflection, so the first index build can honor
		/// them before any static constructor runs. Returns true when bans were added.
		/// </summary>
		private static bool ApplyEarlyBans()
		{
			if (_providerChecked)
				return false;

			var changed = false;
			if (YaOptGlobal.HasMod(DuplicateProviderModId))
			{
				HardBan(nameof(YaOptSettings.OptDefLookupCache), DuplicateProviderReason);
				HardBan(nameof(YaOptSettings.OptBiomeAnimalIndex), DuplicateProviderReason);
				HardBan(nameof(YaOptSettings.OptRecipeUsersCache), DuplicateProviderReason);
				HardBan(nameof(YaOptSettings.OptGiddyUpOffsetCache), DuplicateProviderReason);
				HardBan(nameof(YaOptSettings.OptExosuitXmlFast), DuplicateProviderReason);
				changed = true;
			}

			if (YaOptGlobal.HasMod(GeneFabricationModId))
			{
				HardBan(nameof(YaOptSettings.OptDefLookupCache), GeneFabricationReason);
				changed = true;
			}

			if (!changed)
			{
				_providerChecked = true;
				return false;
			}

			// InvalidateAll clears this guard, so set it afterwards.
			InvalidateAll();
			_providerChecked = true;
			return true;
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
				DefLookupIndex.Release();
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

			// Fortified (AOBA.Framework) appends its missile body and part defs to the list, without
			// touching what vanilla computed. The build calls the patched getter once per project and
			// snapshots the combined result, and the postfix then finds its first entry already present
			// and stops adding, so the index and the live getter stay identical.
			return IsPatch(patch, "Fortified", "Patch_ResearchProjectDef_UnlockedDefs", "Postfix") ||
				   IsPatch(patch, "com.Axolotl.rimworld.mod", "MoeLotlResearchProjectDefPatch", "Postfix") ||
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