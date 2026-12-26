using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;
using UnlockedHeader = RimWorld.ResearchPrerequisitesUtility.UnlockedHeader;

namespace YaOpt.Helpers
{
	/// <summary>
	///     Cached lookups for the database-scanning properties used by the recipes and research UI.
	/// </summary>
	/// <remarks>
	///     Keep this type free of static initialisers: reading the fields from the patches must
	///     never trigger a build. The build is owned by <see cref="Build" />, which runs once after
	///     all defs are loaded and before the first <c>[StaticConstructorOnStartup]</c>.
	/// </remarks>
	internal static class DefLookupIndex
	{
		/// <summary>
		/// Def -> the recipes whose <c>recipeUsers</c> name it, i.e. the part of
		/// <see cref="ThingDef.AllRecipes" /> that needs a scan of the recipe database.
		/// </summary>
		/// <remarks>
		/// The def's own <c>recipes</c> are deliberately not cached: they live on the def, so reading
		/// them costs nothing and stays correct when a mod appends a generated recipe to them.
		/// </remarks>
		internal static Dictionary<ThingDef, List<RecipeDef>> ByDef;

		/// <summary>Recipe -> users, i.e. what RecipeDef.AllRecipeUsers computes.</summary>
		/// <remarks>
		/// The values wrap <see cref="_userLists" />, so appending there also grows what callers of
		/// the getter received earlier.
		/// </remarks>
		internal static Dictionary<RecipeDef, ReadOnlyCollection<ThingDef>> UsersByRecipe;

		/// <summary>Def -> projects unlocking it, i.e. what ComputeResearchPrerequisites computes.</summary>
		internal static Dictionary<Def, List<ResearchProjectDef>> PrerequisitesByDef;

		/// <summary>Project -> defs it unlocks, i.e. what ResearchProjectDef.UnlockedDefs computes.</summary>
		internal static Dictionary<ResearchProjectDef, List<Def>> DefsByProject;

		/// <summary>
		///     Project -> the grouped "Unlocks" panel entries, i.e. what
		///     ResearchPrerequisitesUtility.UnlockedDefsGroupedByPrerequisites computes.
		/// </summary>
		internal static Dictionary<ResearchProjectDef, List<Pair<UnlockedHeader, List<Def>>>>
			UnlockedGroupsByProject;

		internal static bool PrerequisitesPatched;
		internal static bool GroupsPatched;

		/// <summary>
		/// Milliseconds the precomputed group pass took in the last build. It is the only part of the
		/// index that grows faster than the database, so its cost is reported beside the total.
		/// </summary>
		internal static long LastGroupsMilliseconds;

		/// <summary>
		/// How often the index is rebuilt because the database changed after startup. A mod that keeps
		/// creating defs at runtime would otherwise re-index on every addition.
		/// </summary>
		private const int MaxLiveRebuilds = 4;

		private static bool _built;
		private static bool _stale;

		private static int _liveRebuilds;

		/// <summary>AllRecipes reads answered from the index since the last build, for the log line.</summary>
		private static int _served;

		private static int _thingCount;
		private static int _recipeCount;
		private static int _projectCount;
		private static int _terrainCount;
		private static int _ritualCount;

		/// <summary>Fingerprint of the def inputs the index was built from.</summary>
		private static ulong _shape;

		private static bool _hasShape;

		/// <summary>Whether <c>ResearchProjectDef.UnlockedDefs</c> was patched when research was indexed.</summary>
		private static bool _unlockedDefsPatched;

		internal static bool IsBuilt => _built;

		/// <summary>Mutable lists behind <see cref="UsersByRecipe" />.</summary>
		private static Dictionary<RecipeDef, List<ThingDef>> _userLists;

		/// <summary>
		/// Set when a foreign patch answers <c>ThingDef.AllRecipes</c>. <see cref="ByDef" /> then holds
		/// that patch's complete output, which cannot be extended by appending to it.
		/// </summary>
		private static bool _recipesComposed;

		/// <summary>
		/// Set when a foreign patch answers <c>RecipeDef.AllRecipeUsers</c>. <see cref="UsersByRecipe" />
		/// then holds that patch's complete output and <see cref="_userLists" /> is not built.
		/// </summary>
		private static bool _usersComposed;

		/// <summary>
		/// Set when something the research index covers changed after it was built. The recipe half
		/// stays usable until the next full build.
		/// </summary>
		private static bool _researchStale;

		/// <summary>
		/// Tracks the <c>allRecipesCached</c> list last published for each def together with the
		/// managed recipes it should hold, so the startup prefill can update it in place and keep
		/// recipes other mods appended straight to the list, and <see cref="Release" /> can hand it
		/// back to vanilla.
		/// </summary>
		private static Dictionary<ThingDef, RecipeCacheStamp> _recipeCacheStamps;

		private static AccessTools.FieldRef<List<RecipeDef>, int> _recipeListVersion;
		private static bool _recipeListVersionResolved;

		private struct RecipeCacheStamp
		{
			public List<RecipeDef> List;
			public List<RecipeDef> Managed;
			public List<RecipeDef> Extras;
			public int Version;
		}

		/// <summary>
		///     Whether <see cref="ByDef" /> and <see cref="UsersByRecipe" /> still describe the database.
		/// </summary>
		/// <remarks>
		///     A mod may create <see cref="RecipeDef" />s or <see cref="ThingDef" />s after the index was
		///     built. That is what happens during the constructor pass, which is also where mods read
		///     these lookups, so dropping the index there removes the cache for the whole pass - the one
		///     place it is worth the most. Growth is appended instead: <see cref="DefDatabase{T}.Add" />
		///     appends and assigns <see cref="Def.index" />, so the new entries are the tail of each list.
		///     <para>
		///     What a tail append cannot express - a removal, a reload, a foreign patch composing the
		///     results itself - falls back to a rebuild.
		///     </para>
		/// </remarks>
		internal static bool RecipeIndexCurrent
		{
			get
			{
				if (!_built)
					return false;

				if (RecipeCountsMatch())
				{
					// Only the research side moved, so the recipe lists are still exact.
					if (!ResearchCountsMatch())
						_researchStale = true;

					return true;
				}

				if (TryAppendNewDefs())
					return true;

				// A foreign patch composed the answers, so they cannot be extended. They are still
				// correct for the defs that existed when the index was built, and BuildRecipes sends
				// the ones created later to vanilla, so growth is not a reason to drop anything.
				if ((_recipesComposed || _usersComposed) && NoRemoval())
					return true;

				if (!_stale)
				{
					_stale = true;
					RebuildForChangedDatabase();
				}

				return false;
			}
		}

		private static bool NoRemoval()
		{
			return _recipeCount <= DefDatabase<RecipeDef>.DefCount &&
				   _thingCount <= DefDatabase<ThingDef>.DefCount;
		}

