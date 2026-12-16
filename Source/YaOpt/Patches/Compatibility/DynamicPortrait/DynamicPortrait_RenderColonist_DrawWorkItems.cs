using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches.Compatibility.DynamicPortrait
{
	/// <summary>
	/// Reuses a scratch buffer for DynamicPortrait's per-colonist work-item target list.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>RenderColonist.DrawWorkItems</c> allocates a three-element <c>List&lt;Thing&gt;</c> every
	/// colonist repaint to hold the current job's three targets. The list is enumerated once and never
	/// escapes the call, so a reusable buffer removes the allocation without changing behavior.
	/// </para>
	/// <para>
	/// The constructor is matched on the exact <see cref="List{T}"/> parameterless ConstructorInfo.
	/// An unexpected shape leaves the method unchanged.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptDynamicPortraitFastPath"/>
	[HarmonyPatch]
	internal static class DynamicPortrait_RenderColonist_DrawWorkItems
	{
		private const string TypeName = "DynamicPortrait.RenderColonist";

		private const string MethodName = "DrawWorkItems";

		private static MethodBase _target;

		internal static MethodBase Target => _target ??= Resolve();

		static MethodBase TargetMethod() => Target;

		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptDynamicPortraitFastPath.Enabled && Target != null;
		}

		private static MethodBase Resolve()
		{
			var type = AccessTools.TypeByName(TypeName);
			if (type == null)
				return null;

			return AccessTools.Method(type, MethodName, new[] { typeof(Pawn), typeof(Rect).MakeByRefType() });
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase method)
		{
			var list = instructions.ToList();

			var listCtor = AccessTools.Constructor(typeof(List<Thing>), Type.EmptyTypes);
			var scratch = AccessTools.Method(typeof(DynamicPortraitFastPath), nameof(DynamicPortraitFastPath.GetWorkItemScratch));
			if (listCtor == null || scratch == null)
			{
				YaOptMod.Warning($"Could not resolve the work-item scratch operands in {method}; " +
					"leaving DynamicPortrait's method unchanged.");
				return list;
			}

			var ctorIndex = -1;
			for (var i = 0; i < list.Count; i++)
			{
				if (list[i].opcode == OpCodes.Newobj && Equals(list[i].operand, listCtor))
				{
					ctorIndex = i;
					break;
				}
			}

			if (ctorIndex < 0 || list[ctorIndex].labels.Count > 0 || list[ctorIndex].blocks.Count > 0)
			{
				YaOptMod.Warning($"The work-item target-list constructor in {method} was missing or is " +
					"a branch or handler target; leaving it unchanged.");
				return list;
			}

			list[ctorIndex] = new CodeInstruction(OpCodes.Call, scratch);
			return list;
		}
	}
}
