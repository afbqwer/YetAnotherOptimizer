using HarmonyLib;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Routes the main-texture and mask lookups of <see cref="Graphic_Single"/> through
	/// <see cref="TextureCache.GetSingle"/> so a path resolved once is not looked up again for every
	/// new graphic instance.
	/// </summary>
	/// <remarks>
	/// Vanilla wraps the same path in a different postfix per call: the main texture uses the
	/// reporting overload and the mask uses the silent one. Both calls have the same
	/// <c>(string, bool)</c> shape, so one replacement can serve both and the helper keeps the
	/// vanilla error reporting intact.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptGraphicTextureCache"/>
	/// <seealso cref="Verse_Graphic_Multi_Init"/>
	[HarmonyPatch(typeof(Graphic_Single))]
	[HarmonyPatch(nameof(Graphic_Single.Init))]
	internal static class Verse_Graphic_Single_Init
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptGraphicTextureCache.Enabled;
		}

		// Ahead of GPP's fast-get transpiler (Priority.Last), so the call sites are ours.
		[HarmonyPriority(Priority.High)]
		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions as List<CodeInstruction> ?? new List<CodeInstruction>(instructions);
			var get = AccessTools.Method(typeof(ContentFinder<Texture2D>), nameof(ContentFinder<Texture2D>.Get),
				new[] { typeof(string), typeof(bool) });
			var replacement = AccessTools.Method(typeof(TextureCache), nameof(TextureCache.GetSingle),
				new[] { typeof(string), typeof(bool) });
			if (get == null || replacement == null)
			{
				YaOptMod.Warning("Could not resolve ContentFinder<Texture2D>.Get or TextureCache.GetSingle; leaving Graphic_Single.Init unchanged.");
				return codes;
			}

			var anchors = 0;
			foreach (var instruction in codes)
			{
				if (instruction.opcode == OpCodes.Call && Equals(instruction.operand, get))
					anchors++;
			}
			if (anchors != 2)
			{
				YaOptMod.Warning("Graphic_Single.Init: expected 2 ContentFinder<Texture2D>.Get call sites, found "
					+ anchors + "; leaving it unchanged.");
				return codes;
			}

			var result = new List<CodeInstruction>(codes.Count);
			foreach (var instruction in codes)
			{
				if (instruction.opcode == OpCodes.Call && Equals(instruction.operand, get))
				{
					var call = new CodeInstruction(OpCodes.Call, replacement);
					call.labels.AddRange(instruction.labels);
					call.blocks.AddRange(instruction.blocks);
					result.Add(call);
					continue;
				}
				result.Add(instruction);
			}
			return result;
		}
	}
}
