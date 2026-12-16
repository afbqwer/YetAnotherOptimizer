using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Replaces <see cref="ThinkNode_PrioritySorter.TryIssueJobPackage"/> with a version that reuses the
	/// cached priority of whitelisted children within one selection pass.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla recomputes the priority of every remaining child after each failed child, so an idle
	/// pawn with fourteen children performs 14+13+… getter calls. A priority of a pure vanilla getter
	/// cannot change while one selection pass runs, so its value is kept for the whole pass. Any other
	/// child is recomputed each round exactly as vanilla does, preserving the randomised insertion
	/// order, the first-strict-maximum tie break and the per-child exception handling.
	/// </para>
	/// <para>
	/// A child is cached only when its <c>GetPriority(Pawn)</c> is the base <see cref="ThinkNode"/> getter
	/// or an unpatched getter of an exact vanilla type from the whitelist. Modded types, subclasses,
	/// overrides outside the whitelist and getters carrying a foreign Harmony patch are never cached.
	/// <see cref="ThinkNode_Tagger"/> is cached only when it uses a constant priority or its first
	/// subnode is itself cacheable. Buffers are per thread and per nesting depth, so a child that
	/// re-enters selection (for example through <c>CheckForJobOverride</c>) cannot corrupt its caller's
	/// candidate list. Beyond the maximum depth the vanilla implementation runs instead.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptPrioritySorterSnapshot"/>
	[HarmonyPatch(typeof(ThinkNode_PrioritySorter), nameof(ThinkNode_PrioritySorter.TryIssueJobPackage))]
	internal static class Verse_AI_ThinkNode_PrioritySorter_TryIssueJobPackage
	{
		private const int MaxDepth = 4;

		private const int MaxTaggerDepth = 8;

		private enum CacheKind : byte
		{
			Deny,
			Allow,
			Tagger,
		}

		private struct Candidate
		{
			public ThinkNode Node;

			public float Priority;

			public bool Cacheable;
		}

		private static readonly HashSet<Type> Whitelist = new HashSet<Type>
		{
			typeof(JobGiver_Autofeed),
			typeof(JobGiver_GetAgeReversal),
			typeof(JobGiver_GetDeathrest),
			typeof(JobGiver_GetEnergy),
			typeof(JobGiver_GetFood),
			typeof(JobGiver_GetHemogen),
			typeof(JobGiver_GetNeuralSupercharge),
			typeof(JobGiver_GetRest),
			typeof(JobGiver_Meditate),
			typeof(JobGiver_MoveDrugsToInventory),
			typeof(JobGiver_Reload),
			typeof(JobGiver_SatifyChemicalDependency),
			typeof(JobGiver_SatisfyChemicalNeed),
			typeof(JobGiver_TakeDrugsForDrugPolicy),
			typeof(JobGiver_Work),
			typeof(ThinkNode_Priority_GetJoy),
			typeof(ThinkNode_Priority_Learn),
			typeof(ThinkNode_Tagger),
		};

		private static readonly ConcurrentDictionary<Type, CacheKind> CacheKinds =
			new ConcurrentDictionary<Type, CacheKind>();

		private static readonly AccessTools.FieldRef<ThinkNode, float> PriorityField =
			AccessTools.FieldRefAccess<ThinkNode, float>(nameof(ThinkNode.priority));

		[ThreadStatic] private static List<Candidate>[] _candidateBuffers;

		[ThreadStatic] private static int _depth;

		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptPrioritySorterSnapshot.Enabled == true;
		}

		// Run after foreign prefixes so an external short-circuit still wins.
		[HarmonyPriority(Priority.VeryLow)]
		static bool Prefix(ThinkNode_PrioritySorter __instance, Pawn pawn, JobIssueParams jobParams,
			ref ThinkResult __result)
		{
			var depth = _depth;
			if (depth >= MaxDepth)
				return true;

			_depth = depth + 1;
			try
			{
				var candidates = GetBuffer(ref _candidateBuffers, depth);
				candidates.Clear();

				var count = __instance.subNodes.Count;
				for (var i = 0; i < count; i++)
				{
					// Same quirky range as vanilla: the last slot is never hit.
					candidates.Insert(Rand.Range(0, candidates.Count - 1), new Candidate
					{
						Node = __instance.subNodes[i],
					});
				}

				for (var i = 0; i < candidates.Count; i++)
				{
					var candidate = candidates[i];
					candidate.Cacheable = IsCacheable(candidate.Node, 0);
					candidates[i] = candidate;
				}

				var minPriority = __instance.minPriority;
				var round = 0;
				while (candidates.Count > 0)
				{
					var bestIndex = -1;
					var bestPriority = 0f;
					for (var i = 0; i < candidates.Count; i++)
					{
						var candidate = candidates[i];
						if (round == 0 || !candidate.Cacheable)
						{
							if (TryComputePriority(candidate.Node, pawn, __instance, out var priority))
							{
								candidate.Priority = priority;
							}
							else
							{
								candidate.Priority = 0f;
								candidate.Cacheable = false;
							}
							candidates[i] = candidate;
						}

						if (candidate.Priority > 0f && candidate.Priority >= minPriority &&
							candidate.Priority > bestPriority)
						{
							bestPriority = candidate.Priority;
							bestIndex = i;
						}
					}

					if (bestIndex < 0)
						break;

					var result = ThinkResult.NoJob;
					try
					{
						result = candidates[bestIndex].Node.TryIssueJobPackage(pawn, jobParams);
					}
					catch (Exception ex)
					{
						Log.Error("Exception in " + __instance.GetType()?.ToString()
							+ " TryIssueJobPackage: " + ex.ToString());
					}

					if (result.IsValid)
					{
						__result = result;
						return false;
					}

					candidates.RemoveAt(bestIndex);
					round++;
				}

				__result = ThinkResult.NoJob;
				return false;
			}
			catch (Exception ex)
			{
				// Let vanilla handle the call if the snapshot itself fails.
				Log.Error("YaOpt priority sorter snapshot failed: " + ex.ToString());
				return true;
			}
			finally
			{
				_depth = depth;
			}
		}

		private static bool TryComputePriority(ThinkNode node, Pawn pawn,
			ThinkNode_PrioritySorter sorter, out float priority)
		{
			try
			{
				priority = node.GetPriority(pawn);
				return true;
			}
			catch (Exception ex)
			{
				Log.Error("Exception in " + sorter.GetType()?.ToString() + " GetPriority: " + ex.ToString());
				priority = 0f;
				return false;
			}
		}

		private static bool IsCacheable(ThinkNode node, int depth)
		{
			if (node == null || depth > MaxTaggerDepth)
				return false;

			var type = node.GetType();
			if (!CacheKinds.TryGetValue(type, out var kind))
			{
				kind = Classify(type);
				CacheKinds[type] = kind;
			}

			if (kind == CacheKind.Allow)
				return true;
			if (kind != CacheKind.Tagger)
				return false;

			if (PriorityField(node) >= 0f)
				return true;

			var subNodes = node.subNodes;
			if (subNodes == null || subNodes.Count == 0)
				return true;

			return IsCacheable(subNodes[0], depth + 1);
		}

		private static CacheKind Classify(Type type)
		{
			try
			{
				var method = type.GetMethod(nameof(ThinkNode.GetPriority),
					BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(Pawn) }, null);
				if (method == null)
					return CacheKind.Deny;

				// A foreign prefix, transpiler, postfix or finalizer can make the getter stateful or
				// change its result between calls, so only an untouched getter is safe to cache.
				if (PatchConflictGuard.HasForeignPatch(method))
					return CacheKind.Deny;

				var declaring = method.DeclaringType;
				if (declaring == typeof(ThinkNode))
					return CacheKind.Allow;

				if (declaring != type || declaring.Assembly != typeof(ThinkNode).Assembly ||
					!Whitelist.Contains(declaring))
					return CacheKind.Deny;

				return declaring == typeof(ThinkNode_Tagger) ? CacheKind.Tagger : CacheKind.Allow;
			}
			catch (Exception)
			{
				return CacheKind.Deny;
			}
		}

		private static List<Candidate> GetBuffer(ref List<Candidate>[] buffers, int depth)
		{
			if (buffers == null)
				buffers = new List<Candidate>[MaxDepth];

			var list = buffers[depth];
			if (list == null)
			{
				list = new List<Candidate>();
				buffers[depth] = list;
			}
			return list;
		}
	}
}