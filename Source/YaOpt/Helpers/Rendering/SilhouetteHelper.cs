using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Silhouette material cache keyed by the graphic the silhouette is derived from.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Keying by the graphic instead of by pawn def is what makes this table self-invalidating.
	/// <see cref="Graphic.GetColoredVersion"/> resolves through <c>GraphicDatabase</c>, which is a pure
	/// function of the graphic's type, path, shader, size and colours, so one graphic always resolves to
	/// one silhouette material. A thing that switches graphic therefore lands on a different key instead
	/// of being served the previous appearance, and nothing has to be notified or expired.
	/// </para>
	/// <para>
	/// Vanilla's key is the opposite: a def-level struct, so two things that share a def but draw
	/// different graphics share one entry and borrow each other's silhouette. That is the "same def,
	/// different look" bleed this key removes.
	/// </para>
	/// </remarks>
	internal static class SilhouetteHelper
	{
		/// <summary>
		/// The east and west silhouette materials one source graphic resolves to.
		/// </summary>
		private readonly struct SilhouetteMaterials
		{
			public readonly Material east;

			public readonly Material west;

			public SilhouetteMaterials(Material east, Material west)
			{
				this.east = east;
				this.west = west;
			}
		}

		/// <summary>
		/// Identity comparison. <see cref="Graphic"/> subclasses override <c>GetHashCode</c> to hash their
		/// path and colours, which answers the wrong question here and costs more than an identity hash.
		/// </summary>
		private sealed class GraphicReferenceComparer : IEqualityComparer<Graphic>
		{
			public static readonly GraphicReferenceComparer Instance = new GraphicReferenceComparer();

			public bool Equals(Graphic x, Graphic y)
			{
				return ReferenceEquals(x, y);
			}

			public int GetHashCode(Graphic obj)
			{
				return RuntimeHelpers.GetHashCode(obj);
			}
		}

		/// <summary>
		/// Mirrors vanilla's ceiling. Checked only when an entry is added, never on a hit.
		/// </summary>
		private const int MaximumMaterialCache = 512;

		private static readonly Dictionary<Graphic, SilhouetteMaterials> SilhouetteMaterialCache =
			new Dictionary<Graphic, SilhouetteMaterials>(MaximumMaterialCache, GraphicReferenceComparer.Instance);

		static SilhouetteHelper()
		{
			UpdateCallbackHelper.RegisterClearCacheCallback(ClearCache);
		}

		/// <summary>
		/// The table holds the graphics it was built from, and a save load rebuilds every graphic, so the
		/// table is dropped together with <c>GraphicDatabase</c>. Without this the previous game's graphics
		/// would stay reachable for the rest of the process.
		/// </summary>
		private static void ClearCache()
		{
			SilhouetteMaterialCache.Clear();
		}

		public static bool TryGetCache(Graphic source, out Material east, out Material west)
		{
			if (SilhouetteMaterialCache.TryGetValue(source, out var materials))
			{
				east = materials.east;
				west = materials.west;
				return true;
			}

			east = null;
			west = null;
			return false;
		}

		public static void AddCache(Graphic source, Material east, Material west)
		{
			if (SilhouetteMaterialCache.Count > MaximumMaterialCache)
			{
				// Vanilla clears the whole table at this point too. Refilling an entry is a GraphicDatabase
				// hit rather than a material creation - the materials stay pooled - so the refill costs a
				// lookup per drawn thing for a frame or two, not a rebuild.
				SilhouetteMaterialCache.Clear();
			}

			SilhouetteMaterialCache[source] = new SilhouetteMaterials(east, west);
		}
	}
}
