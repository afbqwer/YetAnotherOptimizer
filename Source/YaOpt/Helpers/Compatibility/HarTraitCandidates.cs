using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using RimWorld;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Materialises Humanoid Alien Races' permitted trait list once per
	/// <see cref="PawnGenerator.GenerateTraitsFor"/> call.
	/// </summary>
	/// <remarks>
	/// HAR wraps <see cref="DefDatabase{T}.AllDefsListForReading"/> in a <c>Where</c> that runs
	/// <c>RaceRestrictionSettings.CanGetTrait</c>. That method builds a list of the pawn's backstory
	/// restrictions and runs HAR chance rolls, so the weighted sampler's second pass repeats all of it.
	/// The permitted defs only depend on the pawn during one trait generation, so they are validated once
	/// and reused. HAR's chance rolls therefore run once per candidate instead of once per sampler pass,
	/// which is explicitly outside the compatibility contract.
	/// </remarks>
	/// <seealso cref="YaOpt.YaOptSettings.OptPawnTraitsHarFastPath"/>
	/// <seealso cref="Patches.Compatibility.HumanoidAlienRaces.AlienRace_GenerateTraitsValidator"/>
	/// <seealso cref="Patches.Verse_PawnGenerator_GenerateTraitsFor"/>
	internal static class HarTraitCandidates
	{
		private static Func<TraitDef, Pawn, int, bool> _canGetTrait;

		private static MethodInfo _validator;

		internal static MethodInfo Validator => _validator;

		internal static bool Ready => _canGetTrait != null && _validator != null;

		[ThreadStatic]
		private static bool _active;

		[ThreadStatic]
		private static Pawn _pawn;

		[ThreadStatic]
		private static bool _built;

		[ThreadStatic]
		private static bool _failed;

		[ThreadStatic]
		private static List<TraitDef> _candidates;

		[ThreadStatic]
		private static List<TraitDef> _source;

		// Set once the first CanGetTrait failure is observed and never cleared until the next Configure.
		// It stops later pawns from re-entering the failing call and keeps the warning to one line.
		private static int _failedSession;

		internal static bool Configure()
		{
			MethodInfo validator = null;
			Func<TraitDef, Pawn, int, bool> canGetTrait = null;

			try
			{
				var patchesType = TypeLookup.Get("AlienRace.HarmonyPatches");
				var restrictionsType = TypeLookup.Get("AlienRace.RaceRestrictionSettings");
				if (patchesType != null && restrictionsType != null)
				{
					validator = AccessTools.Method(patchesType, "GenerateTraitsValidator",
						new[] { typeof(List<TraitDef>), typeof(Pawn) });
					var canGetTraitMethod = AccessTools.Method(restrictionsType, "CanGetTrait",
						new[] { typeof(TraitDef), typeof(Pawn), typeof(int) });
					if (validator != null && canGetTraitMethod != null)
						canGetTrait = AccessTools.MethodDelegate<Func<TraitDef, Pawn, int, bool>>(canGetTraitMethod);
				}
			}
			catch (Exception ex)
			{
				validator = null;
				canGetTrait = null;
				YaOptMod.Debug("HAR trait candidate cache unavailable: " + ex.Message);
			}

			// Publish both members only after the whole reflection pass succeeded. Clearing them first
			// would open a window where Ready is momentarily false while another thread is inside Get.
			_active = false;
			_pawn = null;
			_built = false;
			_failed = false;
			_source = null;
			Volatile.Write(ref _failedSession, 0);
			_canGetTrait = canGetTrait;
			_validator = canGetTrait != null ? validator : null;

			return _canGetTrait != null && _validator != null;
		}

		/// <summary>
		/// Opens a candidate session for <paramref name="pawn"/> unless one is already open.
		/// </summary>
		/// <returns>True when this call opened the session and must close it again.</returns>
		internal static bool Begin(Pawn pawn)
		{
			if (!Ready || _active || pawn == null || Volatile.Read(ref _failedSession) != 0)
				return false;

			_active = true;
			_pawn = pawn;
			_built = false;
			_failed = false;
			_source = null;
			return true;
		}

		internal static void End()
		{
			_active = false;
			_pawn = null;
			_built = false;
			_failed = false;
			_source = null;
			_candidates?.Clear();
		}

		/// <summary>
		/// Returns the materialised permitted trait defs, or null when the caller must run HAR's lazy
		/// validator.
		/// </summary>
		/// <remarks>
		/// Any failure inside HAR's <c>CanGetTrait</c> aborts pawn generation and, on the world generation
		/// thread, the whole faction step. Returning null instead lets the prefix leave HAR's own
		/// <c>Where</c> in place, which is the only safe answer once the fast path cannot complete. The
		/// first failure latches the whole session off: later pawns go straight to HAR's validator, one
		/// warning is logged, and the settings row shows the reason under its runtime-skip note. The
		/// thread-local latch still short-circuits the remaining draws of the failing call.
		/// </remarks>
		internal static List<TraitDef> Get(Pawn pawn, List<TraitDef> source)
		{
			if (!_active || !Ready || _failed || Volatile.Read(ref _failedSession) != 0 ||
				pawn == null || pawn != _pawn || source == null)
				return null;

			if (!_built || source != _source)
			{
				// Snapshot the delegate so a concurrent Configure cannot null it between the Ready check
				// and the loop, and skip pawns whose story tracker is not there yet: HAR dereferences it.
				var canGetTrait = _canGetTrait;
				if (canGetTrait == null || pawn.story == null)
					return null;

				if (_candidates == null)
					_candidates = new List<TraitDef>(source.Count);
				else
					_candidates.Clear();

				_built = false;
				try
				{
					for (var i = 0; i < source.Count; i++)
					{
						var trait = source[i];
						if (canGetTrait(trait, pawn, 0))
							_candidates.Add(trait);
					}
				}
				catch (Exception ex)
				{
					_candidates.Clear();
					_built = false;
					_source = null;
					_failed = true;
					Fail(ex);
					return null;
				}

				_source = source;
				_built = true;
			}

			return _candidates;
		}

		/// <summary>
		/// Turns the fast path off for the rest of the session, logs the failure once, and exposes the
		/// same reason on the settings row.
		/// </summary>
		/// <remarks>
		/// The exception is rethrown by HAR's own validator when the fallback enumerates it, so keeping
		/// the fast path installed would only repeat the same failure for every later pawn without any
		/// chance to recover. Interlocked.Exchange makes two threads that fail at once log a single line.
		/// </remarks>
		private static void Fail(Exception ex)
		{
			if (Interlocked.Exchange(ref _failedSession, 1) != 0)
				return;

			YaOptMod.Warning("HAR trait candidate fast path inactive for this session: " + ex);

			var option = YaOptGlobal.Settings?.OptPawnTraitsHarFastPath;
			if (option == null)
				return;

			var reason = "YaOpt.Setting.Option.PawnTraitsHarFastPath.Skip".Translate(
				"HAR's CanGetTrait threw " + ex.GetType().Name + ": " + ex.Message).ToString();
			if (option.RuntimeSkipReason == reason)
				return;

			option.RuntimeSkipReason = reason;
			YaOptGlobal.InvalidateMarkers();
		}
	}
}