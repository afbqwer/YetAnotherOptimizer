using HarmonyLib;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Answers <see cref="Pawn.WorkTagIsDisabled"/> for <see cref="WorkTags.None"/> without building
	/// <see cref="Pawn.CombinedDisabledWorkTags"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>WorkTagIsDisabled</c> is <c>(CombinedDisabledWorkTags &amp; w) != 0</c>, and that getter is not
	/// cached: every access walks the hediffs and their stages, the ideoligion role, the royal titles and
	/// every part of every ongoing quest (<c>QuestUtility.GetWorkDisabledQuestPart</c>). The result for
	/// <c>w == WorkTags.None</c> is false for every possible tag set, so the whole computation is dead
	/// work for that argument.
	/// </para>
	/// <para>
	/// <c>JobGiver_Work.PawnCanUseWorkGiver</c> is the first of two gates that calls it once per work
	/// giver per scan, and <c>WorkGiverDef.workTags</c> defaults to <see cref="WorkTags.None"/>, so almost
	/// every one of those calls takes this path. The getter's only side effect is rewriting the private
	/// static scratch list inside <c>GetWorkDisabledQuestPart</c>, which nothing outside that method reads.
	/// </para>
	/// <para>
	/// A prefix rather than a Prepatcher replacement body, because this is a favourite target of other
	/// performance mods and a replacement body would silently discard their prefixes for a saving of
	/// about one nanosecond on the calls that do carry a tag.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptWorkTagNoneShortcut"/>
	[HarmonyPatch(typeof(Pawn), nameof(Pawn.WorkTagIsDisabled))]
	internal static class Verse_Pawn_WorkTagIsDisabled
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptWorkTagNoneShortcut.Enabled == true;
		}

		// VeryLow: let a foreign prefix answer first. This removes work that is provably empty, it does
		// not compete for the answer, so an installed shortcut that already wrote __result keeps it.
		[HarmonyPriority(Priority.VeryLow)]
		static bool Prefix(WorkTags w, ref bool __result)
		{
			if (w != WorkTags.None)
				return true;

			__result = false;
			return false;
		}
	}
}
