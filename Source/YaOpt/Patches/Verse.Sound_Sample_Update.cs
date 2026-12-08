using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using Verse;
using Verse.Sound;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Replaces <c>Sample.Update</c> with the same sequence minus the pitch write that cannot change.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla writes three native properties per sample per frame. The pitch write is the one that is
	/// usually constant: <c>resolvedPitch * info.pitchFactor</c> is fixed for the life of the sample and
	/// <c>SanitizedPitch</c> only clamps, so the value moves only when the tick-rate multiplier applies
	/// or a parameter mapping targets pitch. Both cases are answered once per sub-sound by
	/// <see cref="SoundSampleCache.HasDynamicPitch"/>.
	/// </para>
	/// <para>
	/// The creation frame always writes: <c>TryMakeAndPlay</c> reuses pooled sources, and the first
	/// frame is what overwrites whatever pitch the previous owner left on the source. The rest of the
	/// body is copied in vanilla order, including the read-back of <c>source.volume</c> for the mute
	/// decision and the whole tempo block, so volume, muting and pause behaviour are unchanged.
	/// </para>
	/// <para>
	/// A replacement prefix returning false skips every prefix ordered after it, so the patch declines
	/// when another mod already transpiles this method or has a skipping prefix on it. Postfixes and
	/// higher-priority prefixes keep working: they run around this body exactly as they ran around
	/// vanilla's.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptSoundSampleUpdate"/>
	[HarmonyPatch(typeof(Sample), nameof(Sample.Update))]
	internal static class Verse_Sound_Sample_Update
	{
		private static bool _warnedConflict;

		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || !settings.OptSoundSampleUpdate.Enabled)
				return false;

			var target = AccessTools.Method(typeof(Sample), nameof(Sample.Update));
			if (target == null)
				return false;

			var conflicts = new List<string>(1);
			PatchConflictGuard.CollectForeignSkippedByPrefix(target, Priority.Normal, conflicts);
			if (conflicts.Count != 0)
			{
				if (!_warnedConflict)
				{
					_warnedConflict = true;
					YaOptMod.Warning("Sound sample update fast path declined, a foreign patch would be " +
						"skipped by it: " + string.Join("; ", conflicts));
				}
				return false;
			}

			SoundSampleCache.EnsureHooked();
			return true;
		}

		static bool Prefix(Sample __instance)
		{
			var source = __instance.source;
			var subDef = __instance.subDef;

			// Hand a broken sample back to vanilla so it fails exactly where it used to.
			if (source == null || subDef == null)
				return true;

			if (SoundSampleCache.HasDynamicPitch(subDef) || Time.frameCount == __instance.startFrame)
			{
				source.pitch = __instance.SanitizedPitch;
			}

			__instance.ApplyMappedParameters();

			source.volume = __instance.SanitizedVolume;
			if (source.volume < 0.001f)
			{
				source.mute = true;
			}
			else
			{
				source.mute = false;
			}

			if (!subDef.tempoAffectedByGameSpeed || __instance.TestPlaying)
			{
				return false;
			}

			if (Current.ProgramState == ProgramState.Playing && Find.TickManager.Paused)
			{
				if (source.isPlaying)
				{
					source.Pause();
				}
			}
			else if (!source.isPlaying)
			{
				source.UnPause();
			}
			return false;
		}
	}
}
