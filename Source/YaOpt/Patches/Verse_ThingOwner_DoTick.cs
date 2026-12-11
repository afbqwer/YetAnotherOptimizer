using HarmonyLib;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Verse;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Skips <see cref="Thing.DoTick"/> for a contained thing that provably has nothing to do.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>ThingOwner.DoTick</c> walks its contents backwards and calls <c>Thing.DoTick</c> on every entry,
	/// whatever the contents are. A spawned pawn is itself a holder and owns four containers - inventory,
	/// carry tracker, equipment and apparel - so each pawn pays 15-25 of those calls per tick. Nearly all
	/// of the items are <c>TickerType.Never</c> and are not a holder, and for such a thing the callee only
	/// runs the destroyed check, the <c>cached</c> initialisation, the ticker type dispatch and the
	/// <c>cachedIsHolder</c> check before returning: no tick, no comp tick, no contents.
	/// </para>
	/// <para>
	/// The call is replaced by <see cref="TickContent"/>, which answers that question first and only then
	/// calls the original. Two cases must still fall through. A destroyed entry is kept by the caller's own
	/// <c>at.Destroyed &amp;&amp; removeContentsIfDestroyed</c> removal, which runs after the tick, so it must
	/// reach the original and stay removeable. A holder must still reach its contents, which is the only
	/// reason a <c>Never</c> thing is in the normal tick list at all.
	/// </para>
	/// <para>
	/// Skipping the call also silences any foreign postfix on <see cref="Thing.DoTick"/> for that entry, so
	/// the patch declines when the method carries one. The swap itself is stack neutral - the receiver
	/// becomes the single argument - and is mutated in place, so labels and exception blocks of the
	/// original instruction stay attached.
	/// </para>
	/// <para>
	/// Measure, stated honestly: the net is inside the noise - an equivalent phase decision replaces an
	/// equivalent one. The reason this half exists is not speed; it is that one <c>ThingOwner.DoTick</c>
	/// call can only be single-owned, and taking the whole foreign layer away is worth more than the
	/// frame of work it saves.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptSkipEmptyContainedTick"/>
	[HarmonyPatch(typeof(ThingOwner), nameof(ThingOwner.DoTick))]
	internal static class Verse_ThingOwner_DoTick
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptSkipEmptyContainedTick.Enabled;
		}

		/// <summary>
		/// Runs one contained thing's tick, unless that tick is known to be empty.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Aggressive inlining matters here: after inlining the skip costs a <c>def</c> read and its
		/// ticker-type compare, an <c>isinst</c>, and the <c>Destroyed</c> property - a compare on
		/// <c>mapIndexOrState</c>, not a flag load - and a handful of branches per entry, with no call
		/// to make.
		/// </para>
		/// <para>
		/// The <c>Never</c> skip covers an entry that is not a holder and not destroyed: the callee only
		/// runs the destroyed check, the <c>cached</c> initialisation, the dispatch and the
		/// <c>cachedIsHolder</c> check before returning.
		/// </para>
		/// <para>
		/// The <c>Rare</c>/<c>Long</c> skip is allowed only where vanilla's own branch has collapsed to
		/// the phase test alone. Vanilla's Rare block calls <c>TickRare</c> when
		/// <c>cachedIsHolder || flag</c> and <c>IsHashIntervalTick(250)</c>; the Long block is identical
		/// with 2000. Here <c>flag</c> is <c>holdingOwner != null && !Spawned</c>. An entry that is not a
		/// holder, is held and is not spawned has <c>cachedIsHolder = false</c> and <c>flag = true</c>, so
		/// the phase test is the only gate left: on a non-phase tick the original <c>DoTick</c> runs just
		/// the destroyed check, the cached initialisation and the dispatch before returning, and that is
		/// the only call we drop. A holder stays out of the skip - its <c>cachedIsHolder</c> is true, and
		/// its own contents walk still has to reach vanilla; a spawned or destroyed entry falls through for
		/// the same reason.
		/// </para>
		/// <para>
		/// The phase is read through vanilla's own <c>IsHashIntervalTick</c>, the same entry point
		/// <c>Thing.DoTick</c> uses internally. The mod's Prepatcher replacement of
		/// <c>Gen.HashOffsetTicks</c> serves the cached hash when the phase option is active and answers
		/// the vanilla expression otherwise, so the answer matches vanilla in either state. No countdown
		/// or cached remainder is kept here: pause, speed changes and a reload cannot drift the phase.
		/// </para>
		/// </remarks>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static void TickContent(Thing thing)
		{
			var tickerType = thing.def.tickerType;
			var isHolder = thing is IThingHolder;

			if (tickerType == TickerType.Never && !isHolder && !thing.Destroyed)
				return;

			if ((tickerType == TickerType.Rare || tickerType == TickerType.Long) &&
				!isHolder && !thing.Destroyed && thing.holdingOwner != null && !thing.Spawned)
			{
				var interval = tickerType == TickerType.Rare ? 250 : 2000;
				if (!thing.IsHashIntervalTick(interval))
					return;
			}

			thing.DoTick();
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
			MethodBase method)
		{
			var list = instructions.ToList();
			var doTick = AccessTools.Method(typeof(Thing), nameof(Thing.DoTick));
			var replacement = AccessTools.Method(typeof(Verse_ThingOwner_DoTick), nameof(TickContent));
			if (doTick == null || replacement == null)
			{
				YaOptMod.Warning($"Could not resolve the contained tick anchors in {method}; leaving it unchanged.");
				return list;
			}

			// A postfix on Thing.DoTick would stop running for a skipped entry, and a prefix could have
			// changed the very argument this skip decides on. Both are foreign logic the skip would drop.
			// The patch is named because this line is the only place the player learns which mod lost
			// behaviour: HasForeignPatch answers the same question but throws the description away.
			// No matching check on Gen.IsHashIntervalTick / Gen.HashOffsetTicks is needed: the skip
			// asks the phase question through the same extension Thing.DoTick itself calls, so any
			// foreign patch on that route answers both sides identically; the only call dropped on a
			// non-phase tick is the frame, not a second, differently-oracle'd phase test.
			var conflict = PatchConflictGuard.FindForeignConflict(doTick, includeAll: true);
			if (conflict != null)
			{
				YaOptMod.Warning("Empty contained tick skip declined, " + conflict +
					" is attached to Thing.DoTick and the skip would silence it for a stored thing.");
				return list;
			}

			var index = -1;
			for (var i = 0; i < list.Count; i++)
			{
				var instruction = list[i];
				if (instruction.opcode != OpCodes.Callvirt || !Equals(instruction.operand, doTick))
					continue;
				if (index >= 0)
				{
					YaOptMod.Warning($"Found more than one Thing.DoTick call in {method}; leaving it unchanged.");
					return list;
				}
				index = i;
			}
			if (index < 0)
			{
				YaOptMod.Warning($"Could not find the Thing.DoTick call in {method}; leaving it unchanged.");
				return list;
			}

			// Mutate in place so labels and exception blocks stay attached to the instruction.
			list[index].opcode = OpCodes.Call;
			list[index].operand = replacement;
			return list;
		}
	}
}