		/// <summary>
		///     Whether the research half of the index still describes the database.
		/// </summary>
		/// <remarks>
		///     Kept apart from <see cref="RecipeIndexCurrent" /> so a change the research index cannot
		///     absorb, such as a new <see cref="TerrainDef" />, does not take the recipe cache down with it.
		/// </remarks>
		internal static bool ResearchIndexCurrent
		{
			get
			{
				if (_built && !_researchStale && RecipeCountsMatch() && ResearchCountsMatch())
					return true;

				// During a load the rebuild queued at the end of the constructor pass covers this.
				if (Current.ProgramState == ProgramState.Playing && !_stale)
				{
					_stale = true;
					RebuildForChangedDatabase();
				}

				return false;
			}
		}

		/// <summary>
		/// Composes <see cref="ThingDef.AllRecipes" /> for a def: its own recipes first, then the ones
		/// whose <c>recipeUsers</c> name it, both in vanilla order.
		/// </summary>
		/// <returns>Null when the index does not cover this def, so vanilla has to answer.</returns>
		internal static List<RecipeDef> BuildRecipes(ThingDef def)
		{
			// A foreign patch owns the answer, so the index holds its complete output and nothing can
			// be composed around it.
			if (_recipesComposed)
			{
				if (ByDef.TryGetValue(def, out var patched))
					return new List<RecipeDef>(patched);

				// A def the patch returned nothing for had no recipes when the index was built. A def
				// created later can have some, and only the patched getter knows: let it run.
				return def.index < _thingCount ? new List<RecipeDef>() : null;
			}

			var own = def.recipes;
			var match = ByDef.TryGetValue(def, out var list) ? list : null;
			var recipes = new List<RecipeDef>((own?.Count ?? 0) + (match?.Count ?? 0));

			// Read from the def, not from a snapshot: a mod may have appended a generated recipe since
			// the index was built.
			if (own != null)
				recipes.AddRange(own);
			if (match != null)
				recipes.AddRange(match);

			return recipes;
		}

		/// <summary>
		/// Fills every def's private <c>allRecipesCached</c> from the index once the constructor pass is
		/// over (or refreshes one published earlier during the pass) without replacing list instances,
		/// so the getter never has to scan the recipe database during play.
		/// </summary>
		/// <remarks>
		/// During the pass <see cref="Patches.Early.Verse_ThingDef_AllRecipes_Index" /> answers first
		/// accesses from the index, so a constructor sees the live def lists it just changed and the
		/// getter is detached right after this prefill.
		/// <para>
		/// This replaces the old always-installed prefix that did the same work on every call,
		/// turning a one-field getter into a method Harmony can no longer inline.
		/// </para>
		/// <para>
		/// Called from <see cref="DefLookupCacheHelper.RebuildAfterConstructors" />, i.e. after every
		/// <c>[StaticConstructorOnStartup]</c> has run: a constructor may still append a recipe to a
		/// def, and filling earlier would freeze that def's list before the append.
		/// </para>
		/// </remarks>
		internal static void PrefillAllRecipes()
		{
#if YAOPT_DEF_LOOKUP_PROBE
			var probeStart = DefLookupProbe.BeginPrefill();
#endif
			if (ByDef == null || !RecipeIndexCurrent)
			{
#if YAOPT_DEF_LOOKUP_PROBE
				DefLookupProbe.EndPrefill(probeStart);
#endif
				return;
			}

			var defs = DefDatabase<ThingDef>.AllDefsListForReading;
			for (var i = 0; i < defs.Count; i++)
				ReconcileRecipes(defs[i]);
#if YAOPT_DEF_LOOKUP_PROBE
			DefLookupProbe.EndPrefill(probeStart);
#endif
		}

		/// <summary>
		/// Publishes the first <see cref="ThingDef.AllRecipes" /> answer for a def during the
		/// constructor pass and records what the index considers managed on that list.
		/// </summary>
		internal static void AssignInitialRecipes(ThingDef def, List<RecipeDef> recipes)
		{
			var published = new List<RecipeDef>(recipes);
			def.allRecipesCached = published;
			RememberRecipes(def, published, recipes, null);
		}

		/// <summary>
		/// Brings a def's <see cref="ThingDef.allRecipesCached" /> in line with the index without
		/// replacing the list instance, so recipes other mods appended straight to that list survive.
		/// </summary>
		/// <remarks>
		/// The managed recipes are the index's answer. Anything present in the published list that the
		/// managed set does not account for is kept, in its original order. When the list is unchanged
		/// since the last reconcile it is left untouched. Startup only: the constructor pass is over
		/// before the lists are read during play.
		/// </remarks>
		private static void ReconcileRecipes(ThingDef def)
		{
			var managed = BuildRecipes(def);
			if (managed == null)
				return;

			var published = def.allRecipesCached;
			if (published == null)
			{
				var filled = new List<RecipeDef>(managed);
				def.allRecipesCached = filled;
				RememberRecipes(def, filled, managed, null);
				return;
			}

			var extras = FindPreservedRecipes(def, published, managed);
			if (extras != null && managed.Count > 0)
				extras = SubtractRecipes(extras, managed);
			if (MatchesRecipes(published, managed, extras))
			{
				RememberRecipes(def, published, managed, extras);
				return;
			}

			published.Clear();
			published.AddRange(managed);
			if (extras != null && extras.Count > 0)
			{
				published.AddRange(extras);
				YaOptMod.Debug($"Def lookup index: kept {extras.Count} externally added recipe(s) on {def.defName}.");
			}

			RememberRecipes(def, published, managed, extras != null && extras.Count > 0 ? extras : null);
		}

		/// <summary>
		/// Finds what the published list holds beyond what the index manages. With a matching stamp
		/// the difference is taken against the previous managed set, so a managed recipe removed from
		/// the def is not mistaken for an external addition.
		/// </summary>
		private static List<RecipeDef> FindPreservedRecipes(ThingDef def, List<RecipeDef> published, List<RecipeDef> managed)
		{
			if (_recipeCacheStamps != null && _recipeCacheStamps.TryGetValue(def, out var stamp) &&
				ReferenceEquals(stamp.List, published) && stamp.Managed != null)
				return ExtrasOf(stamp);

			// Without a managed set to compare against there is no way to tell an external append from
			// the old answer, so preserve nothing rather than duplicating the whole list.
			return managed != null ? SubtractRecipes(published, managed) : null;
		}

		private static List<RecipeDef> SubtractRecipes(List<RecipeDef> source, List<RecipeDef> subtract)
		{
			if (source == null || source.Count == 0)
				return null;

			if (subtract == null || subtract.Count == 0)
				return new List<RecipeDef>(source);

			var counts = new Dictionary<RecipeDef, int>(subtract.Count);
			var nullCount = 0;
			for (var i = 0; i < subtract.Count; i++)
			{
				var recipe = subtract[i];
				if (recipe == null)
				{
					nullCount++;
					continue;
				}

				counts.TryGetValue(recipe, out var count);
				counts[recipe] = count + 1;
			}

			List<RecipeDef> extras = null;
			for (var i = 0; i < source.Count; i++)
			{
				var recipe = source[i];
				if (recipe == null)
				{
					if (nullCount > 0)
					{
						nullCount--;
						continue;
					}
				}
				else if (counts.TryGetValue(recipe, out var count) && count > 0)
				{
					counts[recipe] = count - 1;
					continue;
				}

				if (extras == null)
					extras = new List<RecipeDef>();
				extras.Add(recipe);
			}

			return extras;
		}

