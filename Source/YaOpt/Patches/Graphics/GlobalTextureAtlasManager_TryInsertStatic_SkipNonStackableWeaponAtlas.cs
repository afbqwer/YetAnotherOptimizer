using HarmonyLib;
using UnityEngine;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Keeps non-stackable weapons out of the static atlas pages.
	/// </summary>
	/// <remarks>
	/// A non-stackable weapon (<see cref="ThingDef.IsWeapon"/> with <c>stackLimit &lt;= 1</c>) rarely
	/// appears on a map as several identical things, so its Item-group tile is rarely shared for
	/// batching; packing it into the atlas mostly costs page space and bake time. The skipped texture
	/// draws from its own texture instead, and a texture that is also used by another def still baked
	/// into the atlas keeps that def's tile. Marked <see cref="EarlyPatch"/> because the static atlases
	/// are baked before the regular patch pass installs. The skipped insertion is recorded in
	/// <see cref="AtlasSkipTracker"/> so the shared <see cref="GlobalTextureAtlasManager.TryGetStaticTile"/>
	/// fallback can serve it silently.
	/// </remarks>
	/// <seealso cref="AtlasSkipTracker"/>
	/// <seealso cref="YaOptSettings.OptSkipNonStackableWeaponAtlas"/>
	[HarmonyPatch(typeof(GlobalTextureAtlasManager), nameof(GlobalTextureAtlasManager.TryInsertStatic))]
	[EarlyPatch]
	internal static class GlobalTextureAtlasManager_TryInsertStatic_SkipNonStackableWeaponAtlas
	{
		private static bool Prepare()
		{
			return true;
		}

		private static bool Prefix(TextureAtlasGroup group, Texture2D texture)
		{
			if (!YaOptGlobal.Settings.OptSkipNonStackableWeaponAtlas.Applied ||
				group != TextureAtlasGroup.Item ||
				!(ContentFinderRequester.requester is ThingDef def) ||
				!def.IsWeapon ||
				def.stackLimit > 1)
			{
				return true;
			}

			AtlasSkipTracker.MarkSkipped(group, texture);
			return false;
		}
	}
}
