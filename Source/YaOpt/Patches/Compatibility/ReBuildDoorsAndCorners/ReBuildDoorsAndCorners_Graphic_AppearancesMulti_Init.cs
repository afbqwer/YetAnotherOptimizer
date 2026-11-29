using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches.Compatibility.ReBuildDoorsAndCorners
{
	[HarmonyPatch]
	internal static class ReBuildDoorsAndCorners_Graphic_AppearancesMulti_Init
	{
		private static MethodInfo _getAllInFolder;
		private static MethodInfo _cachedGetAllInFolder;
		private static Dictionary<string, List<Texture2D>> _folderCache;

		static MethodBase TargetMethod()
		{
			var type = TypeLookup.Get("ReBuildDoorsAndCorners.Graphic_AppearancesMulti");
			return type == null ? null : AccessTools.Method(type, "Init", new[] { typeof(GraphicRequest) });
		}

		static bool Prepare()
		{
			if (!YaOptGlobal.Settings.OptReBuildDoorsAndCornersGraphicInitCache.Enabled)
				return false;

			var type = TypeLookup.Get("ReBuildDoorsAndCorners.Graphic_AppearancesMulti");
			var init = type == null ? null : AccessTools.Method(type, "Init", new[] { typeof(GraphicRequest) });
			if (type == null || !typeof(Graphic).IsAssignableFrom(type) ||
				init == null || !init.IsPublic || init.IsStatic || init.ReturnType != typeof(void))
				return false;

			var parameters = init.GetParameters();
			if (parameters.Length != 1 || parameters[0].ParameterType != typeof(GraphicRequest))
				return false;

			_getAllInFolder = AccessTools.Method(typeof(ContentFinder<Texture2D>), "GetAllInFolder");
			_cachedGetAllInFolder = AccessTools.Method(
				typeof(ReBuildDoorsAndCorners_Graphic_AppearancesMulti_Init),
				nameof(GetAllInFolderCached));
			return _getAllInFolder != null && _cachedGetAllInFolder != null;
		}

		static void Prefix()
		{
			_folderCache = YaOptGlobal.Settings.OptReBuildDoorsAndCornersGraphicInitCache.Enabled
				? new Dictionary<string, List<Texture2D>>(StringComparer.Ordinal)
				: null;
		}

		static void Postfix()
		{
			_folderCache = null;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			foreach (var instruction in instructions)
			{
				if (CodeInstructionExtensions.Calls(instruction, _getAllInFolder))
					yield return new CodeInstruction(OpCodes.Call, _cachedGetAllInFolder);
				else
					yield return instruction;
			}
		}

		private static IEnumerable<Texture2D> GetAllInFolderCached(string folderPath)
		{
			var cache = _folderCache;
			if (cache == null || folderPath == null ||
				!YaOptGlobal.Settings.OptReBuildDoorsAndCornersGraphicInitCache.Enabled)
			{
				return ContentFinder<Texture2D>.GetAllInFolder(folderPath);
			}

			if (!cache.TryGetValue(folderPath, out var textures))
			{
				textures = ContentFinder<Texture2D>.GetAllInFolder(folderPath).ToList();
				cache.Add(folderPath, textures);
			}

			return textures;
		}
	}
}
