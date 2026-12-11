using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Gates the single <c>PortraitsCache.SetDirty(pawn)</c> call inside <c>HediffSet.DirtyCache</c> behind
	/// the appearance classifier: when the pawn's whole hediff list is cosmetic-neutral, the portrait mark
	/// is skipped; every other invalidation in the body runs unchanged.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla <c>DirtyCache</c> (214 bytes, 1.7) ends its health refreshes with
	/// <c>PortraitsCache.SetDirty(pawn)</c>. The call appears exactly once:
	/// <code>
	/// IL_002c: ldarg.0
	/// IL_002d: ldfld Verse.HediffSet::pawn
	/// IL_0032: call void RimWorld.PortraitsCache::SetDirty(class Verse.Pawn)
	/// </code>
	/// The gate swaps only that call's operand for a static method with the same single <see cref="Pawn"/>
	/// argument and void return, so the evaluation stack and every surrounding instruction stay as vanilla
	/// emitted them. No instruction is inserted, no branch is touched, and labels/exception blocks stay on
	/// the instruction they belong to.
	/// </para>
	/// <para>
	/// What stays vanilla: <c>CacheMissingPartsCommonAncestors</c>, <c>CacheThoughtsNullified</c>,
	/// <c>CacheNeeds</c>, <c>WoundOverlays.ClearCache()</c>,
	/// <c>GlobalTextureAtlasManager.TryMarkPawnFrameSetDirty</c>,
	/// <c>MeditationFocusTypeAvailabilityCache.ClearFor</c>, the cached* resets,
	/// <c>capacities.Notify_CapacityLevelsDirty</c> and <c>summaryHealth.Notify_HealthChanged</c>. Those
	/// are the map, atlas and capacity paths; the gate only withholds the portrait-cache mark when the
	/// classifier proves no hediff can have changed the portrait.
	/// </para>
	/// <para>
	/// The gate withholds the mark only while the set is invisible <i>and</i> was already invisible at the
	/// previous health refresh of that pawn. Without that second half the one frame that matters would be
	/// lost: when the last appearance-carrying hediff leaves, the set becomes all-invisible, the mark would
	/// be dropped, and the portrait would keep drawing the wound that just disappeared.
	/// </para>
	/// <para>
	/// Fail-closed install. A foreign transpiler on <c>DirtyCache</c> rewrites the instruction this gate
	/// depends on, and a foreign bool prefix can skip the original body entirely, so either one declines
	/// the whole patch and warns once, naming the patch kind and method. Foreign postfixes are safe - they
	/// still run around the unchanged body - and do not decline anything. The repo's own
	/// <see cref="Verse_HediffSet_DirtyCache"/> prefix/postfix is excluded from that foreign check; the two
	/// patches do not read each other's <c>Prepare</c> state.
	/// </para>
	/// <para>
	/// Shape validation: the operand is matched by exact <see cref="MethodInfo"/> identity, the preceding
	/// <c>ldfld</c> is checked against the <c>HediffSet.pawn</c> field and the one before it against
	/// <c>ldarg.0</c>, and exactly one match is required. A mismatch returns the materialized original
	/// list untouched and warns; the body is never half-rewritten and the result is never an empty
	/// sequence.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptHediffPortraitSkip"/>
	/// <seealso cref="YaOptSettings.HediffPortraitSkipAggressive"/>
	/// <seealso cref="HediffAppearanceClassifier"/>
	[HarmonyPatch(typeof(HediffSet), nameof(HediffSet.DirtyCache))]
	internal static class Verse_HediffSet_DirtyCache_PortraitGate
	{
		private static bool _warnedConflict;

		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || !settings.OptHediffPortraitSkip.Enabled)
				return false;

			var target = AccessTools.Method(typeof(HediffSet), nameof(HediffSet.DirtyCache));
			if (target == null)
				return false;

			var conflicts = new List<string>(1);
			PatchConflictGuard.CollectForeignTranspilersAndSkippingPrefixes(target, conflicts);
			if (conflicts.Count == 0)
				return true;

			if (!_warnedConflict)
			{
				_warnedConflict = true;
				YaOptMod.Warning("Portrait hediff skip declined: a foreign transpiler or skipping prefix " +
					"would conflict on " + target.DeclaringType?.Name + "." + target.Name + ": " +
					string.Join("; ", conflicts));
			}
			return false;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
			MethodBase method)
		{
			var codes = new List<CodeInstruction>(instructions);

			var setDirty = AccessTools.Method(typeof(PortraitsCache), nameof(PortraitsCache.SetDirty));
			var gate = AccessTools.Method(typeof(Verse_HediffSet_DirtyCache_PortraitGate),
				nameof(PortraitDirtyGate));
			var pawnField = AccessTools.Field(typeof(HediffSet), nameof(HediffSet.pawn));

			if (setDirty == null || gate == null || pawnField == null)
				return Fallback(codes, method);

			var matches = 0;
			var lastMatch = -1;
			for (var i = 0; i < codes.Count; i++)
			{
				if (codes[i].opcode != OpCodes.Call)
					continue;
				if (!setDirty.Equals(codes[i].operand))
					continue;

				// The vanilla site loads the HediffSet instance, reads its pawn field, then calls the
				// static SetDirty. Anything else means the body shape moved on; fall back rather than
				// repointing a call whose stack we did not verify.
				if (i < 2 || codes[i - 1].opcode != OpCodes.Ldfld ||
					!Equals(codes[i - 1].operand, pawnField) || codes[i - 2].opcode != OpCodes.Ldarg_0)
				{
					continue;
				}

				matches++;
				lastMatch = i;
			}

			if (matches != 1)
				return Fallback(codes, method);

			codes[lastMatch].operand = gate;
			return codes;
		}

		/// <summary>
		/// Replacement for the vanilla <c>SetDirty</c> frame: same single <see cref="Pawn"/> argument, void
		/// return. Calls the vanilla portrait mark unless the classifier proves the whole hediff list
		/// invisible in the portrait under the active tier, including the frame where that verdict changed.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		internal static void PortraitDirtyGate(Pawn pawn)
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || pawn == null || !settings.OptHediffPortraitSkip.Applied)
			{
				if (pawn != null)
					PortraitsCache.SetDirty(pawn);
				return;
			}

			var set = pawn.health?.hediffSet;
			if (set == null ||
				!HediffAppearanceClassifier.ShouldSkip(set, settings.HediffPortraitSkipAggressive))
			{
				PortraitsCache.SetDirty(pawn);
			}
		}

		private static List<CodeInstruction> Fallback(List<CodeInstruction> codes, MethodBase method)
		{
			YaOptMod.Warning("Portrait hediff skip could not locate the PortraitsCache.SetDirty call in " +
				(method.DeclaringType?.Name + "." + method.Name) + "; leaving the vanilla body unchanged.");
			return codes;
		}
	}
}