		private static bool MatchesRecipes(List<RecipeDef> published, List<RecipeDef> managed, List<RecipeDef> extras)
		{
			var extrasCount = extras?.Count ?? 0;
			if (published.Count != managed.Count + extrasCount)
				return false;

			for (var i = 0; i < managed.Count; i++)
			{
				if (!ReferenceEquals(published[i], managed[i]))
					return false;
			}

			for (var i = 0; i < extrasCount; i++)
			{
				if (!ReferenceEquals(published[managed.Count + i], extras[i]))
					return false;
			}

			return true;
		}

		/// <summary>
		/// Records a list the index has taken over. Every published list is tracked, including one
		/// whose managed answer is empty, so <see cref="Release" /> can hand it back to vanilla.
		/// </summary>
		private static void RememberRecipes(ThingDef def, List<RecipeDef> published, List<RecipeDef> managed, List<RecipeDef> extras)
		{
			if (_recipeCacheStamps == null)
				_recipeCacheStamps = new Dictionary<ThingDef, RecipeCacheStamp>();

			_recipeCacheStamps[def] = new RecipeCacheStamp
			{
				List = published,
				Managed = managed,
				Extras = extras,
				Version = RecipeListVersionOf(published),
			};
		}

		/// <summary>
		/// The entries a stamp's published list holds beyond what the index had put there.
		/// </summary>
		private static List<RecipeDef> ExtrasOf(RecipeCacheStamp stamp)
		{
			var version = RecipeListVersionOf(stamp.List);
			if (version >= 0 && version == stamp.Version)
				return stamp.Extras;

			return SubtractRecipes(stamp.List, stamp.Managed);
		}

		/// <summary>
		/// Records a baseline for defs whose <c>allRecipesCached</c> was filled before the index
		/// tracked it (vanilla's own cache created during def loading). Without it a recipe removed
		/// from the def later would look like an external addition on the next reconcile.
		/// </summary>
		private static void RememberBaselineRecipes()
		{
			var defs = DefDatabase<ThingDef>.AllDefsListForReading;
			for (var i = 0; i < defs.Count; i++)
			{
				var def = defs[i];
				var published = def.allRecipesCached;
				if (published == null)
					continue;

				if (_recipeCacheStamps != null && _recipeCacheStamps.ContainsKey(def))
					continue;

				var managed = BuildRecipes(def);
				if (managed == null)
					continue;

				RememberRecipes(def, published, managed, SubtractRecipes(published, managed));
			}
		}

		private static int RecipeListVersionOf(List<RecipeDef> list)
		{
			if (!_recipeListVersionResolved)
			{
				_recipeListVersionResolved = true;
				try
				{
					_recipeListVersion = AccessTools.FieldRefAccess<int>(typeof(List<RecipeDef>), "_version");
				}
				catch (Exception exception)
				{
					YaOptMod.Debug("List<RecipeDef>._version is unavailable; recipe cache reconciliation compares contents:\n" + exception);
					_recipeListVersion = null;
				}
			}

			return _recipeListVersion != null ? _recipeListVersion(list) : -1;
		}

		/// <summary>
		/// Composes <see cref="RecipeDef.AllRecipeUsers" />: the recipe's own <c>recipeUsers</c> first,
		/// then the defs whose <c>recipes</c> name it, in vanilla order.
		/// </summary>
		/// <returns>Null when the index does not cover this recipe, so vanilla has to answer.</returns>
		internal static IEnumerable<ThingDef> BuildRecipeUsers(RecipeDef recipe)
		{
			// A foreign patch owns the answer; the index holds its complete output.
			if (_usersComposed)
			{
				if (UsersByRecipe != null && UsersByRecipe.TryGetValue(recipe, out var patched))
					return patched;

				return recipe.index < _recipeCount ? Array.Empty<ThingDef>() : null;
			}

			if (_userLists == null || !_userLists.TryGetValue(recipe, out var scanned))
				return null;

			var source = recipe.recipeUsers;
			var users = new List<ThingDef>((source?.Count ?? 0) + scanned.Count);

			// Read from the recipe, not from a snapshot: a mod may have added a user since the index
			// was built. Duplicates are kept, as vanilla yields them.
			if (source != null)
				users.AddRange(source);
			users.AddRange(scanned);

			return users;
		}

		private static bool RecipeCountsMatch()
		{
			return _recipeCount == DefDatabase<RecipeDef>.DefCount &&
				   _thingCount == DefDatabase<ThingDef>.DefCount;
		}

		private static bool ResearchCountsMatch()
		{
			return _projectCount == DefDatabase<ResearchProjectDef>.DefCount &&
				   _terrainCount == DefDatabase<TerrainDef>.DefCount &&
				   _ritualCount == DefDatabase<PsychicRitualDef>.DefCount;
		}

