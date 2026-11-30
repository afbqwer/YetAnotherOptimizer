using HarmonyLib;
using RimWorld.Planet;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Injects pre-render and post-render callbacks into the game update loop.
	/// </summary>
	/// <seealso cref="Helpers.UpdateCallbackHelper"/>
	[HarmonyPatch(typeof(Game))]
	[HarmonyPatch(nameof(Game.UpdatePlay))]
	internal static class Verse_Game_UpdatePlay
	{
		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var codes = new List<CodeInstruction>(instructions);

			var worldUpdate = AccessTools.Method(typeof(World), nameof(World.WorldUpdate), Type.EmptyTypes);
			var gameInfoUpdate = AccessTools.Method(typeof(GameInfo), nameof(GameInfo.GameInfoUpdate), Type.EmptyTypes);
			var preRender = AccessTools.Method(typeof(UpdateCallbackHelper), nameof(UpdateCallbackHelper.PreRender), Type.EmptyTypes);
			var postRender = AccessTools.Method(typeof(UpdateCallbackHelper), nameof(UpdateCallbackHelper.PostRender), Type.EmptyTypes);
			if (worldUpdate == null || gameInfoUpdate == null || preRender == null || postRender == null)
			{
				YaOptMod.Warning("Game.UpdatePlay render callbacks: could not resolve a vanilla or callback method; leaving the update loop unchanged.");
				return codes;
			}

			var preRenderSite = -1;
			var postRenderSite = -1;
			for (var i = 0; i < codes.Count; i++)
			{
				var code = codes[i];
				if (code.opcode != OpCodes.Callvirt || !(code.operand is MethodInfo method))
					continue;

				if (method == worldUpdate)
				{
					if (preRenderSite >= 0)
					{
						YaOptMod.Warning("Game.UpdatePlay render callbacks: multiple World.WorldUpdate call sites; leaving the update loop unchanged.");
						return codes;
					}
					preRenderSite = i;
				}
				else if (method == gameInfoUpdate)
				{
					if (postRenderSite >= 0)
					{
						YaOptMod.Warning("Game.UpdatePlay render callbacks: multiple GameInfo.GameInfoUpdate call sites; leaving the update loop unchanged.");
						return codes;
					}
					postRenderSite = i;
				}
			}

			if (preRenderSite < 0)
			{
				YaOptMod.Warning("Game.UpdatePlay render callbacks: World.WorldUpdate anchor missing; leaving the update loop unchanged.");
				return codes;
			}

			if (postRenderSite < 0)
			{
				YaOptMod.Warning("Game.UpdatePlay render callbacks: GameInfo.GameInfoUpdate anchor missing; leaving the update loop unchanged.");
				return codes;
			}

			var result = new List<CodeInstruction>(codes.Count + 2);
			for (var i = 0; i < codes.Count; i++)
			{
				result.Add(codes[i]);

				if (i == preRenderSite)
					result.Add(new CodeInstruction(OpCodes.Call, preRender));
				else if (i == postRenderSite)
					result.Add(new CodeInstruction(OpCodes.Call, postRender));
			}

			return result;
		}
	}
}
