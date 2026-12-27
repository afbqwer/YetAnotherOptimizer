using HarmonyLib;
using UnityEngine;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Keeps non-stackable apparel out of the Item atlas group when the matching option is enabled.
	/// </summary>
	/// <remarks>
	/// <para>
	/// In 1.7 apparel has <c>ThingCategory.Item</c>, so it is baked into the
	/// <see cref="TextureAtlasGroup.Item"/> group. Such apparel rarely appears on a map as several
	/// identical things, so its tiles rarely batch; packing them into the Item pages mostly costs
	/// atlas page space and bake time with little rendering benefit to show for it.
	/// </para>
	/// <para>
	/// A skipped texture draws from its own texture instead of an atlas tile. Worn apparel is drawn by
	/// the pawn renderer and was never part of this static atlas path; only the ground-item insertion
	/// is affected. A texture also used by a def that is still baked keeps its atlas tile, and the shared
	/// cross-group fallback serves it through <see cref="AtlasSkipTracker"/> without the usual
	/// cross-group warning.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptSkipNonStackableApparelAtlas"/>
	[HarmonyPatch(typeof(GlobalTextureAtlasManager), nameof(GlobalTextureAtlasManager.TryInsertStatic))]
	[EarlyPatch]
	internal static class GlobalTextureAtlasManager_TryInsertStatic_SkipNonStackableApparelAtlas
	{
		private static bool Prepare()
		{
			return true;
		}

		private static bool Prefix(TextureAtlasGroup group, Texture2D texture)
		{
			if (YaOptGlobal.Settings.OptSkipNonStackableApparelAtlas.Applied
				&& group == TextureAtlasGroup.Item
				&& ContentFinderRequester.requester is ThingDef def
				&& def.IsApparel
				&& def.stackLimit <= 1)
			{
				AtlasSkipTracker.MarkSkipped(group, texture);
				return false;
			}

			return true;
		}
	}
}