		/// <summary>
		/// Indexes the defs that appeared since the last build, in place.
		/// </summary>
		/// <remarks>
		/// Appending keeps <see cref="Build" /> order intact, which is what the getters rely on:
		/// <c>ThingDef.AllRecipes</c> lists the def's own recipes first and then the recipes whose
		/// <c>recipeUsers</c> name it, both in database order, and <c>RecipeDef.AllRecipeUsers</c> lists
		/// <c>recipeUsers</c> first and then the defs that name the recipe. New defs are last in the
		/// database, so appending reproduces that order.
		/// <para>
		/// Only growth is handled. A link created between two defs that already existed - an existing
		/// recipe added to an existing def's own list, or an existing def added to an existing
		/// recipe's users - is not visible here: it changes no count and neither getter checks a
		/// version. Vanilla has the same blind spot once its per-def cache is filled, so this is no
		/// worse than no cache, but a rebuild is the only thing that picks such a link up.
		/// </para>
		/// </remarks>
		/// <returns>False when the change cannot be appended and a rebuild is required.</returns>
		private static bool TryAppendNewDefs()
		{
			// A foreign patch produced these lists, so they are its output, not a raw database view.
			if (_recipesComposed || ByDef == null || UsersByRecipe == null || _userLists == null)
				return false;

			var thingDefs = DefDatabase<ThingDef>.AllDefsListForReading;
			var recipes = DefDatabase<RecipeDef>.AllDefsListForReading;
			var things = thingDefs.Count;
			var recipeCount = recipes.Count;

			// A removal renumbers every def, so only growth can be appended.
			if (things < _thingCount || recipeCount < _recipeCount)
				return false;

			if (!ResearchCountsMatch())
				_researchStale = true;

			if (things == _thingCount && recipeCount == _recipeCount)
				return true;

			try
			{
				var seen = new HashSet<ThingDef>();

				// 1) A new def that claims an existing recipe becomes one of its users. The def's own
				//    list is not indexed at all - AllRecipes reads it live - so nothing else is needed.
				for (var i = _thingCount; i < things; i++)
				{
					var def = thingDefs[i];
					var own = def.recipes;
					if (own != null && own.Count > 0)
					{
						for (var j = 0; j < own.Count; j++)
						{
							var recipe = own[j];

							// A recipe that is not in the index either was created just now, and step 3
							// covers it, or was never added to the database, where vanilla answers.
							if (recipe != null && _userLists.TryGetValue(recipe, out var users) &&
								!users.Contains(def))
								users.Add(def);
						}
					}

					if (def.researchPrerequisites != null || def.plant?.sowResearchPrerequisites != null)
						_researchStale = true;
				}

				// 2) Existing recipes whose recipeUsers already named one of the new defs. Skipped
				//    when no def is new: a recipe alone cannot add itself to an existing def's list.
				if (things > _thingCount)
				{
					for (var i = 0; i < _recipeCount; i++)
					{
						var recipe = recipes[i];
						var users = recipe.recipeUsers;
						if (users == null || users.Count == 0)
							continue;

						for (var j = 0; j < users.Count; j++)
						{
							var def = users[j];
							if (def == null || def.index < _thingCount || !seen.Add(def))
								continue;

							if (!ByDef.TryGetValue(def, out var list))
								ByDef[def] = list = new List<RecipeDef>();
							list.Add(recipe);
						}

						seen.Clear();
					}
				}

				// 3) The new recipes: their user half is read live, so only the scanned half and the
				//    per-def match lists are indexed.
				for (var i = _recipeCount; i < recipeCount; i++)
				{
					var recipe = recipes[i];
					var source = recipe.recipeUsers;
					var users = new List<ThingDef>();
					seen.Clear();

					if (source != null)
					{
						for (var j = 0; j < source.Count; j++)
						{
							var def = source[j];
							if (def == null || !seen.Add(def))
								continue;

							if (!ByDef.TryGetValue(def, out var list))
								ByDef[def] = list = new List<RecipeDef>();
							list.Add(recipe);

							// The def's published allRecipesCached list is deliberately left alone.
							// Vanilla's cache stays stale when the database grows after it was filled,
							// and mutating a list a caller may be enumerating would throw.
						}
					}

					// Vanilla appends every def whose own recipes name this one, in database order and
					// without deduplicating against recipeUsers, so a def can appear twice. A generated
					// recipe is usually attached this way rather than through recipeUsers.
					for (var k = 0; k < things; k++)
					{
						var def = thingDefs[k];
						var own = def.recipes;
						if (own == null || own.Count == 0 || !own.Contains(recipe))
							continue;

						users.Add(def);
					}

					_userLists[recipe] = users;
					UsersByRecipe[recipe] = users.AsReadOnly();

					if (recipe.researchPrerequisite != null || recipe.researchPrerequisites != null)
						_researchStale = true;
				}

				_recipeCount = recipeCount;
				_thingCount = things;
				_stale = false;
				return true;
			}
			catch (Exception exception)
			{
				// The index may be half-applied; hand it back to vanilla instead of leaving a
				// partial state behind.
				Release();
				YaOptMod.Error($"Failed to append new defs to the lookup index:\n{exception}");
				return false;
			}
		}

		/// <summary>
		/// Rebuilds the index after a change <see cref="TryAppendNewDefs" /> could not absorb.
		/// </summary>
		/// <remarks>
		/// Callable from a getter: the drop clears <c>_built</c> before any def is read again, so
		/// <see cref="Build" /> cannot re-enter itself through the patched getters it calls.
		/// </remarks>
		private static void RebuildForChangedDatabase()
		{
			// During a load the constructor-pass postfix queues a rebuild anyway, and there the drop
			// alone is the safe answer: everything published so far may predate the change.
			if (Current.ProgramState != ProgramState.Playing)
			{
				Invalidate();
				return;
			}

			if (_liveRebuilds >= MaxLiveRebuilds)
			{
				YaOptMod.Warning("The def database keeps changing after startup, so the def lookup cache " +
								 "is off for the rest of this session.");
				// Matches the warning: stop using the index and let vanilla rebuild the recipe lists
				// from the current defs on next access.
				Release();
				return;
			}

			_liveRebuilds++;

			// Drops the index state and clears _built, which is also what keeps Build from
			// returning early on the stale snapshot. The published AllRecipes lists are left
			// untouched: vanilla's cache is stale after the database changes too, and a list a
			// caller may be enumerating must not be modified in place. A failed Build releases them.
			Invalidate();
			Build("def database changed after startup");

			if (!_built)
				Release();
		}

		/// <summary>
		/// Clears the state that is scoped to one load. Called when the play data is cleared, so a new
		/// game gets a fresh rebuild budget.
		/// </summary>
		internal static void ResetSessionState()
		{
			_liveRebuilds = 0;
			_stale = false;
			_researchStale = false;
			// Counts are compared against the next load's databases; an old snapshot would make the
			// next first build look like a rebuild.
			_thingCount = 0;
			_recipeCount = 0;
			_projectCount = 0;
			_terrainCount = 0;
			_ritualCount = 0;
			// Play data is being torn down, so the defs those stamps point at are going away too.
			_recipeCacheStamps = null;
		}

		/// <summary>
		/// Drops the index state but keeps the published <c>allRecipesCached</c> lists and their
		/// stamps, so the startup sequence of <see cref="Build" /> + <see cref="PrefillAllRecipes" />
		/// can refresh them in place and keep recipes other mods appended to them.
		/// </summary>
		/// <remarks>
		/// Only valid when a startup rebuild follows. A caller that stops using the index instead must
		/// call <see cref="Release" />, or vanilla's getter would keep returning the old snapshot. A
		/// live rebuild during play leaves the published lists as they are, matching vanilla's cache
		/// once the database changes.
		/// </remarks>
		internal static void Invalidate()
		{
			InvalidateCore();
		}

