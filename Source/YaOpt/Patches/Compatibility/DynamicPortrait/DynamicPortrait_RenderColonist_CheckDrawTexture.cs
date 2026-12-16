using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace YaOpt.Patches.Compatibility.DynamicPortrait
{
	/// <summary>
	/// Replaces DynamicPortrait's portrait-texture identity probe with a type check.
	/// </summary>
	/// <remarks>
	/// <para>
	/// DynamicPortrait identifies the portrait draw by comparing the incoming texture to a fresh
	/// <c>PortraitsCache.Get(colonist, ...)</c> result. Get does dictionary lookups, a native
	/// <c>IsCreated</c> query and a Remove/Add reinsertion on every hit, so each colonist paid for two
	/// to four extra cache lookups per repaint just to classify a draw call. Within
	/// <c>DrawColonist</c> the portrait is the only <see cref="RenderTexture"/> passed to
	/// <c>GUI.DrawTexture(Rect, Texture)</c>; the other four textures are <see cref="Texture2D"/>.
	/// An <c>isinst RenderTexture</c> test is therefore equivalent and free.
	/// </para>
	/// <para>
	/// The comparison span is matched on the exact <see cref="PortraitsCache.Get"/> MethodInfo and
	/// <see cref="UnityEngine.Object.op_Equality(UnityEngine.Object, UnityEngine.Object)"/>, then
	/// replaced atomically. Any deviation leaves DynamicPortrait's method untouched.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptDynamicPortraitFastPath"/>
	[HarmonyPatch]
	internal static class DynamicPortrait_RenderColonist_CheckDrawTexture
	{
		private const string TypeName = "DynamicPortrait.RenderColonist";

		private const string MethodName = "CheckDrawTexture";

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

			return AccessTools.Method(type, MethodName, new[]
			{
				typeof(Pawn),
				typeof(Rect).MakeByRefType(),
				typeof(Rect).MakeByRefType(),
				typeof(Texture)
			});
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase method)
		{
			var list = instructions.ToList();

			var getPortrait = AccessTools.Method(typeof(PortraitsCache), nameof(PortraitsCache.Get),
				new[]
				{
					typeof(Pawn), typeof(Vector2), typeof(Rot4), typeof(Vector3), typeof(float),
					typeof(bool), typeof(bool), typeof(bool), typeof(bool),
					typeof(IReadOnlyDictionary<Apparel, Color>), typeof(Color?), typeof(bool),
					typeof(PawnHealthState?)
				});
			var equality = AccessTools.Method(typeof(UnityEngine.Object), "op_Equality",
				new[] { typeof(UnityEngine.Object), typeof(UnityEngine.Object) });

			if (getPortrait == null || equality == null)
			{
				YaOptMod.Warning($"Could not resolve the portrait identity operands in {method}; " +
					"leaving DynamicPortrait's method unchanged.");
				return list;
			}

			var getIndex = -1;
			for (var i = 0; i < list.Count; i++)
			{
				if (list[i].opcode == OpCodes.Call && Equals(list[i].operand, getPortrait))
				{
					getIndex = i;
					break;
				}
			}

			if (getIndex < 3 || getIndex + 2 >= list.Count ||
				list[getIndex].labels.Count > 0 || list[getIndex].blocks.Count > 0 ||
				list[getIndex + 1].labels.Count > 0 || list[getIndex + 1].blocks.Count > 0 ||
				list[getIndex + 1].opcode != OpCodes.Call ||
				!Equals(list[getIndex + 1].operand, equality) ||
				!IsBranch(list[getIndex + 2].opcode, OpCodes.Brfalse, OpCodes.Brfalse_S) ||
				!(list[getIndex + 2].operand is Label))
			{
				YaOptMod.Warning($"The portrait identity comparison in {method} did not match the " +
					"expected shape; leaving it unchanged.");
				return list;
			}

			// The 13 arguments of Get are pushed after the incoming texture. None of them loads
			// ldarg.3, so the nearest one scanning back is the texture itself.
			var texIndex = -1;
			for (var i = getIndex - 1; i >= 0; i--)
			{
				if (IsLdarg(list[i], 3))
				{
					texIndex = i;
					break;
				}

				if (list[i].labels.Count > 0 || list[i].blocks.Count > 0)
					break;
			}

			if (texIndex < 0 || texIndex + 2 >= getIndex)
			{
				YaOptMod.Warning($"The portrait identity comparison in {method} has no matching " +
					"texture argument; leaving it unchanged.");
				return list;
			}

			// Every instruction in the removed span must be free of branch targets and handler
			// metadata; the texture load itself is retained and keeps its labels.
			for (var i = texIndex + 1; i <= getIndex + 1; i++)
			{
				if (list[i].labels.Count > 0 || list[i].blocks.Count > 0)
				{
					YaOptMod.Warning($"The portrait identity comparison in {method} contains a " +
						"branch or handler target; leaving it unchanged.");
					return list;
				}
			}

			// Keep ldarg.3 (it carries the incoming branch label), drop the Get argument pushes,
			// the Get call and op_Equality, then use isinst on the retained texture.
			var branch = list[getIndex + 2];
			var result = new List<CodeInstruction>(list.Count - 14);
			for (var i = 0; i < list.Count; i++)
			{
				if (i > texIndex && i <= getIndex + 1)
					continue;

				if (i == getIndex + 2)
					result.Add(branch);
				else
					result.Add(list[i]);

				if (i == texIndex)
					result.Add(new CodeInstruction(OpCodes.Isinst, typeof(RenderTexture)));
			}

			return result;
		}

		private static bool IsBranch(OpCode opcode, OpCode longForm, OpCode shortForm)
		{
			return opcode == longForm || opcode == shortForm;
		}

		private static bool IsLdarg(CodeInstruction instruction, int index)
		{
			if (index == 0 && instruction.opcode == OpCodes.Ldarg_0)
				return true;
			if (index == 1 && instruction.opcode == OpCodes.Ldarg_1)
				return true;
			if (index == 2 && instruction.opcode == OpCodes.Ldarg_2)
				return true;
			if (index == 3 && instruction.opcode == OpCodes.Ldarg_3)
				return true;

			if (instruction.opcode != OpCodes.Ldarg && instruction.opcode != OpCodes.Ldarg_S)
				return false;

			return instruction.operand is byte shortIndex && shortIndex == index ||
				instruction.operand is int longIndex && longIndex == index;
		}
	}
}
