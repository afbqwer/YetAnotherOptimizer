using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;
using YaOpt.Helpers;
using YaOpt.Prepatch;

namespace YaOpt.Patches
{
	/// <summary>
	/// Rewrites the one <c>GetFirstHediffMatchingPart&lt;Hediff_MissingPart&gt;</c> call inside
	/// <c>HediffSet.CacheMissingPartsCommonAncestors</c> to the index-backed lookup.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The callee cannot carry this optimization. <c>GetFirstHediffMatchingPart&lt;T&gt;</c> is constrained to
	/// <c>Hediff</c>, so its <c>Hediff_MissingPart</c> and <c>Hediff_AddedPart</c> instances share one native
	/// body: a prefix on either closed instance replaces the other and then runs for every caller. That is not
	/// a theoretical loss - the missing-part prefix answers "null" for the added-part call in
	/// <c>CalculatePartEfficiency</c>, which dereferences the result and throws on the first part whose
	/// ancestor carries a prosthesis (a bionic jaw over the tongue reaches it through
	/// <c>CalculateTagEfficiency</c>). Rewriting the call site leaves the callee untouched for everyone else,
	/// including the regeneration predicate in <c>Pawn_HealthTracker</c>.
	/// </para>
	/// <para>
	/// Only the operand changes, and the replacement takes exactly the stack the call leaves behind (the
	/// <c>HediffSet</c> instance followed by the part) and returns the same type, so labels and exception
	/// blocks stay on the instruction and the evaluation stack stays balanced. Vanilla's breadth-first walk,
	/// its cached list identity and its ordering are untouched; only where a single answer comes from changes.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMissingPartsIndex"/>
	/// <seealso cref="MissingPartsIndex.GetFirstMissingPart"/>
	[ManualPatch]
	internal static class Verse_HediffSet_CacheMissingPartsCommonAncestors
	{
		/// <summary>The closed generic instance vanilla calls; matched by <see cref="MethodInfo"/> identity.</summary>
		private static MethodInfo _vanillaLookup;

		private static MethodInfo _indexedLookup;

		private static MethodInfo _transpiler;

		private static bool _matched;

		static void Patch(Harmony harmony)
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || !settings.OptMissingPartsIndex.Enabled ||
				!PrepatcherState.MissingPartsActive)
			{
				return;
			}

			var target = AccessTools.Method(typeof(HediffSet), "CacheMissingPartsCommonAncestors");
			_vanillaLookup = ResolveVanillaLookup();
			_indexedLookup = AccessTools.Method(typeof(MissingPartsIndex),
				nameof(MissingPartsIndex.GetFirstMissingPart));
			_transpiler = AccessTools.Method(typeof(Verse_HediffSet_CacheMissingPartsCommonAncestors),
				nameof(Transpiler));

			if (target == null || _vanillaLookup == null || _indexedLookup == null || _transpiler == null)
			{
				YaOptMod.Warning("Missing-parts index could not resolve the " +
					"CacheMissingPartsCommonAncestors call site; the vanilla scan is left in place.");
				return;
			}

			try
			{
				_matched = false;
				harmony.Patch(target, transpiler: new HarmonyMethod(_transpiler));
				if (_matched)
					return;

				// A pass-through transpiler would keep the method wrapped for no benefit, so a failed match
				// is removed instead of left installed. Unpatch only this patch: the method may also carry a
				// foreign transpiler that must survive.
				harmony.Unpatch(target, _transpiler);
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("Missing-parts index could not rewrite " + target + ": " + ex.Message);
			}
		}

		private static MethodInfo ResolveVanillaLookup()
		{
			var open = AccessTools.Method(typeof(HediffSet), nameof(HediffSet.GetFirstHediffMatchingPart));
			if (open == null || !open.IsGenericMethodDefinition)
				return null;
			try
			{
				return open.MakeGenericMethod(typeof(Hediff_MissingPart));
			}
			catch
			{
				return null;
			}
		}

		/// <summary>
		/// Swaps the <c>GetFirstHediffMatchingPart&lt;Hediff_MissingPart&gt;</c> callee for
		/// <see cref="MissingPartsIndex.GetFirstMissingPart"/>. Every match is counted before anything is
		/// mutated, and the method is left untouched unless exactly one call site is found.
		/// </summary>
		private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var codes = new List<CodeInstruction>(instructions);
			if (_vanillaLookup == null || _indexedLookup == null)
				return codes;

			var matches = 0;
			var lastMatch = -1;
			for (var i = 0; i < codes.Count; i++)
			{
				var code = codes[i];
				// A generic instance is always dispatched with call, never callvirt. Anything else means the
				// shape changed, and a callvirt operand swap to a static method would emit invalid IL.
				if (code.opcode != OpCodes.Call)
					continue;
				if (!_vanillaLookup.Equals(code.operand))
					continue;
				matches++;
				lastMatch = i;
			}

			if (matches != 1)
			{
				YaOptMod.Warning("Missing-parts index expected exactly one " +
					"GetFirstHediffMatchingPart<Hediff_MissingPart> call in " +
					"CacheMissingPartsCommonAncestors, found " + matches +
					". The vanilla scan is left unchanged.");
				return codes;
			}

			codes[lastMatch].operand = _indexedLookup;
			_matched = true;
			return codes;
		}
	}
}