		/// <summary>
		/// Drops the index and hands every published <c>allRecipesCached</c> list back to vanilla.
		/// Lists without external additions are nulled so vanilla recomputes them from the current
		/// defs; lists other mods appended to are rebuilt and their additions re-appended.
		/// </summary>
		internal static void Release()
		{
			var stamps = _recipeCacheStamps;
			InvalidateCore();
			if (stamps == null)
			{
				_recipeCacheStamps = null;
				return;
			}

			try
			{
				foreach (var pair in stamps)
				{
					var def = pair.Key;
					var stamp = pair.Value;
					try
					{
						if (!ReferenceEquals(def.allRecipesCached, stamp.List))
							continue;

						var extras = ExtrasOf(stamp);
						// ByDef is already null, so the startup prefix lets the vanilla body run and
						// build the answer from the current def.recipes / recipeUsers.
						def.allRecipesCached = null;
						if (extras == null || extras.Count == 0)
							continue;

						var fresh = def.AllRecipes;
						if (fresh == null)
							continue;

						for (var i = 0; i < extras.Count; i++)
						{
							var recipe = extras[i];
							if (!fresh.Contains(recipe))
								fresh.Add(recipe);
						}
					}
					catch (Exception exception)
					{
						// One def failing to hand back must not leave the rest on the old snapshot.
						YaOptMod.Error($"Failed to release the recipe cache of {def?.defName}:\n{exception}");
					}
				}
			}
			finally
			{
				_recipeCacheStamps = null;
			}
		}

		private static void InvalidateCore()
		{
			// Vanilla's own caches are only ours to clear while an index is actually published. A mod
			// may append generated recipes straight to ThingDef.AllRecipes during a startup
			// constructor, so clearing them when this index was never built would drop those recipes
			// even though vanilla itself would not have cleared them.
			var clearVanillaCaches = _built;
			_built = false;
			_shape = 0;
			_hasShape = false;
			_unlockedDefsPatched = false;
			ByDef = null;
			UsersByRecipe = null;
			_userLists = null;
			_recipesComposed = false;
			_usersComposed = false;
			PrerequisitesByDef = null;
			DefsByProject = null;
			UnlockedGroupsByProject = null;
			PrerequisitesPatched = false;
			GroupsPatched = false;

			if (!clearVanillaCaches)
				return;

			Verse_RecipeDef_AllRecipeUsers.ClearCache();
			// allRecipesCached is deliberately left alone: some mods append generated recipes
			// straight to the list they got from ThingDef.AllRecipes. A rebuild refreshes the lists
			// in place; Release hands them back to vanilla.
			foreach (var recipe in DefDatabase<RecipeDef>.AllDefsListForReading)
				recipe.isSurgeryCached = null;
			foreach (var project in DefDatabase<ResearchProjectDef>.AllDefsListForReading)
				project.cachedUnlockedDefs = null;
		}

		/// <summary>Counts one <c>AllRecipes</c> read answered from the index, for the log line.</summary>
		internal static void NoteServed()
		{
			_served++;
		}

		/// <summary>
		/// Whether the database still matches the inputs the index was built from.
		/// </summary>
		/// <remarks>
		/// Covers exactly what <see cref="Build" /> reads. Only collection lengths and def indices are
		/// mixed, so the pass is O(defs) rather than O(edges); an in-place swap that keeps every list
		/// length and index identical is the one change it cannot see.
		/// </remarks>
		internal static bool ShapeMatches()
		{
			return _built && _hasShape && ComputeShape() == _shape;
		}

		/// <summary>
		/// Whether the foreign-patch composition inputs still match the ones the index was built with.
		/// </summary>
		/// <remarks>
		/// A compatible patch installed by a static constructor after the pre-constructor build does
		/// not change any def, but it does change whether the getters are composed around it. The
		/// shape alone cannot see that, so the rebuild decision has to check these too.
		/// </remarks>
		internal static bool CompatStateMatches()
		{
			if (!_built)
				return false;

			return PatchConflictGuard.HasForeignPatch(
					   AccessTools.PropertyGetter(typeof(ThingDef), nameof(ThingDef.AllRecipes))) == _recipesComposed &&
				   PatchConflictGuard.HasForeignPatch(
					   AccessTools.PropertyGetter(typeof(RecipeDef), nameof(RecipeDef.AllRecipeUsers))) == _usersComposed &&
				   PatchConflictGuard.HasForeignPatch(
					   AccessTools.Method(typeof(ResearchPrerequisitesUtility),
						   nameof(ResearchPrerequisitesUtility.ComputeResearchPrerequisites))) == PrerequisitesPatched &&
				   PatchConflictGuard.HasForeignPatch(
					   AccessTools.Method(typeof(ResearchPrerequisitesUtility),
						   nameof(ResearchPrerequisitesUtility.UnlockedDefsGroupedByPrerequisites))) == GroupsPatched &&
				   PatchConflictGuard.HasForeignPatch(
					   AccessTools.PropertyGetter(typeof(ResearchProjectDef),
						   nameof(ResearchProjectDef.UnlockedDefs))) == _unlockedDefsPatched;
		}

		private static ulong ComputeShape()
		{
			var hash = 14695981039346656037UL;
			var things = DefDatabase<ThingDef>.AllDefsListForReading;
			var recipes = DefDatabase<RecipeDef>.AllDefsListForReading;
			var terrains = DefDatabase<TerrainDef>.AllDefsListForReading;
			var rituals = DefDatabase<PsychicRitualDef>.AllDefsListForReading;

			Mix(ref hash, things.Count);
			Mix(ref hash, recipes.Count);
			Mix(ref hash, terrains.Count);
			Mix(ref hash, rituals.Count);
			Mix(ref hash, DefDatabase<ResearchProjectDef>.DefCount);

			for (var i = 0; i < things.Count; i++)
			{
				var thing = things[i];
				Mix(ref hash, thing.index);
				Mix(ref hash, thing.recipes?.Count ?? -1);
				Mix(ref hash, thing.researchPrerequisites?.Count ?? -1);
				Mix(ref hash, thing.plant?.sowResearchPrerequisites?.Count ?? -1);
			}

			for (var i = 0; i < recipes.Count; i++)
			{
				var recipe = recipes[i];
				Mix(ref hash, recipe.index);
				Mix(ref hash, recipe.recipeUsers?.Count ?? -1);
				Mix(ref hash, recipe.researchPrerequisites?.Count ?? -1);
				Mix(ref hash, recipe.researchPrerequisite?.index ?? -1);
			}

			for (var i = 0; i < terrains.Count; i++)
			{
				var terrain = terrains[i];
				Mix(ref hash, terrain.index);
				Mix(ref hash, terrain.researchPrerequisites?.Count ?? -1);
			}

			for (var i = 0; i < rituals.Count; i++)
			{
				var ritual = rituals[i];
				Mix(ref hash, ritual.index);
				Mix(ref hash, ritual.researchPrerequisite?.index ?? -1);
			}

			return hash;
		}

