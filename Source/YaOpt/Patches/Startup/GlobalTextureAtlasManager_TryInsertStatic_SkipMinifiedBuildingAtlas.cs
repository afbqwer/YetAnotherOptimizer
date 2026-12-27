using HarmonyLib;
using UnityEngine;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Skips baking the minified (item-form) copy of a minifiable building's graphic into the
	/// <see cref="TextureAtlasGroup.Item"/> atlas group.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla <c>ThingDef.PostLoad</c> inserts a minifiable building's graphic into both the Building
	/// and Item groups. The minified form is drawn through <c>MinifiedThing.Print</c>, which requests
	/// <see cref="TextureAtlasGroup"/> via <c>InnerThing.def.category.ToAtlasGroup()</c> — i.e. the
	/// Building group — so the duplicate tile baked into the Item group is rarely used. This option
	/// keeps the Building insertion and only skips the Item one.
	/// </para>
	/// <para>
	/// The skipped texture is recorded through <see cref="AtlasSkipTracker"/> so the shared
	/// <c>TryGetStaticTile</c> prefix can serve any Item-group request from the Building tile without
	/// the vanilla cross-group warning. Marked <see cref="EarlyPatch"/> because static atlases are
	/// baked in <c>PlayDataLoader.DoPlayLoad</c> before the regular patch pass installs.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptSkipMinifiedBuildingAtlas"/>
	[HarmonyPatch(typeof(GlobalTextureAtlasManager), nameof(GlobalTextureAtlasManager.TryInsertStatic))]
	[EarlyPatch]
	internal static class GlobalTextureAtlasManager_TryInsertStatic_SkipMinifiedBuildingAtlas
	{
		private static bool Prepare()
		{
			return true;
		}

		private static bool Prefix(TextureAtlasGroup group, Texture2D texture)
		{
			if (YaOptGlobal.Settings.OptSkipMinifiedBuildingAtlas.Applied
				&& group == TextureAtlasGroup.Item
				&& ContentFinderRequester.requester is ThingDef def
				&& def.category == ThingCategory.Building
				&& def.Minifiable)
			{
				AtlasSkipTracker.MarkSkipped(group, texture);
				return false;
			}

			return true;
		}
	}
}
