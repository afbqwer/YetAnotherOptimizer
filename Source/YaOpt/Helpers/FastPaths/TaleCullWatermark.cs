using System;
using System.Collections.Generic;
using System.Reflection;
using RimWorld;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Per-instance watermark behind <see cref="TaleManager.CheckCullUnusedVolatileTales"/>: the
	/// unused-volatile cull runs in one batch once the list reaches a count threshold, instead of a
	/// whole-list scan on every <see cref="TaleManager.Add"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla <c>CheckCullUnusedVolatileTales</c> walks the whole list every Add to count volatile
	/// unused tales, then runs one full minimum-by-<c>InterestLevel</c> search per tale over the cap.
	/// This gate arms a total-count watermark: an Add only compares the current list size against the
	/// threshold; the batch cull itself collects every volatile unused tale in one traversal, then
	/// removes the excess from the front of list order.
	/// </para>
	/// <para>
	/// Equivalence of the victim choice: vanilla keeps the lowest <c>InterestLevel</c> entries; in a
	/// saturated pool most tales touch the 0.01 <c>InterestLevel</c> floor, so the minimum is 0.01 and
	/// the tie winner is the list-earlier entry. List order is append order = age order, so "oldest
	/// first" picks the same tales as the vanilla tie-break. Between two culls the pool may sit up to
	/// <c>batch</c> entries above the vanilla cap, and those excess entries are exactly the lowest
	/// weight ones; the dilution of the art-weighted random pick is about 0.1%.
	/// </para>
	/// <para>
	/// The newly added tale sits at the list tail, while the victim set is the prefix of list order, so
	/// the tale just added can never be among the victims. Every removal goes through the publicized
	/// vanilla <c>RemoveTale</c>; the list itself is never touched directly.
	/// </para>
	/// <para>
	/// State is bound to the owning <see cref="TaleManager"/> instance: a new game / save swap produces a
	/// different instance and the watermark is re-armed from the loaded list on the next Add. The batch
	/// setting is read fresh whenever a new watermark is computed, so a live setting change takes effect
	/// on the next batch cull instead of being kept on an old threshold.
	/// </para>
	/// <para>
	/// The victim list is a static reused field cleared on every batch cull; the Add path allocates
	/// nothing and uses no LINQ.
	/// </para>
	/// </remarks>
	internal static class TaleCullWatermark
	{
		/// <summary>Vanilla's expected private const <c>MaxUnusedVolatileTales</c>, the lower bound.</summary>
		private const int ExpectedLow = 350;

		private static TaleManager _owner;
		private static int _nextCullAtTotal;
		private static bool _armed;

		private static readonly List<Tale> _victims = new List<Tale>();

		private static int _low;
		private static bool _lowResolved;
		private static bool _lowFailed;

		/// <summary>
		/// Prepare-time validation: reflects the vanilla <c>MaxUnusedVolatileTales</c> private const and
		/// checks it is still 350. Reading the const through a direct C# reference would let the
		/// publicizer inline 350 at the call site, defeating the check; reflection reads the metadata
		/// constant instead. A missing field, non-constant value or changed number disables this option
		/// with a warning rather than culling against an unvalidated cap.
		/// </summary>
		internal static bool ValidateLow()
		{
			if (_lowResolved)
				return true;

			var field = typeof(TaleManager).GetField("MaxUnusedVolatileTales",
				BindingFlags.Static | BindingFlags.NonPublic);
			if (field == null || !field.IsLiteral)
			{
				WarnFailed("could not find TaleManager.MaxUnusedVolatileTales");
				return false;
			}

			var raw = field.GetRawConstantValue();
			if (!(raw is int low) || low != ExpectedLow)
			{
				WarnFailed("TaleManager.MaxUnusedVolatileTales is no longer " + ExpectedLow + " (" + raw + ")");
				return false;
			}

			_low = low;
			_lowResolved = true;
			return true;
		}

		/// <summary>
		/// Reports a failed validation once. <c>Prepare()</c> may run again on every patch pass (a settings
		/// edit re-applies the patches), and the same missing const must not produce three warnings each
		/// time.
		/// </summary>
		private static void WarnFailed(string what)
		{
			if (_lowFailed)
				return;
			_lowFailed = true;
			YaOptMod.Warning("TaleCullWatermark: " + what + "; leaving the vanilla tale cull in place.");
		}

		private static void EnsureInstance(TaleManager manager)
		{
			if (ReferenceEquals(_owner, manager))
				return;

			_owner = manager;
			_armed = false;
			_nextCullAtTotal = 0;
			_victims.Clear();
		}

		/// <summary>
		/// Add Postfix: arms the watermark from the current list on the first Add, then runs the batch
		/// cull once the list reaches the threshold.
		/// </summary>
		internal static void OnAdd(TaleManager manager)
		{
			// Prepare() installs only after ValidateLow() succeeded, so _low is a validated 350 on every
			// path that exists today. The guard is a belt against a later refactor that reaches the Add
			// hook without the validation: culling against the unset _low (0) would empty the whole pool.
			if (!_lowResolved)
				return;

			EnsureInstance(manager);
			var list = manager.AllTalesListForReading;

			var batch = YaOptGlobal.Settings.OptTaleCullWatermarkBatch;
			if (!_armed)
			{
				_nextCullAtTotal = list.Count + batch;
				_armed = true;
			}

#if YAOPT_TALE_PROBE
			TaleCullProbe.RecordAddCheck(list.Count);
#endif

			if (list.Count >= _nextCullAtTotal)
				BatchCull(manager, batch);
		}

		/// <summary>
		/// <see cref="TaleManager.ExposeData"/> <c>PostLoadInit</c> postfix: drops the stale watermark so
		/// the next Add re-arms from the loaded list instead of trusting a pre-load threshold.
		/// </summary>
		internal static void OnPostLoadInit(TaleManager manager)
		{
			_owner = manager;
			_armed = false;
			_nextCullAtTotal = 0;
			_victims.Clear();
		}

		private static void BatchCull(TaleManager manager, int batch)
		{
			if (!_lowResolved)
				return;

			var list = manager.AllTalesListForReading;
			_victims.Clear();

			// Single traversal: collect volatile unused tales and count them in the same pass; the list
			// is not walked a second time just to obtain n. The traversal scale is captured before any
			// removal so the probe measures the pass that actually ran.
			var scanCount = list.Count;
			var n = 0;
			for (var i = 0; i < list.Count; i++)
			{
				var tale = list[i];
				// Def-less entries never survive vanilla's PostLoadInit pruning (TaleManager.cs 22-29),
				// so reading def here would only throw for a mod-inserted stray; skip it like vanilla does.
				if (tale?.def == null)
					continue;
				if (tale.def.type == TaleType.Volatile && tale.Unused)
				{
					_victims.Add(tale);
					n++;
				}
			}

#if YAOPT_TALE_PROBE
			TaleCullProbe.BeginBatch(out var startedAt);
#endif

			if (n > _low)
			{
				// Victims: the first n - Low entries in list order (append order = age order). The
				// just-added tale is at the list tail and is never in this prefix. Each removal goes
				// through vanilla RemoveTale so the P1 index release hook fires when that option is on;
				// the list itself is not edited directly.
				var removeCount = n - _low;
				var removed = 0;
				try
				{
					for (var i = 0; i < removeCount; i++)
					{
						manager.RemoveTale(_victims[i]);
						removed++;
					}
				}
				catch (Exception ex)
				{
					// This runs inside the Add postfix, so an exception from any foreign RemoveTale hook
					// would escape into the Add caller and leave the list half-culled with no recovery.
					// Give up on the rest of the batch here and let the re-arm below record the current
					// size: the leftovers stay in the list and the next batch picks them up as the
					// oldest entries, which is where the abandoned loop would have resumed anyway. No
					// partial retry, because the failing hook would just throw again on the same tale.
					YaOptMod.Warning("TaleCullWatermark: tale cull batch aborted after " + removed + " of " +
						removeCount + " removals (" + ex.GetType().Name + "); the rest stays for the next batch.");
				}
			}

			_victims.Clear();

			// Re-arm with the current list size and the current batch; a live setting change takes
			// effect here instead of on the old threshold.
			_nextCullAtTotal = list.Count + batch;

#if YAOPT_TALE_PROBE
			TaleCullProbe.EndBatch(startedAt, scanCount, manager, _low);
#endif
		}
	}
}