		/// <summary>
		/// Returns the single <see cref="UnlockedHeader" /> instance for this def's "unlocked by" sequence.
		/// </summary>
		/// <remarks>
		/// The sequence is <c>prerequisitesByDef[def]</c> minus the current project, in project database
		/// order - exactly the sequence vanilla's grouping compares, because
		/// <c>UnlockedHeader.Equals</c> is a <c>SequenceEqual</c> over both lists. The hash is taken
		/// without allocating that list, so a sequence already seen costs one hash and one compare
		/// instead of a fresh list per def. The list inside a shared header is read-only for callers,
		/// which the research window is.
		/// </remarks>
		private static UnlockedHeader CanonicalHeader(List<ResearchProjectDef> unlockedByAll,
			ResearchProjectDef skip, Dictionary<ulong, List<UnlockedHeader>> headers)
		{
			var hash = SequenceHash(unlockedByAll, skip);
			if (!headers.TryGetValue(hash, out var bucket))
			{
				bucket = new List<UnlockedHeader>(1);
				headers[hash] = bucket;
			}

			for (var i = 0; i < bucket.Count; i++)
			{
				if (SequenceEquals(bucket[i].unlockedBy, unlockedByAll, skip))
					return bucket[i];
			}

			var list = new List<ResearchProjectDef>(unlockedByAll.Count);
			for (var i = 0; i < unlockedByAll.Count; i++)
			{
				if (unlockedByAll[i] != skip)
					list.Add(unlockedByAll[i]);
			}

			var created = new UnlockedHeader(list);
			bucket.Add(created);
			return created;
		}

		private static ulong SequenceHash(List<ResearchProjectDef> unlockedByAll, ResearchProjectDef skip)
		{
			var hash = 14695981039346656037UL;
			for (var i = 0; i < unlockedByAll.Count; i++)
			{
				var project = unlockedByAll[i];
				if (project != skip)
					Mix(ref hash, project.index);
			}

			return hash;
		}

		private static bool SequenceEquals(List<ResearchProjectDef> header,
			List<ResearchProjectDef> unlockedByAll, ResearchProjectDef skip)
		{
			var actual = 0;
			for (var i = 0; i < unlockedByAll.Count; i++)
			{
				var project = unlockedByAll[i];
				if (project == skip)
					continue;
				if (actual >= header.Count || header[actual] != project)
					return false;
				actual++;
			}

			return actual == header.Count;
		}

		private static void Mix(ref ulong hash, int value)
		{
			hash = (hash ^ (uint)value) * 1099511628211UL;
		}

		internal static void Build(string source)
		{
			if (_built)
				return;

			var thingDefs = DefDatabase<ThingDef>.AllDefsListForReading;
			var recipes = DefDatabase<RecipeDef>.AllDefsListForReading;
			if (thingDefs.Count == 0 || recipes.Count == 0)
			{
				// Never publish indexes built from a partial database, because they would overwrite
				// the vanilla caches with wrong lists. Release also hands earlier published lists back.
				Release();
				return;
			}

			// A previous snapshot means this is a rebuild; the delta names the mods that created
			// defs after the first index was published, which the getters answered from until now.
			var firstBuild = _recipeCount == 0;
			var addedSinceLastBuild = firstBuild
				? 0
				: recipes.Count - _recipeCount + thingDefs.Count - _thingCount;

			// A rebuild starts from scratch: if it fails, the patches must fall back to vanilla
			// instead of serving stale or partially filled indexes.
			Invalidate();

			try
			{
				var stopwatch = Stopwatch.StartNew();
				var recipeIndex = BuildRecipeIndexes(thingDefs, recipes);
				var recipeMs = stopwatch.ElapsedMilliseconds;

				// Names the mod whose patch owns the getter, so a composed index can be traced back to
				// it. A boolean prefix at high priority is not a conflict for the option, but it does
				// run before this prefix and can skip it entirely.
				var recipesConflict = PatchConflictGuard.FindForeignConflict(AccessTools.PropertyGetter(
					typeof(ThingDef), nameof(ThingDef.AllRecipes)), includeAll: true);
				var usersConflict = PatchConflictGuard.FindForeignConflict(AccessTools.PropertyGetter(
					typeof(RecipeDef), nameof(RecipeDef.AllRecipeUsers)), includeAll: true);
				var recipesPatched = recipesConflict != null;
				var usersPatched = usersConflict != null;

				ByDef = recipesPatched ? ComposeRecipeResults(thingDefs, recipeIndex.ByDef) : recipeIndex.ByDef;
				if (usersPatched)
				{
					UsersByRecipe = ComposeRecipeUserResults(recipes, recipeIndex.UsersByRecipe);
					_userLists = null;
				}
				else
				{
					// Kept so a def created later can be appended to the list a caller already holds.
					_userLists = recipeIndex.UsersByRecipe;
					UsersByRecipe = Wrap(_userLists);
				}

				_recipesComposed = recipesPatched;
				_usersComposed = usersPatched;

				var researchStart = stopwatch.ElapsedMilliseconds;
				var research = BuildResearchIndexes(thingDefs, recipes);
				var researchMs = stopwatch.ElapsedMilliseconds - researchStart;
				PrerequisitesByDef = research.PrerequisitesByDef;
				DefsByProject = research.DefsByProject;
				UnlockedGroupsByProject = research.Groups;
				PrerequisitesPatched = PatchConflictGuard.HasForeignPatch(AccessTools.Method(
					typeof(ResearchPrerequisitesUtility), nameof(ResearchPrerequisitesUtility.ComputeResearchPrerequisites)));
				GroupsPatched = PatchConflictGuard.HasForeignPatch(AccessTools.Method(
					typeof(ResearchPrerequisitesUtility),
					nameof(ResearchPrerequisitesUtility.UnlockedDefsGroupedByPrerequisites)));

				_built = true;
				_stale = false;
				_researchStale = false;
				_thingCount = thingDefs.Count;
				_recipeCount = recipes.Count;
				_projectCount = DefDatabase<ResearchProjectDef>.DefCount;
				_terrainCount = DefDatabase<TerrainDef>.DefCount;
				_ritualCount = DefDatabase<PsychicRitualDef>.DefCount;
				var shapeStart = stopwatch.ElapsedMilliseconds;
				_shape = ComputeShape();
				var shapeMs = stopwatch.ElapsedMilliseconds - shapeStart;
				_hasShape = true;

				// Take over lists vanilla already filled before the index tracked them, so a recipe
				// removed from the def later is not mistaken for an external addition. Only the first
				// build can do this: a rebuild runs after constructors, where an untracked list may
				// already reflect a change the new index does not, and would misclassify removals as
				// additions. Composed mode keeps the foreign patch's output and its existing behaviour.
				if (firstBuild && !_recipesComposed)
					RememberBaselineRecipes();

				YaOptMod.Log($"Def lookup index: {ByDef.Count} recipe users, {recipeIndex.UsersByRecipe.Count} recipes " +
							 $"and {DefsByProject.Count} research projects in {stopwatch.ElapsedMilliseconds} ms " +
							 $"(triggered by {source})." +
							 $" [recipe {recipeMs} ms, research {researchMs} ms of which groups " +
							 $"{LastGroupsMilliseconds} ms, shape {shapeMs} ms]" +
							 (addedSinceLastBuild == 0
								 ? string.Empty
								 : $" {addedSinceLastBuild} recipe/thing defs were created after the previous build.") +
							 (recipesConflict == null
								 ? string.Empty
								 : $" AllRecipes is also patched by {recipesConflict}.") +
							 (usersConflict == null
								 ? string.Empty
								 : $" AllRecipeUsers is also patched by {usersConflict}.") +
							 $" Served {_served} AllRecipes reads since the previous build.");

				_served = 0;
#if YAOPT_DEF_LOOKUP_PROBE
				DefLookupProbe.OnIndexBuilt(stopwatch.ElapsedMilliseconds);
#endif
			}
			catch (Exception exception)
			{
				Release();
				YaOptMod.Error($"Failed to build the def lookup index, falling back to vanilla:\n{exception}");
			}
		}

