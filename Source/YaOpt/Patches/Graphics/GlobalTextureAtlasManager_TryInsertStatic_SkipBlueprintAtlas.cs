using HarmonyLib;
using UnityEngine;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Keeps generated building blueprint and install-blueprint defs out of the Misc atlas group when
	/// the matching option is enabled.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The blueprint and install-blueprint defs generated for buildings by
	/// <c>ThingDefGenerator_Buildings</c> copy the building's <c>graphicData</c> and carry
	/// <c>ThingCategory.Ethereal</c>, which maps to the <see cref="TextureAtlasGroup.Misc"/> group.
	/// Most of them therefore insert a duplicate tile for a texture the building def itself already
	/// baked into the Building group, costing bake time and atlas memory without improving the map
	/// batch.
	/// </para>
	/// <para>
	/// Only ThingDef-backed blueprints are matched: the predicate requires
	/// <c>entityDefToBuild is ThingDef</c> and excludes frames, so terrain blueprints and terrain
	/// frames keep their vanilla insertion. Drawing a blueprint asks for the Misc group, so the skipped
	/// texture falls back to the Building tile through the existing cross-group lookup; the shared
	/// tracker-backed <see cref="GlobalTextureAtlasManager.TryGetStaticTile"/> patch suppresses the
	/// warning that fallback normally logs. A blueprint-only graphic (custom
	/// <c>blueprintGraphicData</c>) simply renders from its own texture. Marked
	/// <see cref="EarlyPatch"/> because static atlases are baked before the regular patch pass installs.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptSkipBlueprintAtlas"/>
	[HarmonyPatch(typeof(GlobalTextureAtlasManager), nameof(GlobalTextureAtlasManager.TryInsertStatic))]
	[EarlyPatch]
	internal static class GlobalTextureAtlasManager_TryInsertStatic_SkipBlueprintAtlas
	{
		private static bool Prepare()
		{
			return true;
		}

		private static bool Prefix(TextureAtlasGroup group, Texture2D texture)
		{
			if (YaOptGlobal.Settings.OptSkipBlueprintAtlas.Applied
				&& group == TextureAtlasGroup.Misc
				&& ContentFinderRequester.requester is ThingDef def
				&& def.IsBlueprint
				&& !def.IsFrame
				&& def.entityDefToBuild is ThingDef)
			{
				AtlasSkipTracker.MarkSkipped(group, texture);
				return false;
			}

			return true;
		}
	}
}
