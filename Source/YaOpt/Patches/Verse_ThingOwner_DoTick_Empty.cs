using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Returns from <see cref="ThingOwner.DoTick"/> before its body when the owner holds nothing.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla's body (67 bytes, 1.7) is a <c>dontTickContents</c> test followed by a backwards loop over
	/// <c>Count</c> entries. With an empty owner the loop head fails immediately, so everything the body can
	/// still do is read that field, read <c>Count</c> and return. Answering <c>false</c> from a prefix before
	/// the body runs is therefore the same computation with the loop removed, and it covers every empty
	/// container in the colony: a construction frame with nothing delivered, a stockpile entry with nothing
	/// left, an empty apparel, equipment, inventory or carry-tracker slot, an emptied barrel.
	/// </para>
	/// <para>
	/// This is the one member of the family that needs no state, no invalidation and no guard. It reads the
	/// same <c>Count</c> vanilla reads first, so it cannot go stale, and it inspects no entry, so a foreign
	/// rewrite of <c>ThingOwner.DoTick</c> cannot invalidate the reasoning: a Harmony prefix still runs
	/// around a replaced body, and an empty owner has nothing for either body to visit. Nothing is tested in
	/// this body beyond what <c>Prepare</c> already decided - the patch is either installed or it is not.
	/// </para>
	/// <para>
	/// The measure is small by construction. A prefix returning true pays that one extra <c>Count</c> read,
	/// because <c>ThingOwner.Count</c> is an abstract property and the body reads it again. An empty owner
	/// saves only the loop shell. The reason to keep it is that it is unconditional - it does not depend on
	/// an entry's ticker type, which is what makes the per-entry skip decline when another mod owns
	/// <c>Thing.DoTick</c>.
	/// </para>
	/// <para>
	/// Cost recorded rather than guarded: a bool prefix also suppresses foreign postfixes on
	/// <c>ThingOwner.DoTick</c> for empty owners. Vanilla's own work for an empty owner is a field read and
	/// a count read, so nothing observable is dropped.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptSkipEmptyThingOwnerTick"/>
	/// <seealso cref="Verse_ThingOwner_DoTick"/>
	[HarmonyPatch(typeof(ThingOwner), nameof(ThingOwner.DoTick))]
	internal static class Verse_ThingOwner_DoTick_Empty
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptSkipEmptyThingOwnerTick.Enabled;
		}

		/// <summary>
		/// False when the owner holds nothing, which skips a body that would only read two values and return.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static bool Prefix(ThingOwner __instance)
		{
			return __instance.Count != 0;
		}
	}
}
