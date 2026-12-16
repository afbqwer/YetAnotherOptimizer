using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches.Compatibility.DynamicPortrait
{
	/// <summary>
	/// Removes the per-call list allocation and quadratic bar-membership scan from DynamicPortrait's
	/// targeted-colonist lookup.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The method builds a three-element <c>List&lt;Thing&gt;</c> from the pawn's current job targets,
	/// then for each pawn target calls <c>GetColonistsInOrder().Contains(val)</c>. That vanilla helper
	/// rebuilds its list on every call, so N colonists targeting each other produced O(N-squared) work
	/// plus two allocations per colonist per repaint.
	/// </para>
	/// <para>
	/// Two stack-neutral IL substitutions keep the original loop body intact: the list constructor
	/// becomes a call to a reusable scratch buffer, and the get_MapUI/ldfld/GetColonistsInOrder chain
	/// plus Contains becomes a single set lookup. Both are matched on exact MethodInfo/FieldInfo
	/// operands and abandon the patch if the shape differs.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptDynamicPortraitFastPath"/>
	[HarmonyPatch]
	internal static class DynamicPortrait_Utils_GetOtherColonistInJobTarget
	{
		private const string TypeName = "DynamicPortrait.Utils";

		private const string MethodName = "GetOtherColonistInJobTarget";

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

			return AccessTools.Method(type, MethodName, new[] { typeof(Pawn) });
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase method)
		{
			var list = instructions.ToList();

			var listCtor = AccessTools.Constructor(typeof(List<Thing>), System.Type.EmptyTypes);
			var scratch = AccessTools.Method(typeof(DynamicPortraitFastPath), nameof(DynamicPortraitFastPath.GetTargetScratch));
			var getMapUi = AccessTools.PropertyGetter(typeof(Find), nameof(Find.MapUI));
			var colonistBarField = AccessTools.Field(typeof(MapInterface), nameof(MapInterface.colonistBar));
			var getInOrder = AccessTools.Method(typeof(ColonistBar), nameof(ColonistBar.GetColonistsInOrder));
			var contains = AccessTools.Method(typeof(List<Pawn>), nameof(List<Pawn>.Contains), new[] { typeof(Pawn) });
			var isBarColonist = AccessTools.Method(typeof(DynamicPortraitFastPath), nameof(DynamicPortraitFastPath.IsBarColonist));

			if (listCtor == null || scratch == null || getMapUi == null || colonistBarField == null ||
				getInOrder == null || contains == null || isBarColonist == null)
			{
				YaOptMod.Warning($"Could not resolve the targeted-colonist operands in {method}; " +
					"leaving DynamicPortrait's method unchanged.");
				return list;
			}

			var ctorIndex = -1;
			var chainIndex = -1;
			for (var i = 0; i < list.Count; i++)
			{
				if (list[i].opcode == OpCodes.Newobj && Equals(list[i].operand, listCtor))
					ctorIndex = i;

				if (i + 4 < list.Count && chainIndex < 0 &&
					list[i].opcode == OpCodes.Call && Equals(list[i].operand, getMapUi) &&
					list[i + 1].opcode == OpCodes.Ldfld && Equals(list[i + 1].operand, colonistBarField) &&
					list[i + 2].opcode == OpCodes.Callvirt && Equals(list[i + 2].operand, getInOrder) &&
					list[i + 4].opcode == OpCodes.Callvirt && Equals(list[i + 4].operand, contains))
					chainIndex = i;
			}

			if (ctorIndex < 0 || chainIndex < 0 || chainIndex + 4 >= list.Count ||
				chainIndex == ctorIndex || chainIndex + 4 == ctorIndex)
			{
				YaOptMod.Warning($"The targeted-colonist lookup in {method} did not match the expected " +
					"shape; leaving it unchanged.");
				return list;
			}

			for (var i = chainIndex; i <= chainIndex + 4; i++)
			{
				if (list[i].labels.Count > 0 || list[i].blocks.Count > 0)
				{
					YaOptMod.Warning($"The targeted-colonist lookup in {method} is a branch or handler " +
						"target; leaving it unchanged.");
					return list;
				}
			}

			if (list[ctorIndex].labels.Count > 0 || list[ctorIndex].blocks.Count > 0)
			{
				YaOptMod.Warning($"The target-list constructor in {method} is a branch or handler " +
					"target; leaving it unchanged.");
				return list;
			}

			// chainIndex..chainIndex+2 push the list; chainIndex+3 loads the pawn; chainIndex+4 is
			// Contains. Dropping the three pushes and swapping Contains keeps the stack balanced.
			var pawnLoad = list[chainIndex + 3];
			var result = new List<CodeInstruction>(list.Count - 3);
			for (var i = 0; i < list.Count; i++)
			{
				if (i >= chainIndex && i <= chainIndex + 2)
					continue;

				if (i == chainIndex + 3)
				{
					result.Add(pawnLoad);
					result.Add(new CodeInstruction(OpCodes.Call, isBarColonist));
					continue;
				}

				if (i == chainIndex + 4)
					continue;

				result.Add(i == ctorIndex
					? new CodeInstruction(OpCodes.Call, scratch)
					: list[i]);
			}

			return result;
		}
	}
}