		private static (Dictionary<ThingDef, List<RecipeDef>> ByDef,
			Dictionary<RecipeDef, List<ThingDef>> UsersByRecipe) BuildRecipeIndexes(
				List<ThingDef> thingDefs, List<RecipeDef> recipes)
		{
			var index = new Dictionary<ThingDef, List<RecipeDef>>();
			var users = new HashSet<ThingDef>();

			// Vanilla appends recipeUsers matches after the def's own recipes; keep that order.
			foreach (var recipe in recipes)
			{
				if (recipe.recipeUsers == null)
					continue;

				if (recipe.recipeUsers.Count == 1)
				{
					AddUser(recipe, recipe.recipeUsers[0]);
					continue;
				}

				// Vanilla adds a recipe once per def (recipeUsers.Contains), so duplicates in the
				// list must not produce duplicate entries here either.
				users.Clear();
				for (var i = 0; i < recipe.recipeUsers.Count; i++)
				{
					if (users.Add(recipe.recipeUsers[i]))
						AddUser(recipe, recipe.recipeUsers[i]);
				}
			}

			// RecipeDef.AllRecipeUsers has no cache in vanilla; it yields recipeUsers and then scans
			// the whole ThingDef database on every access. Cache the scanned half only: recipeUsers
			// lives on the recipe and is read live by the getter.
			var usersByRecipeLists = new Dictionary<RecipeDef, List<ThingDef>>(recipes.Count);
			foreach (var recipe in recipes)
				usersByRecipeLists[recipe] = new List<ThingDef>();

			var usedRecipes = new HashSet<RecipeDef>();
			foreach (var def in thingDefs)
			{
				var own = def.recipes;
				if (own == null || own.Count == 0)
					continue;

				if (own.Count == 1)
				{
					AddDefUser(own[0], def);
					continue;
				}

				// Vanilla uses Contains here, so a recipe repeated in def.recipes yields the def once.
				usedRecipes.Clear();
				for (var i = 0; i < own.Count; i++)
				{
					if (usedRecipes.Add(own[i]))
						AddDefUser(own[i], def);
				}
			}

			return (index, usersByRecipeLists);

			void AddUser(RecipeDef recipe, ThingDef def)
			{
				if (def == null)
					return;

				if (!index.TryGetValue(def, out var list))
					index[def] = list = new List<RecipeDef>();

				list.Add(recipe);
			}

			void AddDefUser(RecipeDef recipe, ThingDef def)
			{
				if (recipe == null)
					return;

				if (!usersByRecipeLists.TryGetValue(recipe, out var list))
					usersByRecipeLists[recipe] = list = new List<ThingDef>();

				list.Add(def);
			}
		}

		private static Dictionary<ThingDef, List<RecipeDef>> ComposeRecipeResults(
			List<ThingDef> thingDefs, Dictionary<ThingDef, List<RecipeDef>> raw)
		{
			var result = new Dictionary<ThingDef, List<RecipeDef>>(thingDefs.Count);
			var managedLists = new List<RecipeDef>[thingDefs.Count];

			// Pass 1: seed the vanilla field with the raw answer and run the fully patched getter
			// once per def, then restore the field. No published list is touched here, so a throw
			// leaves every def exactly as it was for Release to hand back to vanilla.
			for (var i = 0; i < thingDefs.Count; i++)
			{
				var def = thingDefs[i];
				var own = def.recipes;
				var match = raw.TryGetValue(def, out var cached) ? cached : null;
				var seeded = new List<RecipeDef>((own?.Count ?? 0) + (match?.Count ?? 0));
				if (own != null)
					seeded.AddRange(own);
				if (match != null)
					seeded.AddRange(match);

				var published = def.allRecipesCached;
				def.allRecipesCached = seeded;
				List<RecipeDef> patched;
				try
				{
					patched = def.AllRecipes;
				}
				finally
				{
					def.allRecipesCached = published;
				}

				managedLists[i] = patched == null ? new List<RecipeDef>() : new List<RecipeDef>(patched);
			}

			// Pass 2: apply without calling into any patched getter, so it cannot fail midway.
			for (var i = 0; i < thingDefs.Count; i++)
			{
				var def = thingDefs[i];
				var managed = managedLists[i];
				var published = def.allRecipesCached;

				// Keep the list a def already published: another mod may have appended recipes to it.
				var extras = FindPreservedRecipes(def, published, null);
				if (extras != null && managed.Count > 0)
					extras = SubtractRecipes(extras, managed);
				List<RecipeDef> target;
				if (published != null)
				{
					target = published;
					if (!MatchesRecipes(target, managed, extras))
					{
						target.Clear();
						target.AddRange(managed);
						if (extras != null && extras.Count > 0)
							target.AddRange(extras);
					}
				}
				else
				{
					target = new List<RecipeDef>(managed);
				}

				def.allRecipesCached = target;
				RememberRecipes(def, target, managed, extras != null && extras.Count > 0 ? extras : null);
				if (managed.Count > 0)
					result[def] = managed;
			}

			return result;
		}

		private static Dictionary<RecipeDef, ReadOnlyCollection<ThingDef>> ComposeRecipeUserResults(
			List<RecipeDef> recipes, Dictionary<RecipeDef, List<ThingDef>> raw)
		{
			UsersByRecipe = Wrap(raw);
			var result = new Dictionary<RecipeDef, ReadOnlyCollection<ThingDef>>(recipes.Count);
			foreach (var recipe in recipes)
			{
				var patched = recipe.AllRecipeUsers;
				var users = new List<ThingDef>();
				if (patched != null)
					users.AddRange(patched);
				result[recipe] = users.AsReadOnly();
			}

			UsersByRecipe = result;
			return result;
		}

