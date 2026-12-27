using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Remembers textures that an atlas-skip option deliberately kept out of an atlas group, so
	/// <c>GlobalTextureAtlasManager.TryGetStaticTile</c> can use its cross-group fallback silently
	/// for them.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla logs a warning when a texture is requested in one group and found in another. After
	/// an option skips a blueprint's Misc insertion, the texture still sits in the Building group
	/// the building itself baked it into, and every blueprint draw asks for Misc. The fallback is
	/// still correct in that case, so only the warning is noise.
	/// </para>
	/// <para>
	/// Records only the groups an option actually kept a texture out of, so a genuine cross-group
	/// mismatch on some other combination still logs as usual. Written during def initialization on
	/// the main thread, before <c>BakeStaticAtlases</c>; read afterwards by the map-mesh print path.
	/// Cleared when the static atlas build queue is reset ahead of the next play data load.
	/// </para>
	/// </remarks>
	internal static class AtlasSkipTracker
	{
		private static readonly Dictionary<Texture2D, int> _skippedGroups = new Dictionary<Texture2D, int>();

		/// <summary>Records that <paramref name="texture"/> was kept out of <paramref name="group"/> on purpose.</summary>
		public static void MarkSkipped(TextureAtlasGroup group, Texture2D texture)
		{
			if (texture == null)
				return;
			var bit = 1 << (int)group;
			_skippedGroups.TryGetValue(texture, out var mask);
			_skippedGroups[texture] = mask | bit;
		}

		/// <summary>
		/// True when an enabled option skipped inserting <paramref name="texture"/> into
		/// <paramref name="group"/>.
		/// </summary>
		public static bool IsSkipped(TextureAtlasGroup group, Texture2D texture)
		{
			if (texture == null || _skippedGroups.Count == 0)
				return false;
			return _skippedGroups.TryGetValue(texture, out var mask) && (mask & (1 << (int)group)) != 0;
		}

		/// <summary>Drops every record; called when the atlas build queue is cleared for a new load.</summary>
		public static void Clear()
		{
			_skippedGroups.Clear();
		}
	}
}