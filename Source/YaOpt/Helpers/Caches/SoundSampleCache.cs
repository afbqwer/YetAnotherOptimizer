using System.Collections.Generic;
using Verse;
using Verse.Sound;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Answers the two per-frame sound questions that depend only on the defs, not on the sample.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>Sample.IsAmbient</c> walks every sub-sound of the parent def and every parameter mapping in it,
	/// looking for an ambient-volume source. It is a pure function of <c>SoundDef</c> and is asked once
	/// per sample per frame from <c>ContextVolumeMultiplier</c>, which is why hundreds of live one-shots
	/// turn it into thousands of type tests per frame.
	/// </para>
	/// <para>
	/// <c>HasDynamicPitch</c> is the opposite direction: it answers once per sub-sound whether the
	/// sample's pitch can still change after its first frame. Vanilla writes <c>source.pitch</c> every
	/// frame for every sample, including the majority whose pitch is a constant product.
	/// </para>
	/// <para>
	/// Defs are treated as immutable, which is what the game's own audio caches assume. The registries are
	/// dropped through the clear-cache callback, so a def reload starts from scratch instead of holding
	/// onto def instances that were replaced.
	/// </para>
	/// </remarks>
	internal static class SoundSampleCache
	{
		private static readonly Dictionary<SoundDef, bool> AmbientByDef = new Dictionary<SoundDef, bool>();

		private static readonly Dictionary<SubSoundDef, bool> DynamicPitchBySubDef =
			new Dictionary<SubSoundDef, bool>();

		private static bool _hooked;

		/// <summary>
		/// Wires the clear-cache callback once. Safe to call from every preparation path.
		/// </summary>
		internal static void EnsureHooked()
		{
			if (_hooked)
				return;
			_hooked = true;
			UpdateCallbackHelper.RegisterClearCacheCallback(Clear);
		}

		/// <summary>
		/// Replacement for <c>Sample.IsAmbient</c> with the same answer, computed once per def.
		/// </summary>
		internal static bool IsAmbient(Sample sample)
		{
			var def = sample?.subDef?.parentDef;
			if (def == null)
				return false;
			if (AmbientByDef.TryGetValue(def, out var ambient))
				return ambient;
			ambient = ComputeAmbient(def);
			AmbientByDef[def] = ambient;
			return ambient;
		}

		/// <summary>
		/// Whether this sub-sound's pitch can differ from the value written on its first frame.
		/// </summary>
		/// <remarks>
		/// <c>resolvedPitch</c> and <c>info.pitchFactor</c> are fixed for the life of a sample, and
		/// <c>SanitizedPitch</c> only clamps, so a sample is static unless the tick-rate multiplier can
		/// move it or a mapping writes to it.
		/// </remarks>
		internal static bool HasDynamicPitch(SubSoundDef subDef)
		{
			if (subDef == null)
				return true;
			if (DynamicPitchBySubDef.TryGetValue(subDef, out var dynamicPitch))
				return dynamicPitch;
			dynamicPitch = subDef.tempoAffectedByGameSpeed || HasPitchMapping(subDef);
			DynamicPitchBySubDef[subDef] = dynamicPitch;
			return dynamicPitch;
		}

		/// <summary>
		/// Drops both registries. Registered as a clear-cache callback.
		/// </summary>
		internal static void Clear()
		{
			AmbientByDef.Clear();
			DynamicPitchBySubDef.Clear();
		}

		private static bool ComputeAmbient(SoundDef def)
		{
			var subSounds = def.subSounds;
			if (subSounds == null)
				return false;
			for (var i = 0; i < subSounds.Count; i++)
			{
				var mappings = subSounds[i]?.paramMappings;
				if (mappings == null)
					continue;
				for (var j = 0; j < mappings.Count; j++)
				{
					if (mappings[j]?.inParam is SoundParamSource_AmbientVolume)
						return true;
				}
			}
			return false;
		}

		private static bool HasPitchMapping(SubSoundDef subDef)
		{
			var mappings = subDef.paramMappings;
			if (mappings == null)
				return false;
			for (var i = 0; i < mappings.Count; i++)
			{
				if (mappings[i]?.outParam is SoundParamTarget_Pitch)
					return true;
			}
			return false;
		}
	}
}
