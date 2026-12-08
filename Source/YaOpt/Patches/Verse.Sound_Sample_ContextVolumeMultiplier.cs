using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using Verse.Sound;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Points <c>Sample.ContextVolumeMultiplier</c> at the cached ambient check instead of the def walk.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The getter is asked once per sample per frame and, for map and world context sounds, ends in
	/// <c>Sample.IsAmbient</c>, which walks every sub-sound of the parent def and every mapping inside
	/// it. The walk is a pure function of the def, so the replacement answers it from a dictionary that
	/// is dropped on a def reload.
	/// </para>
	/// <para>
	/// This is an operand swap on a single <c>call</c>: the instance argument stays on the stack and the
	/// static replacement pops it and pushes the same boolean, so the stack stays balanced and no labels
	/// or exception blocks move. The transpiler declines when the call is not found exactly once, when
	/// the getter itself is rewritten by another mod, and otherwise leaves the list untouched.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptSoundAmbientCache"/>
	/// <seealso cref="SoundSampleCache"/>
	[HarmonyPatch(typeof(Sample))]
	[HarmonyPatch("get_ContextVolumeMultiplier")]
	internal static class Verse_Sound_Sample_ContextVolumeMultiplier
	{
		private static bool _warnedConflict;

		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || !settings.OptSoundAmbientCache.Enabled)
				return false;

			var target = AccessTools.PropertyGetter(typeof(Sample), "ContextVolumeMultiplier");
			if (target == null)
				return false;

			// A foreign transpiler rewrites the instruction list this replacement searches.
			var conflicts = new List<string>(1);
			PatchConflictGuard.CollectForeignTranspilers(target, conflicts);
			if (conflicts.Count != 0)
			{
				if (!_warnedConflict)
				{
					_warnedConflict = true;
					YaOptMod.Warning("Ambient volume cache declined, the getter is already transpiled: " +
						string.Join("; ", conflicts));
				}
				return false;
			}

			SoundSampleCache.EnsureHooked();
			return true;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var codes = new List<CodeInstruction>(instructions);
			var isAmbient = AccessTools.PropertyGetter(typeof(Sample), nameof(Sample.IsAmbient));
			var replacement = AccessTools.Method(typeof(SoundSampleCache), nameof(SoundSampleCache.IsAmbient));
			if (isAmbient == null || replacement == null)
			{
				YaOptMod.Warning("Ambient volume cache could not resolve Sample.IsAmbient; " +
					"leaving ContextVolumeMultiplier unchanged.");
				return codes;
			}

			var matches = 0;
			for (var i = 0; i < codes.Count; i++)
			{
				if (codes[i].opcode == OpCodes.Call && Equals(codes[i].operand, isAmbient))
					matches++;
			}

			// Vanilla has exactly one such call, in the branch that picks the game-volume multiplier.
			// A different count means the shape changed and the operand swap is no longer the whole
			// story, so the vanilla body is kept.
			if (matches != 1)
			{
				YaOptMod.Warning("Ambient volume cache expected one IsAmbient call in " +
					"Sample.ContextVolumeMultiplier and found " + matches + "; leaving it unchanged.");
				return codes;
			}

			for (var i = 0; i < codes.Count; i++)
			{
				if (codes[i].opcode != OpCodes.Call || !Equals(codes[i].operand, isAmbient))
					continue;

				var call = new CodeInstruction(OpCodes.Call, replacement);
				call.labels.AddRange(codes[i].labels);
				call.blocks.AddRange(codes[i].blocks);
				codes[i] = call;
			}
			return codes;
		}
	}
}
