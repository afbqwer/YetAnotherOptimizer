using HarmonyLib;
using UnityEngine;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Lets <see cref="GlobalTextureAtlasManager.TryGetStaticTile"/> use its cross-group fallback
	/// without the "found in another atlas group" warning for a texture an atlas-skip option kept
	/// out of the requested group on purpose.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A skipped insertion leaves the texture in the group another def baked it into. A draw that
	/// asks for the skipped group (a blueprint asks for Misc while its texture sits in Building) is
	/// then served by the existing fallback; passing <c>ignoreFoundInOtherAtlas</c> keeps that
	/// fallback and only drops the warning it would log on every first lookup. Marked
	/// <see cref="EarlyPatch"/> because atlases are baked before the regular patch pass installs.
	/// The tracker stays empty unless an option actually skipped something, so the check costs one
	/// dictionary count read.
	/// </para>
	/// <para>
	/// Only the warning flag changes: tile selection stays vanilla, including its first-atlas-wins
	/// order across mask and mask-less pages. A skipped texture normally falls back to the tile baked
	/// from the def that shares its texture, which carries the same mask configuration as the
	/// request.
	/// </para>
	/// </remarks>
	/// <seealso cref="AtlasSkipTracker"/>
	/// <seealso cref="YaOptSettings.OptSkipMinifiedBuildingAtlas"/>
	/// <seealso cref="YaOptSettings.OptSkipBlueprintAtlas"/>
	/// <seealso cref="YaOptSettings.OptSkipNonStackableWeaponAtlas"/>
	/// <seealso cref="YaOptSettings.OptSkipNonStackableApparelAtlas"/>
	[HarmonyPatch(typeof(GlobalTextureAtlasManager), nameof(GlobalTextureAtlasManager.TryGetStaticTile))]
	[EarlyPatch]
	internal static class GlobalTextureAtlasManager_TryGetStaticTile_AtlasSkipFallback
	{
		private static bool Prepare()
		{
			return true;
		}

		private static void Prefix(TextureAtlasGroup group, Texture2D texture, ref bool ignoreFoundInOtherAtlas)
		{
			if (!ignoreFoundInOtherAtlas && AtlasSkipTracker.IsSkipped(group, texture))
				ignoreFoundInOtherAtlas = true;
		}
	}
}