using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Allocation-free helpers for DynamicPortrait's colonist-bar fast path.
	/// </summary>
	/// <remarks>
	/// <para>
	/// DynamicPortrait builds a three-element <c>List&lt;Thing&gt;</c> from a job's three targets on every
	/// colonist draw, once in <c>Utils.GetOtherColonistInJobTarget</c> and once in
	/// <c>RenderColonist.DrawWorkItems</c>. Both lists are consumed inside the same call, so reusable
	/// scratch buffers remove the allocation without changing the visible iteration order.
	/// </para>
	/// <para>
	/// The bar-colonist test replaces <c>GetColonistsInOrder().Contains(val)</c>. That vanilla method
	/// rebuilds its result list on every call, so a pawn targeting another pawn made the check quadratic
	/// in the number of colonists. The set here is rebuilt once per frame from the same source and keeps
	/// the original membership semantics, including corpses and controllable subhumans.
	/// </para>
	/// </remarks>
	internal static class DynamicPortraitFastPath
	{
		private static readonly List<Thing> TargetScratch = new List<Thing>(3);

		private static readonly List<Thing> WorkItemScratch = new List<Thing>(3);

		private static readonly HashSet<int> BarColonistIds = new HashSet<int>();

		private static int _idsFrame = -1;

		internal static List<Thing> GetTargetScratch()
		{
			TargetScratch.Clear();
			return TargetScratch;
		}

		internal static List<Thing> GetWorkItemScratch()
		{
			WorkItemScratch.Clear();
			return WorkItemScratch;
		}

		internal static bool IsBarColonist(Pawn pawn)
		{
			if (pawn == null)
				return false;

			var frame = Time.frameCount;
			if (frame != _idsFrame)
			{
				_idsFrame = frame;
				BarColonistIds.Clear();
				var colonists = Find.MapUI.colonistBar.GetColonistsInOrder();
				for (var i = 0; i < colonists.Count; i++)
					BarColonistIds.Add(colonists[i].thingIDNumber);
			}

			return BarColonistIds.Contains(pawn.thingIDNumber);
		}
	}
}
