using HarmonyLib;
using System;
using UnityEngine;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Replaces the vanilla silhouette cache lookup with a graphic-keyed one.
	/// </summary>
	/// <remarks>
	/// Vanilla builds a def-level struct as the key on every call, hashes it four times, and compares it
	/// through <see cref="ValueType.Equals(object)"/> because the struct implements no
	/// <see cref="IEquatable{T}"/>; that comparison boxes both keys and reflects over their five fields.
	/// Reading the source graphic instead is a field read, and comparing it by identity is one reference
	/// check. The graphic is also the correct key, which vanilla's def-level key is only approximating.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptSilhouette"/>
	/// <seealso cref="SilhouetteHelper"/>
	[HarmonyPatch(typeof(SilhouetteUtility))]
	[HarmonyPatch("GetCachedSilhouetteData")]
	internal static class Verse_SilhouetteUtility_GetCachedSilhouetteData
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptSilhouette.Enabled;
		}

		static bool Prefix(Thing thing, ref ValueTuple<Mesh, Material> __result)
		{
			var source = thing is Pawn pawn ? pawn.Drawer.renderer.SilhouetteGraphic : thing.Graphic;

			// Vanilla dereferences the same graphic unconditionally, so handing the call back reaches only
			// the failure it would have reached anyway. This is a guard, not a recovery path.
			if (source == null)
				return true;

			if (!SilhouetteHelper.TryGetCache(source, out var east, out var west))
			{
				var colored = source.GetColoredVersion(ShaderDatabase.Silhouette, Color.white, Color.white);
				east = colored.MatEast;
				west = colored.MatWest;
				SilhouetteHelper.AddCache(source, east, west);
			}

			__result = thing.Rotation == Rot4.West
				? new ValueTuple<Mesh, Material>(MeshPool.GridPlaneFlip(Vector2.one), west)
				: new ValueTuple<Mesh, Material>(MeshPool.GridPlane(Vector2.one), east);

			return false;
		}
	}
}
