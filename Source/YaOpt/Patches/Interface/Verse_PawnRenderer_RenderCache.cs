using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Replaces the single <c>PawnRenderTree.ParallelPreDraw</c> call inside <c>PawnRenderer.RenderCache</c>
	/// with <see cref="PortraitPreDrawBatcher.ParallelPreDrawOrSkip"/>, which skips the repeat main-thread
	/// pre-draw when a matching worker batch already prepared the tree.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla <c>RenderCache</c> calls <c>renderTree.ParallelPreDraw(drawParms)</c> once per cached
	/// portrait render (IL_0151 in the 1.7 body). The call site loads the renderer's <c>renderTree</c>
	/// field as the instance, then pushes the by-value <see cref="PawnDrawParms"/>; the replacement is a
	/// static method taking the tree and the parms in that order, so the evaluation stack stays balanced
	/// with no instruction inserted or removed.
	/// </para>
	/// <para>
	/// Exactly one matching <c>callvirt</c> is required. A missing target, a signature mismatch, zero or
	/// several matches leaves the materialized original list untouched and writes the option's skip marker.
	/// </para>
	/// </remarks>
	[HarmonyPatch(typeof(PawnRenderer), nameof(PawnRenderer.RenderCache))]
	internal static class Verse_PawnRenderer_RenderCache
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || !settings.OptPortraitPreDrawBatching.Enabled)
				return false;

			if (!PortraitPreDrawBatcher.EnsureBound())
			{
				// EnsureBound already recorded the shared binding failure; this site does not need to
				// duplicate it.
				return false;
			}

			return true;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase method)
		{
			var codes = new List<CodeInstruction>(instructions);

			var target = AccessTools.Method(typeof(PawnRenderTree), nameof(PawnRenderTree.ParallelPreDraw),
				new[] { typeof(PawnDrawParms) });
			var replacement = AccessTools.Method(typeof(PortraitPreDrawBatcher),
				nameof(PortraitPreDrawBatcher.ParallelPreDrawOrSkip));

			if (target == null || replacement == null)
				return Fallback(codes, method, "could not resolve the ParallelPreDraw target or the replacement method");

			var parameters = replacement.GetParameters();
			if (!replacement.IsStatic || replacement.ReturnType != typeof(void) || parameters.Length != 2
				|| parameters[0].ParameterType != typeof(PawnRenderTree)
				|| parameters[1].ParameterType != typeof(PawnDrawParms))
			{
				return Fallback(codes, method, "replacement method does not match the expected tree/parms signature");
			}

			var matches = 0;
			var lastMatch = -1;
			for (var i = 0; i < codes.Count; i++)
			{
				var code = codes[i];
				if ((code.opcode == OpCodes.Callvirt || code.opcode == OpCodes.Call) && target.Equals(code.operand))
				{
					matches++;
					lastMatch = i;
				}
			}

			if (matches != 1)
				return Fallback(codes, method, "expected one ParallelPreDraw call but found " + matches);

			codes[lastMatch].opcode = OpCodes.Call;
			codes[lastMatch].operand = replacement;
			PortraitPreDrawBatcher.ClearRenderCacheSkipped();
			return codes;
		}

		private static List<CodeInstruction> Fallback(List<CodeInstruction> codes, MethodBase method, string reason)
		{
			YaOptMod.Warning("OptPortraitPreDrawBatching: " + reason + " in " +
				(method.DeclaringType?.Name + "." + method.Name) + "; RenderCache left vanilla.");
			PortraitPreDrawBatcher.ReportRenderCacheSkipped();
			YaOptGlobal.InvalidateMarkers();
			return codes;
		}
	}
}
