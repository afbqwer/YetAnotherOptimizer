using System;
#if YAOPT_NEED_PROBE
using System.Diagnostics;
#endif
using System.Collections.Generic;
using System.Reflection;
using RimWorld;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Replacement body for <see cref="ThoughtHandler.TotalMoodOffset"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla rescans the whole thought list once to pick distinct groups, then rescans it again for
	/// every group while summing offsets, and evaluates each surviving thought's <c>MoodOffset()</c>
	/// more than once. This path takes one list from <see cref="ThoughtHandler.GetAllMoodThoughts"/>,
	/// caches each thought's offset once, groups by pairwise <see cref="Thought.GroupsWith"/> calls, and
	/// sums groups in the same order and with the same weighted formula as vanilla.
	/// </para>
	/// <para>
	/// <see cref="Thought.MoodOffset"/> and <see cref="Thought.GroupsWith"/> are virtual extension
	/// points. <c>GroupsWith</c> may be asymmetric or non-transitive in a mod override, so representatives
	/// are kept by pairwise virtual calls only; no def/type/otherPawn hash bucketing is used. The grouping
	/// directions match vanilla: dedup compares an earlier thought against a later candidate, and member
	/// ownership compares a member against its representative.
	/// </para>
	/// <para>
	/// A modded <c>MoodOffset()</c> override that reads mutable state is assumed not to change between the
	/// single cached evaluation here and the group sum; vanilla's own second evaluation is what that
	/// replaces. If the assumption breaks, or the helper re-enters itself, the whole chain falls back to
	/// the vanilla public methods through <see cref="VanillaTotalMoodOffset"/>.
	/// </para>
	/// </remarks>
	internal static class MoodTotalOffsetHelper
	{
		/// <summary>
		/// Guards the static scratch lists below. A modded <c>MoodOffset()</c> or <c>GroupsWith</c>
		/// override could re-enter the mood pipeline; vanilla has the same hazard with its own static
		/// buffers and silently corrupts them. Re-entry is routed to the vanilla body, which uses
		/// separate buffers.
		/// </summary>
		private static bool _computing;

		private static readonly List<Thought> TmpAll = new List<Thought>(32);
		private static readonly List<float> TmpOffsets = new List<float>(32);
		private static readonly List<Thought> TmpRepresentatives = new List<Thought>(8);
		private static readonly List<Thought> TmpVanillaGroups = new List<Thought>(8);

		/// <summary>
		/// RimTalk's postfix on GetDistinctMoodThoughtGroups only tracks newly appeared situational
		/// thoughts from the list it receives and does not alter grouping or mood values. Replay it
		/// on our equivalent distinct list so the fast path no longer has to disable itself for it.
		/// Any other patch, or a signature change in RimTalk, keeps the normal conflict fallback.
		/// </summary>
		private static Action<ThoughtHandler, List<Thought>> _postDistinctMoodGroupsHook;
		private static MethodInfo _postDistinctMoodGroupsHookMethod;

		internal static bool IsReplayableRimTalkPostfix(MethodInfo method)
		{
			if (method == null || !method.IsStatic || method.ReturnType != typeof(void))
				return false;

			var declaringType = method.DeclaringType;
			if (declaringType == null ||
				declaringType.FullName != "RimTalk.Patch.PatchThoughtHandlerGetDistinctMoodThoughtGroups" ||
				method.Name != "Postfix")
			{
				return false;
			}

			var parameters = method.GetParameters();
			return parameters.Length == 2 &&
				parameters[0].ParameterType == typeof(ThoughtHandler) &&
				parameters[1].ParameterType == typeof(List<Thought>);
		}

		internal static bool SetRimTalkPostfix(MethodInfo method)
		{
			if (ReferenceEquals(_postDistinctMoodGroupsHookMethod, method))
				return method == null || _postDistinctMoodGroupsHook != null;

			Action<ThoughtHandler, List<Thought>> hook = null;
			if (method != null)
			{
				if (!IsReplayableRimTalkPostfix(method))
					return false;

				try
				{
					hook = (Action<ThoughtHandler, List<Thought>>)Delegate.CreateDelegate(
						typeof(Action<ThoughtHandler, List<Thought>>), method);
				}
				catch (Exception)
				{
					_postDistinctMoodGroupsHook = null;
					_postDistinctMoodGroupsHookMethod = null;
					return false;
				}
			}

			_postDistinctMoodGroupsHook = hook;
			_postDistinctMoodGroupsHookMethod = method;
			return true;
		}

		/// <summary>
		/// One-pass equivalent of <see cref="ThoughtHandler.TotalMoodOffset"/>.
		/// </summary>
		public static float TotalMoodOffset(ThoughtHandler handler)
		{
			if (_computing)
				return VanillaTotalMoodOffset(handler);

			_computing = true;
			try
			{
				// Kept on the vanilla entry so the thoughtsDirty -> UpdateAllMoodThoughts active/inactive
				// notifications run exactly once, as they do in the vanilla chain.
				handler.GetAllMoodThoughts(TmpAll);

#if YAOPT_NEED_PROBE
				NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out var probeOffsets);
#endif
				TmpOffsets.Clear();
				for (var i = 0; i < TmpAll.Count; i++)
				{
#if YAOPT_NEED_PROBE
					var thought = TmpAll[i];
					var startedAt = Stopwatch.GetTimestamp();
					var offset = thought.MoodOffset();
					NeedTickProbe.RecordHelperMoodOffset(thought, Stopwatch.GetTimestamp() - startedAt);
					TmpOffsets.Add(offset);
#else
					TmpOffsets.Add(TmpAll[i].MoodOffset());
#endif
				}
#if YAOPT_NEED_PROBE
				NeedTickProbe.LeaveStage(probeOffsets, NeedTickProbe.NeedStage.MoodHelperOffsets);
#endif

				// Vanilla scans backwards and drops a later candidate that groups with any earlier
				// original element: out[i].GroupsWith(candidate) for i < num. Scanning forward over the
				// same untouched earlier elements reproduces that pairwise comparison exactly, including
				// for non-transitive or asymmetric GroupsWith overrides.
#if YAOPT_NEED_PROBE
				NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out var probeGrouping);
#endif
				TmpRepresentatives.Clear();
				for (var i = 0; i < TmpAll.Count; i++)
				{
					var candidate = TmpAll[i];
					var duplicate = false;
					for (var j = 0; j < i; j++)
					{
						if (TmpAll[j].GroupsWith(candidate))
						{
							duplicate = true;
							break;
						}
					}
					if (!duplicate)
						TmpRepresentatives.Add(candidate);
				}
#if YAOPT_NEED_PROBE
				NeedTickProbe.LeaveStage(probeGrouping, NeedTickProbe.NeedStage.MoodHelperGrouping);
#endif

				var postDistinctHook = _postDistinctMoodGroupsHook;
#if YAOPT_NEED_PROBE
				NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out var probePostHook);