		private static (
			Dictionary<Def, List<ResearchProjectDef>> PrerequisitesByDef,
			Dictionary<ResearchProjectDef, List<Def>> DefsByProject,
			Dictionary<ResearchProjectDef, List<Pair<UnlockedHeader, List<Def>>>> Groups) BuildResearchIndexes(
				List<ThingDef> thingDefs, List<RecipeDef> recipes)
		{
			var projects = DefDatabase<ResearchProjectDef>.AllDefsListForReading;
			var byProject = new Dictionary<ResearchProjectDef, List<Def>>(projects.Count);
			foreach (var project in projects)
				byProject[project] = new List<Def>();

			// Mirrors ResearchProjectDef.UnlockedDefs source by source, in the same concatenation order,
			// so the final label sort also matches vanilla when labels are equal.
			foreach (var recipe in recipes)
			{
				AddProducts(recipe, recipe.researchPrerequisite);
				if (recipe.researchPrerequisites != null)
				{
					foreach (var project in recipe.researchPrerequisites)
						AddProducts(recipe, project);
				}
			}

			foreach (var thing in thingDefs)
			{
				if (thing.researchPrerequisites == null)
					continue;

				foreach (var project in thing.researchPrerequisites)
					Add(project, thing);
			}

			foreach (var thing in thingDefs)
			{
				var sow = thing.plant?.sowResearchPrerequisites;
				if (sow == null)
					continue;

				foreach (var project in sow)
					Add(project, thing);
			}

			foreach (var terrain in DefDatabase<TerrainDef>.AllDefsListForReading)
			{
				if (terrain.researchPrerequisites == null)
					continue;

				foreach (var project in terrain.researchPrerequisites)
					Add(project, terrain);
			}

			// Vanilla only checks the list field for surgery recipes, not researchPrerequisite.
			foreach (var recipe in recipes)
			{
				if (recipe.researchPrerequisites == null || !IsSurgery(recipe))
					continue;

				foreach (var project in recipe.researchPrerequisites)
					Add(project, recipe);
			}

			foreach (var ritual in DefDatabase<PsychicRitualDef>.AllDefsListForReading)
				Add(ritual.researchPrerequisite, ritual);

			// Seed vanilla's cache with the raw result, then run the fully patched getter once so
			// compatible research postfixes are reflected in both directions of the index.
			var unlockedDefsPatched = PatchConflictGuard.HasForeignPatch(AccessTools.PropertyGetter(
				typeof(ResearchProjectDef), nameof(ResearchProjectDef.UnlockedDefs)));
			_unlockedDefsPatched = unlockedDefsPatched;
			var defsByProject = new Dictionary<ResearchProjectDef, List<Def>>(byProject.Count);
			foreach (var pair in byProject)
			{
				var project = pair.Key;
				var raw = pair.Value.Distinct().OrderBy(def => def.label).ToList();
				if (!unlockedDefsPatched)
				{
					defsByProject[project] = raw;
					continue;
				}

				project.cachedUnlockedDefs = raw;
				var patched = project.UnlockedDefs;
				var copy = patched == null ? new List<Def>() : new List<Def>(patched);
				project.cachedUnlockedDefs = copy;
				defsByProject[project] = copy;
			}

			// Same structure ComputeResearchPrerequisites builds, in project database order.
			var prerequisitesByDef = new Dictionary<Def, List<ResearchProjectDef>>();
			foreach (var project in projects)
			{
				var defs = defsByProject[project];
				for (var i = 0; i < defs.Count; i++)
				{
					var def = defs[i];
					if (prerequisitesByDef.TryGetValue(def, out var list))
					{
						list.Add(project);
					}
					else
					{
						prerequisitesByDef[def] = new List<ResearchProjectDef> { project };
					}
				}
			}

			// Same LINQ as UnlockedDefsGroupedByPrerequisites, precomputed for every project.
			// This is the one part that is not linear in the database: a def unlocked by k projects costs
			// k headers of k-1 entries each, so the total is sum over defs of k squared, and every GroupBy
			// compares those headers with UnlockedHeader.Equals (a SequenceEqual over both lists). It is
			// timed on its own because it is the only candidate for a large mod list's seconds.
			var groupsStopwatch = Stopwatch.StartNew();
			var groups = new Dictionary<ResearchProjectDef, List<Pair<UnlockedHeader, List<Def>>>>(projects.Count);

			// One header instance per distinct "unlocked by" sequence. A tier of items is normally unlocked
			// by the same handful of projects, so the sequences repeat heavily: sharing them collapses the
			// sum-of-k-squared list allocations and puts the GroupBy on its reference-equal fast path.
			var headers = new Dictionary<ulong, List<UnlockedHeader>>();
			foreach (var project in projects)
			{
				var defs = defsByProject[project];
				var pairs = new List<Pair<Def, UnlockedHeader>>(defs.Count);
				for (var i = 0; i < defs.Count; i++)
				{
					var def = defs[i];
					pairs.Add(new Pair<Def, UnlockedHeader>(def,
						CanonicalHeader(prerequisitesByDef[def], project, headers)));
				}

				groups[project] = pairs
					.OrderBy(pair => pair.Second.unlockedBy.Count)
					.GroupBy(pair => pair.Second, pair => pair.First)
					.Select(grouped => new Pair<UnlockedHeader, List<Def>>(grouped.Key, grouped.ToList()))
					.ToList();
			}

			LastGroupsMilliseconds = groupsStopwatch.ElapsedMilliseconds;

			return (prerequisitesByDef, defsByProject, groups);

			void Add(ResearchProjectDef project, Def def)
			{
				if (project == null || def == null)
					return;

				if (!byProject.TryGetValue(project, out var list))
				{
					// A project outside the database snapshot, e.g. one created by another mod after
					// the fact. Such a def is already unsupported by the base game (no
					// ResolveReferences, no short hash); keeping its entries here only avoids
					// dropping the defs that point at it, and the patch will not serve a group for
					// it.
					byProject[project] = list = new List<Def>();
				}

				list.Add(def);
			}

			void AddProducts(RecipeDef recipe, ResearchProjectDef project)
			{
				if (project == null || recipe.products == null)
					return;

				for (var i = 0; i < recipe.products.Count; i++)
					Add(project, recipe.products[i]?.thingDef);
			}
		}

		/// <summary>
		///     Same rule as <see cref="RecipeDef.IsSurgery" />, but answered from <c>recipeUsers</c> and the
		///     scanned half, so building the research index never falls back to the vanilla
		///     full-database scan.
		/// </summary>
		private static bool IsSurgery(RecipeDef recipe)
		{
			var source = recipe.recipeUsers;
			if (source != null)
			{
				for (var i = 0; i < source.Count; i++)
				{
					if (source[i] != null && source[i].category == ThingCategory.Pawn)
						return true;
				}
			}

			if (_userLists == null || !_userLists.TryGetValue(recipe, out var scanned))
				return false;

			for (var i = 0; i < scanned.Count; i++)
			{
				if (scanned[i] != null && scanned[i].category == ThingCategory.Pawn)
					return true;
			}

			return false;
		}

		// Read-only wrappers keep callers from mutating the cached lists.
		private static Dictionary<RecipeDef, ReadOnlyCollection<ThingDef>> Wrap(
			Dictionary<RecipeDef, List<ThingDef>> lists)
		{
			var wrapped = new Dictionary<RecipeDef, ReadOnlyCollection<ThingDef>>(lists.Count);
			foreach (var pair in lists)
				wrapped[pair.Key] = pair.Value.AsReadOnly();

			return wrapped;
		}
	}
}