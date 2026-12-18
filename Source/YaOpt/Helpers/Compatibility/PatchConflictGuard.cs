using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Decides whether a vanilla method can be safely short-circuited by one of our caches.
	/// </summary>
	/// <remarks>
	/// A prefix that returns false skips every prefix ordered after it, so caching over a method that
	/// another mod patches can silently disable that mod's logic. Only transpilers and boolean prefixes
	/// at or below normal priority count as conflicts; instrumentation postfixes coexist. When a call is
	/// skipped outright instead of short-circuited by a prefix of ours, ordering no longer applies and
	/// any boolean prefix counts; see <see cref="CollectForeignTranspilersAndSkippingPrefixes"/>.
	/// </remarks>
	internal static class PatchConflictGuard
	{
		/// <summary>
		/// Appends every foreign patch that conflicts with <paramref name="target"/>, formatted for the
		/// settings tooltip. Uses the same rules as <see cref="FindForeignConflict"/>.
		/// </summary>
		internal static void CollectForeignConflicts(MethodBase target, bool includeAll, List<string> results,
			Func<MethodBase, Patch, bool> compatiblePatch = null)
		{
			if (target == null || YaOptMod.Instance == null)
				return;

			var info = Harmony.GetPatchInfo(target);
			if (info == null)
				return;

			var mod = YaOptMod.Instance;
			var harmonyId = mod.Harmony.Id;
			var earlyId = mod.EarlyHarmony.Id;

			foreach (var patch in info.Transpilers)
			{
				if (patch.owner != harmonyId && patch.owner != earlyId &&
					(compatiblePatch == null || !compatiblePatch(target, patch)))
				{
					results.Add(Describe(patch, "transpiler", target));
				}
			}

			foreach (var patch in info.Prefixes)
			{
				if (patch.owner == harmonyId || patch.owner == earlyId)
					continue;
				if (compatiblePatch != null && compatiblePatch(target, patch))
					continue;
				if (includeAll || (patch.priority <= Priority.Normal && patch.PatchMethod.ReturnType == typeof(bool)))
					results.Add(Describe(patch, "prefix", target));
			}

			if (includeAll)
			{
				foreach (var patch in info.Postfixes)
				{
					if (patch.owner != harmonyId && patch.owner != earlyId &&
						(compatiblePatch == null || !compatiblePatch(target, patch)))
					{
						results.Add(Describe(patch, "postfix", target));
					}
				}
			}
		}

		internal static void CollectForeignReplacementConflicts(MethodBase target, List<string> results,
			Func<MethodBase, Patch, bool> compatiblePatch = null)
		{
			if (target == null || YaOptMod.Instance == null)
				return;

			var info = Harmony.GetPatchInfo(target);
			if (info == null)
				return;

			var mod = YaOptMod.Instance;
			var harmonyId = mod.Harmony.Id;
			var earlyId = mod.EarlyHarmony.Id;

			foreach (var patch in info.Transpilers)
			{
				if (patch.owner != harmonyId && patch.owner != earlyId &&
					(compatiblePatch == null || !compatiblePatch(target, patch)))
				{
					results.Add(Describe(patch, "transpiler", target));
				}
			}

			foreach (var patch in info.Prefixes)
			{
				if (patch.owner == harmonyId || patch.owner == earlyId)
					continue;
				if (compatiblePatch != null && compatiblePatch(target, patch))
					continue;

				results.Add(Describe(patch, "prefix", target));
			}
		}

		internal static void CollectForeignPostfixConflicts(MethodBase target, List<string> results,
			Func<MethodBase, Patch, bool> compatiblePatch = null)
		{
			if (target == null || YaOptMod.Instance == null)
				return;

			var info = Harmony.GetPatchInfo(target);
			if (info == null)
				return;

			var mod = YaOptMod.Instance;
			var harmonyId = mod.Harmony.Id;
			var earlyId = mod.EarlyHarmony.Id;

			foreach (var patch in info.Postfixes)
			{
				if (patch.owner == harmonyId || patch.owner == earlyId)
					continue;
				if (compatiblePatch != null && compatiblePatch(target, patch))
					continue;

				results.Add(Describe(patch, "postfix", target));
			}
		}

		/// <summary>
		/// Appends every foreign transpiler that touches <paramref name="target"/>.
		/// </summary>
		/// <remarks>
		/// Used by body-replacement transpilers. A foreign prefix is harmless there (it runs around the
		/// replacement and can still skip the method exactly as it would skip the original), but a
		/// foreign transpiler edits the instruction list that a replacement would discard.
		/// </remarks>
		internal static void CollectForeignTranspilers(MethodBase target, List<string> results,
			Func<MethodBase, Patch, bool> compatiblePatch = null)
		{
			if (target == null || YaOptMod.Instance == null)
				return;

			var info = Harmony.GetPatchInfo(target);
			if (info == null)
				return;

			var mod = YaOptMod.Instance;
			var harmonyId = mod.Harmony.Id;
			var earlyId = mod.EarlyHarmony.Id;

			foreach (var patch in info.Transpilers)
			{
				if (patch.owner != harmonyId && patch.owner != earlyId &&
					(compatiblePatch == null || !compatiblePatch(target, patch)))
				{
					results.Add(Describe(patch, "transpiler", target));
				}
			}
		}

		/// <summary>
		/// Appends every foreign transpiler and every foreign prefix that returns bool and touches
		/// <paramref name="target"/>. Used where a call is either rewritten or not made at all: a
		/// transpiler edits the instructions we replace, and a prefix that can skip the original also
		/// loses our added call, or loses its hook entirely when the call is bypassed.
		/// </summary>
		/// <remarks>
		/// No priority filter, unlike <see cref="CollectForeignPrefixOrTranspilers"/>. That filter exists
		/// because a prefix of ours skips only the prefixes ordered after it. Here nothing of ours runs
		/// inside the method: the body is already replaced, or the call is never made, so a skip-capable
		/// prefix loses its effect at any priority.
		/// </remarks>
		internal static void CollectForeignTranspilersAndSkippingPrefixes(MethodBase target,
			List<string> results, Func<MethodBase, Patch, bool> compatiblePatch = null)
		{
			if (target == null || YaOptMod.Instance == null)
				return;

			var info = Harmony.GetPatchInfo(target);
			if (info == null)
				return;

			var mod = YaOptMod.Instance;
			var harmonyId = mod.Harmony.Id;
			var earlyId = mod.EarlyHarmony.Id;

			foreach (var patch in info.Transpilers)
			{
				if (patch.owner != harmonyId && patch.owner != earlyId &&
					(compatiblePatch == null || !compatiblePatch(target, patch)))
				{
					results.Add(Describe(patch, "transpiler", target));
				}
			}

			foreach (var patch in info.Prefixes)
			{
				if (patch.owner == harmonyId || patch.owner == earlyId)
					continue;
				if (patch.PatchMethod.ReturnType != typeof(bool))
					continue;
				if (compatiblePatch != null && compatiblePatch(target, patch))
					continue;

				results.Add(Describe(patch, "prefix", target));
			}
		}

		/// <summary>
		/// Appends every foreign prefix at or below normal priority and every transpiler that touches
		/// <paramref name="target"/>. A replacement prefix that returns false skips every prefix ordered
		/// after it, including plain void instrumentation, so those methods cannot safely be replaced.
		/// </summary>
		internal static void CollectForeignPrefixOrTranspilers(MethodBase target, List<string> results,
			Func<MethodBase, Patch, bool> compatiblePatch = null)
		{
			if (target == null || YaOptMod.Instance == null)
				return;

			var info = Harmony.GetPatchInfo(target);
			if (info == null)
				return;

			var mod = YaOptMod.Instance;
			var harmonyId = mod.Harmony.Id;
			var earlyId = mod.EarlyHarmony.Id;

			foreach (var patch in info.Transpilers)
			{
				if (patch.owner == harmonyId || patch.owner == earlyId)
					continue;
				if (compatiblePatch == null || !compatiblePatch(target, patch))
					results.Add(Describe(patch, "transpiler", target));
			}

			foreach (var patch in info.Prefixes)
			{
				if (patch.owner == harmonyId || patch.owner == earlyId)
					continue;
				if (patch.priority <= Priority.Normal &&
					(compatiblePatch == null || !compatiblePatch(target, patch)))
				{
					results.Add(Describe(patch, "prefix", target));
				}
			}
		}

		/// <summary>
		/// Appends the foreign patches that a short-circuiting prefix at
		/// <paramref name="prefixPriority"/> would skip: every foreign transpiler (the body never runs)
		/// and every foreign prefix ordered after it.
		/// </summary>
		internal static void CollectForeignSkippedByPrefix(MethodBase target, int prefixPriority,
			List<string> results, Func<MethodBase, Patch, bool> compatiblePatch = null)
		{
			if (target == null || YaOptMod.Instance == null)
				return;

			var info = Harmony.GetPatchInfo(target);
			if (info == null)
				return;

			var mod = YaOptMod.Instance;
			var harmonyId = mod.Harmony.Id;
			var earlyId = mod.EarlyHarmony.Id;

			foreach (var patch in info.Transpilers)
			{
				if (patch.owner != harmonyId && patch.owner != earlyId &&
					(compatiblePatch == null || !compatiblePatch(target, patch)))
				{
					results.Add(Describe(patch, "transpiler", target));
				}
			}

			foreach (var patch in info.Prefixes)
			{
				if (patch.owner == harmonyId || patch.owner == earlyId)
					continue;
				if (patch.priority <= prefixPriority &&
					(compatiblePatch == null || !compatiblePatch(target, patch)))
				{
					results.Add(Describe(patch, "prefix", target));
				}
			}
		}

		/// <summary>
		/// Formats one foreign patch for the settings tooltip and the log.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The patch method is named, not just the owner, because one mod routinely has several patches on
		/// the same method and the owner string cannot tell them apart. A presence check that reports only
		/// the owner is unusable in a report: the reader is told the feature is blocked and cannot see which
		/// half of a two-patch mod did it.
		/// </para>
		/// <para>
		/// GPP is the case that forced this. It has a loop takeover on <c>WorldObjectsHolderTick</c> whose
		/// installation follows a setting, and a pair of empty profiling stubs on the same method that is
		/// installed unconditionally, and both report the same owner. Turning the feature off removes the
		/// first on the next launch and leaves the second, so the owner alone reads as "still patched".
		/// </para>
		/// </remarks>
		private static string Describe(Patch patch, string kind, MethodBase target)
		{
			var method = patch.PatchMethod;
			var name = method?.DeclaringType != null ? method.DeclaringType.Name + "." + method.Name + " " : "";
			return patch.owner + ": " + name + "(" + kind + ") → " + target.DeclaringType?.Name + "." + target.Name;
		}

		/// <summary>
		/// Appends every foreign finalizer that touches <paramref name="target"/>.
		/// </summary>
		/// <remarks>
		/// Used where a method is skipped entirely: a finalizer still runs when a prefix skips the original,
		/// so one attached to a skipped method would be lost. The other collectors deliberately omit
		/// finalizers because they coexist with a replacement body.
		/// </remarks>
		internal static void CollectForeignFinalizers(MethodBase target, List<string> results)
		{
			if (target == null || YaOptMod.Instance == null)
				return;

			var info = Harmony.GetPatchInfo(target);
			if (info == null)
				return;

			var mod = YaOptMod.Instance;
			var harmonyId = mod.Harmony.Id;
			var earlyId = mod.EarlyHarmony.Id;

			foreach (var patch in info.Finalizers)
			{
				if (patch.owner != harmonyId && patch.owner != earlyId)
					results.Add(patch.owner + " (finalizer)");
			}
		}

		/// <summary>
		/// Returns true when any foreign patch at all touches the method.
		/// </summary>
		/// <remarks>
		/// Used where a cached result replays a skipped original: a foreign postfix already ran while the
		/// result was produced and would run again on a replay, applying its transformation twice. A
		/// foreign prefix can likewise change arguments or side effects that then only run once.
		/// </remarks>
		internal static bool HasForeignPatch(MethodBase target)
		{
			if (target == null)
				return true;
			if (YaOptMod.Instance == null)
				return true;

			return FindForeignConflict(target, includeAll: true) != null;
		}

		/// <summary>
		/// Returns a description of the conflicting patch, or null when the method is untouched.
		/// </summary>
		/// <param name="includeAll">
		/// When false only transpilers and boolean prefixes at or below normal priority count as
		/// conflicts; when true every foreign patch, postfixes included, does.
		/// </param>
		/// <param name="ignore">
		/// Optional veto for a single patch: true means the caller has already established that this patch
		/// survives its transformation and must not count. Only the caller can answer that, because it depends
		/// on what the caller's skip leaves undone.
		/// </param>
		internal static string FindForeignConflict(MethodBase target, bool includeAll = false,
			Func<Patch, bool> ignore = null)
		{
			if (target == null || YaOptMod.Instance == null)
				return null;

			var info = Harmony.GetPatchInfo(target);
			if (info == null)
				return null;

			var mod = YaOptMod.Instance;
			var harmonyId = mod.Harmony.Id;
			var earlyId = mod.EarlyHarmony.Id;

			foreach (var patch in info.Transpilers)
			{
				if (patch.owner == harmonyId || patch.owner == earlyId)
					continue;
				if (ignore != null && ignore(patch))
					continue;
				return patch.owner + " (transpiler)";
			}

			foreach (var patch in info.Prefixes)
			{
				if (patch.owner == harmonyId || patch.owner == earlyId)
					continue;
				if (ignore != null && ignore(patch))
					continue;
				if (includeAll || (patch.priority <= Priority.Normal && patch.PatchMethod.ReturnType == typeof(bool)))
					return patch.owner + " (prefix)";
			}

			if (includeAll)
			{
				foreach (var patch in info.Postfixes)
				{
					if (patch.owner == harmonyId || patch.owner == earlyId)
						continue;
					if (ignore != null && ignore(patch))
						continue;
					return patch.owner + " (postfix)";
				}
			}

			return null;
		}

		/// <summary>
		/// Reports two patch targets that resolve to the same generic method definition.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Instantiations of a generic method over reference types share one native body. Harmony's second
		/// patch on such a pair replaces the first and then runs for every caller, including callers of the
		/// other instantiation - a prefix that answers for one type silences the other. Both patches report
		/// success and the log stays clean, so this comparison is the only signal available.
		/// </para>
		/// <para>
		/// A constructed instance carries its definition's metadata token, so two closed instances of one
		/// generic collapse onto one key. Two genuinely different methods in one assembly never share a key,
		/// and a value-type instantiation is exempt because the runtime gives it a body of its own.
		/// Warning only: a deliberate multi-instantiation patch is still possible, just not through
		/// type-specific prefixes.
		/// </para>
		/// </remarks>
		internal static void CheckSharedGenericTargets(Harmony harmony)
		{
			if (harmony == null)
				return;

			try
			{
				var seen = new Dictionary<(Assembly Assembly, int Token), MethodBase>();

				// GetAllPatchedMethods only hands out the shared-state keys. GetPatchedMethods would
				// filter that same list by deserializing every method's patch table - one JSON parse
				// per patched method, tens of milliseconds on a large mod list - while ownership is
				// only needed for the rare pair that shares a body, so it is resolved below.
				foreach (var target in Harmony.GetAllPatchedMethods())
				{
					var type = target.DeclaringType;
					if (type == null)
						continue;

					var key = (type.Assembly, target.MetadataToken);
					if (!seen.TryGetValue(key, out var first))
					{
						seen[key] = target;
						continue;
					}

					// The same method listed twice, or instantiations that each own a body, are fine.
					if (first.Equals(target) || !IsReferenceInstantiation(first) ||
						!IsReferenceInstantiation(target))
					{
						continue;
					}

					// A pair with a half that is not ours is not this check's business: somebody else's
					// patch never answers for our caller.
					if (!IsPatchedBy(harmony, first) || !IsPatchedBy(harmony, target))
					{
						continue;
					}

					YaOptMod.Warning("Two patch targets share one generic method body: " + first +
						" and " + target + ". Only the last patch applied stays in effect, and it " +
						"answers for every instantiation of that method.");
				}
			}
			catch (Exception ex)
			{
				YaOptMod.Debug("Shared generic target check failed: " + ex.Message);
			}
		}

		/// <summary>
		/// True when <paramref name="harmony" /> owns at least one patch on the method.
		/// </summary>
		/// <remarks>
		/// Reads one patch table, and only for a candidate pair. <c>Patches.Owners</c> rebuilds a hash set
		/// and a read-only list on every access, so the patch lists are scanned directly instead.
		/// </remarks>
		private static bool IsPatchedBy(Harmony harmony, MethodBase target)
		{
			var info = Harmony.GetPatchInfo(target);
			if (info == null)
				return false;

			var harmonyId = harmony.Id;
			return HasOwner(info.Prefixes, harmonyId) || HasOwner(info.Postfixes, harmonyId) ||
				HasOwner(info.Transpilers, harmonyId) || HasOwner(info.Finalizers, harmonyId) ||
				HasOwner(info.InnerPrefixes, harmonyId) || HasOwner(info.InnerPostfixes, harmonyId) ||
				HasOwner(info.InnerFinalizers, harmonyId);
		}

		private static bool HasOwner(IReadOnlyList<Patch> patches, string harmonyId)
		{
			if (patches == null)
				return false;

			for (var i = 0; i < patches.Count; i++)
			{
				if (patches[i]?.owner == harmonyId)
					return true;
			}

			return false;
		}

		/// <summary>
		/// True when every generic argument is a reference type, which is what makes the runtime share one
		/// native body across instantiations. A value type argument forces a dedicated body.
		/// </summary>
		private static bool IsReferenceInstantiation(MethodBase method)
		{
			if (!method.IsGenericMethod)
				return false;

			var arguments = method.GetGenericArguments();
			if (arguments.Length == 0)
				return false;

			for (var i = 0; i < arguments.Length; i++)
			{
				if (arguments[i].IsValueType)
					return false;
			}

			return true;
		}
	}
}