#endif
				if (postDistinctHook != null)
					postDistinctHook(handler, TmpRepresentatives);
#if YAOPT_NEED_PROBE
				NeedTickProbe.LeaveStage(probePostHook, NeedTickProbe.NeedStage.MoodHelperPostHook);
#endif

#if YAOPT_NEED_PROBE
				NeedTickProbe.EnterStage(NeedTickProbe.NeedKind.Mood, out var probeMembership);
#endif
				var total = 0f;
				for (var r = 0; r < TmpRepresentatives.Count; r++)
				{
					var representative = TmpRepresentatives[r];
					var sum = 0f;
					var count = 0;
					var multiplier = 1f;
					var multiplierSum = 0f;

					// Member order is the full scan order, matching GetMoodThoughts. The group formula
					// mirrors MoodOffsetOfGroup: average offset multiplied by the accumulated multiplier
					// chain; members are not multiplied by their own multiplier.
					for (var i = 0; i < TmpAll.Count; i++)
					{
						if (!TmpAll[i].GroupsWith(representative))
							continue;
						sum += TmpOffsets[i];
						multiplierSum += multiplier;
						multiplier *= TmpAll[i].def.stackedEffectMultiplier;
						count++;
					}
					if (count == 0)
						continue;

					total += (sum / count) * multiplierSum;
				}
#if YAOPT_NEED_PROBE
				NeedTickProbe.LeaveStage(probeMembership, NeedTickProbe.NeedStage.MoodHelperMembership);
#endif
				return total;
			}
			finally
			{
				TmpAll.Clear();
				TmpOffsets.Clear();
				TmpRepresentatives.Clear();
				TmpVanillaGroups.Clear();
				_computing = false;
			}
		}

		/// <summary>
		/// Body-for-body <see cref="ThoughtHandler.TotalMoodOffset"/>: the fallback when the fast path
		/// is disabled, the install failed, or the pipeline re-enters itself.
		/// </summary>
		public static float VanillaTotalMoodOffset(ThoughtHandler handler)
		{
			handler.GetDistinctMoodThoughtGroups(TmpVanillaGroups);
			var total = 0f;
			for (var i = 0; i < TmpVanillaGroups.Count; i++)
				total += handler.MoodOffsetOfGroup(TmpVanillaGroups[i]);
			TmpVanillaGroups.Clear();
			return total;
		}
	}
}
