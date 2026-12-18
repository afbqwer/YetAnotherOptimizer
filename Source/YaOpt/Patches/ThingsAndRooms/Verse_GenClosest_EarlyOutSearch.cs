using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Stops <c>GenClosest.EarlyOutSearch</c> from enumerating a non-<c>ICollection</c>
	/// <c>customGlobalSearchSet</c> (a lazy iterator, a <c>HashSet</c>, and so on) only to answer
	/// whether it is empty.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>GenCollection.EnumerableNullOrEmpty</c> is O(1) only when the source is a non-generic
	/// <c>ICollection</c>. For any other source it falls back to <c>Enumerable.Any</c>, whose first
	/// <c>MoveNext</c> on a C# iterator runs the iterator body up to the first yield - or the whole
	/// scan when the iterator is empty. The fifteen iterator
	/// <c>WorkGiver_Scanner.PotentialWorkThingsGlobal</c> overrides and
	/// <c>MineAIUtility.PotentialMineables</c> all serve an undefined <see cref="ThingRequest"/>, so
	/// <c>EarlyOutSearch</c> ran that check on every call; when the iterator was non-empty,
	/// <c>ClosestThing_Global</c> then enumerated the same iterator from the start again.
	/// </para>
	/// <para>
	/// The transpiler replaces the single <c>call GenCollection.EnumerableNullOrEmpty&lt;Thing&gt;</c>
	/// (preceded by <c>ldarg.3</c>) with a call to <see cref="IsNullOrEmptyForEarlyOut"/> that also
	/// receives <c>thingReq</c>. For an undefined request a non-<c>ICollection</c> source is reported
	/// as non-empty instead of being pre-enumerated: <c>ClosestThingReachable</c> then skips the
	/// region pass (the request is undefined) and <c>ClosestThing_Global</c> enumerates the source
	/// once, returning null for an empty one. When the global search is disallowed the call still
	/// returns null; either way the result matches the vanilla early return. Requests that are not
	/// undefined and <c>ICollection</c> sources keep the vanilla check unchanged.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptClosestEarlyOutIteratorCheck"/>
	[HarmonyPatch]
	internal static class Verse_GenClosest_EarlyOutSearch
	{
		private const string SkippedKey = "YaOpt.Setting.Option.ClosestEarlyOutIteratorCheck.Skipped";

		private static readonly MethodInfo EmptyCheckOpen = typeof(GenCollection)
			.GetMethod(nameof(GenCollection.EnumerableNullOrEmpty), BindingFlags.Public | BindingFlags.Static);

		private static readonly MethodInfo Helper = typeof(Verse_GenClosest_EarlyOutSearch)
			.GetMethod(nameof(IsNullOrEmptyForEarlyOut), BindingFlags.NonPublic | BindingFlags.Static);

		/// <summary>
		/// Mirrors an install refusal into the settings row, which shows an orange marker and this reason
		/// instead of appearing enabled while the vanilla body stays in place.
		/// </summary>
		private static void ReportSkip(string reason)
		{
			var option = YaOptGlobal.Settings?.OptClosestEarlyOutIteratorCheck;
			if (option == null)
				return;

			var text = reason ?? string.Empty;
			if (option.RuntimeSkipReason == text)
				return;

			option.RuntimeSkipReason = text;
			YaOptGlobal.InvalidateMarkers();
		}

		private static void ReportSkipped()
		{
			ReportSkip(SkippedKey.Translate().ToString());
		}

		/// <summary>
		/// <c>GenClosest.EarlyOutSearch(IntVec3, Map, ThingRequest, IEnumerable&lt;Thing&gt;, Predicate&lt;Thing&gt;)</c>.
		/// </summary>
		static MethodBase TargetMethod()
		{
			return AccessTools.Method(typeof(GenClosest), "EarlyOutSearch",
				new[]
				{
					typeof(IntVec3), typeof(Map), typeof(ThingRequest), typeof(IEnumerable<Thing>),
					typeof(Predicate<Thing>)
				});
		}

		static bool Prepare()
		{
			if (YaOptGlobal.Settings.OptClosestEarlyOutIteratorCheck.Enabled != true)
			{
				ReportSkip(string.Empty);
				return false;
			}
			if (TargetMethod() == null)
			{
				YaOptMod.Warning("Closest early-out: GenClosest.EarlyOutSearch no longer has the expected " +
					"signature; the option is inactive.");
				ReportSkipped();
				return false;
			}
			if (EmptyCheckOpen == null || Helper == null)
			{
				YaOptMod.Warning("Closest early-out: GenCollection.EnumerableNullOrEmpty or the replacement " +
					"helper could not be resolved; the option is inactive.");
				ReportSkipped();
				return false;
			}
			ReportSkip(string.Empty);
			return true;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
			MethodBase __originalMethod)
		{
			var list = new List<CodeInstruction>(instructions);
			int match = -1;
			for (int i = 0; i < list.Count; i++)
			{
				var instruction = list[i];
				if (instruction.opcode != OpCodes.Call || !(instruction.operand is MethodInfo method) ||
					!method.IsGenericMethod)
					continue;
				if (method.GetGenericMethodDefinition() != EmptyCheckOpen)
					continue;
				var arguments = method.GetGenericArguments();
				if (arguments.Length != 1 || arguments[0] != typeof(Thing))
					continue;
				if (match >= 0)
				{
					YaOptMod.Warning("Closest early-out: more than one EnumerableNullOrEmpty<Thing> call in " +
						__originalMethod + "; leaving it unchanged.");
					ReportSkipped();
					return list;
				}
				match = i;
			}

			if (match < 0)
			{
				YaOptMod.Warning("Closest early-out: EnumerableNullOrEmpty<Thing> call not found in " +
					__originalMethod + "; leaving it unchanged.");
				ReportSkipped();
				return list;
			}

			if (match == 0 || list[match - 1].opcode != OpCodes.Ldarg_3)
			{
				YaOptMod.Warning("Closest early-out: unexpected instruction before the " +
					"EnumerableNullOrEmpty call in " + __originalMethod + "; leaving it unchanged.");
				ReportSkipped();
				return list;
			}

			var call = list[match];
			var loadThingRequest = new CodeInstruction(OpCodes.Ldarg_2)
			{
				labels = call.labels,
				blocks = call.blocks
			};
			var invokeHelper = new CodeInstruction(OpCodes.Call, Helper);
			list[match] = loadThingRequest;
			list.Insert(match + 1, invokeHelper);

			YaOptMod.Debug("Closest early-out: non-ICollection search set is no longer pre-enumerated in " +
				__originalMethod.Name + ".");
			ReportSkip(string.Empty);
			return list;
		}

		/// <summary>
		/// Replacement for <c>customGlobalSearchSet.EnumerableNullOrEmpty()</c> inside
		/// <c>GenClosest.EarlyOutSearch</c>. See the class remarks for the equivalence argument.
		/// </summary>
		internal static bool IsNullOrEmptyForEarlyOut(IEnumerable<Thing> customGlobalSearchSet,
			ThingRequest thingReq)
		{
			if (customGlobalSearchSet == null)
				return true;
			if (thingReq.IsUndefined && !(customGlobalSearchSet is ICollection))
				return false;
			return customGlobalSearchSet.EnumerableNullOrEmpty();
		}
	}
}
