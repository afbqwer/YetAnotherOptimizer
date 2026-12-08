using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Skips the terror-source stat lookup for the things that cannot answer anything but zero.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>PawnObserver.ObserveSurroundingThings</c> runs on the mood need interval for every pawn and
	/// hands each of the ~269 things it sees to this method, which builds a <c>StatRequest</c>, walks
	/// the def's stat list and applies both parts before it can decide that the answer is 0. In a raid
	/// almost none of those things is a terror source, so the whole chain is wasted work.
	/// </para>
	/// <para>
	/// <see cref="TerrorSourcePrefilter"/> answers the same question from a def whitelist built once at
	/// load. Things on the whitelist still go through vanilla, so the value and the resulting thought
	/// intensity are unchanged; only provably-zero things are short-circuited.
	/// </para>
	/// <para>
	/// Pawns are decided by <c>IsSlave</c>: the stat worker for this def returns
	/// <c>Pawn.GetTerrorLevel()</c>, whose first line returns 0 for a non-slave. Slaves keep the vanilla
	/// path because their own terror level feeds back into the thought intensity.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptTerrorSourcePrefilter"/>
	[HarmonyPatch(typeof(TerrorUtility), nameof(TerrorUtility.TryCreateTerrorThought))]
	internal static class RimWorld_TerrorUtility_TryCreateTerrorThought
	{
		static bool Prepare()
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || !settings.OptTerrorSourcePrefilter.Enabled)
				return false;
			if (!ModsConfig.IdeologyActive)
				return false;

			TerrorSourcePrefilter.EnsureBuilt();

			// The whitelist only decides the thing path; the pawn timer works without it, so a
			// whitelist that stays inactive must not disable the patch.
			return true;
		}

		// Low priority so a foreign prefix gets the first say; a skip here also skips the body and
		// every foreign transpiler, which PatchConflictDetector reports.
		[HarmonyPriority(Priority.Low)]
		static bool Prefix(Thing thing, ref Thought_MemoryObservationTerror thought, ref bool __result)
		{
			if (thing == null)
				return true;

			// A pawn's value is assembled from skills, capacities, genes, traits, apparel, hediff stages
			// and precepts, none of which a def whitelist can account for. It is answered from a
			// per-pawn timer instead; vanilla recomputes the exact value whenever it answers true.
			if (thing is Pawn pawn)
			{
				if (TerrorSourcePrefilter.PawnMayHaveTerror(pawn))
					return true;

				thought = null;
				__result = false;
				return false;
			}

			// A minified thing can forward its stat lookup to the inner def, so it never takes the
			// whitelist shortcut.
			if (thing is MinifiedThing)
				return true;

			if (!TerrorSourcePrefilter.EnsureBuilt() || TerrorSourcePrefilter.MayHaveTerror(thing.def))
				return true;

			thought = null;
			__result = false;
			return false;
		}
	}
}
