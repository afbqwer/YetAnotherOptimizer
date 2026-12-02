using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;
using YaOpt.Prepatch;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Decides, once per gene list, whether <see cref="Pawn_GeneTracker"/>'s per-gene tick loops can be
	/// skipped entirely.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>Gene.Tick()</c> is empty in vanilla and no vanilla subclass overrides it, so the per-gene call in
	/// <c>GeneTrackerTick</c> has nothing to run. <c>Gene.TickInterval</c> only does work when Biotech is
	/// active, the gene def has a positive <c>mentalBreakMtbDays</c> and a <c>mentalBreakDef</c>. The plan
	/// therefore only needs the runtime gene types plus those static def fields, and is rebuilt whenever
	/// the live list changes.
	/// </para>
	/// <para>
	/// The stamp is an injected field on <see cref="Pawn_GeneTracker"/>. A zero stamp means "no plan yet",
	/// which is also correct for a tracker that has never ticked, so no initializer is needed. Both the
	/// list reference and <c>List&lt;T&gt;._version</c> are checked before reusing a plan.
	/// </para>
	/// <para>
	/// Skipping the loop bypasses any patch on <c>Gene.Tick</c>/<c>Gene.TickInterval</c> and any transpiler
	/// on the two tracker methods, so both are treated as conflicts and disable the phase. Subclasses that
	/// override a phase method are never skipped; their genes keep the vanilla loop.
	/// </para>
	/// </remarks>
	/// <seealso cref="Prepatch.PrepatcherFreePatches"/>
	public static class GeneTickSkip
	{
		private const byte TickPlan = 1;

		private const byte IntervalPlan = 2;

		private const byte TickFlag = 1;

		private const byte IntervalFlag = 2;

		/// <summary>Per-tracker proof that the plan still describes the live gene lists.</summary>
		public struct Stamp
		{
			/// <summary>The xenogene list the plan was derived from.</summary>
			public List<Gene> Xenogenes;

			/// <summary><c>List._version</c> of that list when the plan was derived.</summary>
			public int XenoVersion;

			/// <summary>The endogene list the plan was derived from.</summary>
			public List<Gene> Endogenes;

			/// <summary><c>List._version</c> of that list when the plan was derived.</summary>
			public int EndoVersion;

			/// <summary>The phases that can be skipped for this list, or zero when neither can.</summary>
			public byte Plan;

			/// <summary>False until the first plan is built, so an all-zero stamp is never trusted.</summary>
			public bool Built;
		}

		/// <summary>
		/// True when <c>GeneTrackerTick</c> may skip its loop. Read by the rewritten Assembly-CSharp body,
		/// so it has to stay public.
		/// </summary>
		public static bool TickActive;

		/// <summary>
		/// True when <c>GeneTrackerTickInterval</c> may skip its loop. Read by the rewritten
		/// Assembly-CSharp body, so it has to stay public.
		/// </summary>
		public static bool IntervalActive;

		/// <summary>Whether the base <c>Gene.Tick</c> phase can be skipped at all.</summary>
		internal static bool TickPhaseAvailable;

		/// <summary>Whether the base <c>Gene.TickInterval</c> phase can be skipped at all.</summary>
		internal static bool IntervalPhaseAvailable;

		private static readonly Dictionary<Type, byte> TypeFlags = new Dictionary<Type, byte>(128);

		private static readonly Type[] IntervalParameters = { typeof(int) };

		/// <summary>GPP's hash-gate dedup transpiler, accepted on <c>Gene.TickInterval</c>.</summary>
		private const string GppHashLoopType = "GUIPerformancePatch.GppHashLoop";

		private static bool _probed;

		private static bool _probePassed;

		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
		private static extern ref int UVersion<T>(List<T> list);

		/// <summary>
		/// Proves the injected stamp and <c>List._version</c> access work. The phase availability itself is
		/// recomputed by <see cref="Evaluate"/>, because a Harmony patch can only be observed after every
		/// mod has applied its patches.
		/// </summary>
		internal static bool Resolve()
		{
			if (_probed)
				return _probePassed;
			_probed = true;

			try
			{
				var tracker = (Pawn_GeneTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_GeneTracker));
				var list = new List<Gene>();
				var before = UVersion(list);
				list.Add(null);
				if (UVersion(list) == before)
					return false;

				ref var stamp = ref PrepatcherFields.GeneTick(tracker);
				stamp.Xenogenes = list;
				_probePassed = ReferenceEquals(stamp.Xenogenes, list);
			}
			catch (Exception)
			{
				_probePassed = false;
			}
			return _probePassed;
		}

		/// <summary>
		/// Recomputes which phases can be skipped from the current Harmony patch set and the base bodies.
		/// Deliberately not cached: the first call can run before other mods have applied their patches.
		/// </summary>
		internal static void Evaluate()
		{
			var tick = AccessTools.Method(typeof(Gene), nameof(Gene.Tick));
			var interval = AccessTools.Method(typeof(Gene), nameof(Gene.TickInterval), IntervalParameters);
			var trackerTick = AccessTools.Method(typeof(Pawn_GeneTracker),
				nameof(Pawn_GeneTracker.GeneTrackerTick));
			var trackerInterval = AccessTools.Method(typeof(Pawn_GeneTracker),
				nameof(Pawn_GeneTracker.GeneTrackerTickInterval), IntervalParameters);
			var active = AccessTools.PropertyGetter(typeof(Gene), nameof(Gene.Active));

			// Both loops read Active for every gene first, so every patch on that getter has to count.
			var activePatched = active == null || PatchConflictGuard.HasForeignPatch(active);

			TickPhaseAvailable = tick != null && IsBaseBodyEmpty(tick) && !activePatched &&
				!PatchConflictGuard.HasForeignPatch(tick) && !HasForeignTranspiler(trackerTick);
			IntervalPhaseAvailable = interval != null && !activePatched &&
				!HasBlockingForeignPatch(interval, IsCompatibleIntervalPatch) &&
				!HasForeignTranspiler(trackerInterval);
		}

		/// <summary>
		/// Returns every reason the loop must not be skipped, or null when it may. The compatibility helper
		/// turns this into a default-off patch conflict.
		/// </summary>
		internal static List<string> FindConflict()
		{
			Evaluate();

			// One usable phase is enough to keep the option on; the runtime gates select the phase.
			if (TickPhaseAvailable || IntervalPhaseAvailable)
				return null;

			var reasons = new List<string>();
			var tick = AccessTools.Method(typeof(Gene), nameof(Gene.Tick));
			var interval = AccessTools.Method(typeof(Gene), nameof(Gene.TickInterval), IntervalParameters);

			if (tick == null)
			{
				reasons.Add("Gene.Tick is missing");
			}
			else
			{
				if (!IsBaseBodyEmpty(tick))
					reasons.Add("Gene.Tick is no longer empty");
				PatchConflictGuard.CollectForeignConflicts(tick, includeAll: true, reasons);
			}

			if (interval == null)
			{
				reasons.Add("Gene.TickInterval is missing");
			}
			else
			{
				PatchConflictGuard.CollectForeignConflicts(interval, includeAll: true, reasons,
					IsCompatibleIntervalPatch);
			}

			var active = AccessTools.PropertyGetter(typeof(Gene), nameof(Gene.Active));
			if (active == null)
			{
				reasons.Add("Gene.Active is missing");
			}
			else
			{
				PatchConflictGuard.CollectForeignConflicts(active, includeAll: true, reasons);
			}

			var trackerTick = AccessTools.Method(typeof(Pawn_GeneTracker),
				nameof(Pawn_GeneTracker.GeneTrackerTick));
			if (trackerTick != null)
				PatchConflictGuard.CollectForeignTranspilers(trackerTick, reasons);

			var trackerInterval = AccessTools.Method(typeof(Pawn_GeneTracker),
				nameof(Pawn_GeneTracker.GeneTrackerTickInterval), IntervalParameters);
			if (trackerInterval != null)
				PatchConflictGuard.CollectForeignTranspilers(trackerInterval, reasons);

			return reasons.Count == 0 ? null : reasons;
		}

		/// <summary>Replacement gate for <c>Pawn_GeneTracker.GeneTrackerTick</c>.</summary>
		public static bool SkipTick(Pawn_GeneTracker tracker)
		{
			return (AcquirePlan(tracker) & TickPlan) != 0;
		}

		/// <summary>Replacement gate for <c>Pawn_GeneTracker.GeneTrackerTickInterval</c>.</summary>
		/// <remarks>
		/// The vanilla method ends with a tutorial hook that runs even when both gene loops are empty, so
		/// the skipped path still has to replay it. The vanilla early return for a game without Biotech has
		/// to stay first, because the hook is Biotech content.
		/// </remarks>
		public static bool SkipTickInterval(Pawn_GeneTracker tracker, int delta)
		{
			if ((AcquirePlan(tracker) & IntervalPlan) == 0)
				return false;

			if (ModLister.BiotechInstalled)
			{
				var pawn = tracker.pawn;
				if (pawn != null && pawn.Spawned && tracker.Xenotype != XenotypeDefOf.Baseliner &&
					pawn.IsHashIntervalTick(300, delta))
				{
					LessonAutoActivator.TeachOpportunity(ConceptDefOf.GenesAndXenotypes,
						OpportunityType.Important);
				}
			}

			return true;
		}

		private static byte AcquirePlan(Pawn_GeneTracker tracker)
		{
			if (tracker == null)
				return 0;

			ref var stamp = ref PrepatcherFields.GeneTick(tracker);
			var xeno = tracker.Xenogenes;
			var endo = tracker.Endogenes;
			var xenoVersion = VersionOf(xeno);
			var endoVersion = VersionOf(endo);

			if (!stamp.Built ||
				!ReferenceEquals(stamp.Xenogenes, xeno) || stamp.XenoVersion != xenoVersion ||
				!ReferenceEquals(stamp.Endogenes, endo) || stamp.EndoVersion != endoVersion)
			{
				stamp.Plan = BuildPlan(xeno, endo);
				stamp.Xenogenes = xeno;
				stamp.XenoVersion = xenoVersion;
				stamp.Endogenes = endo;
				stamp.EndoVersion = endoVersion;
				stamp.Built = true;
			}

			return stamp.Plan;
		}

		private static byte BuildPlan(List<Gene> xeno, List<Gene> endo)
		{
			var plan = (byte)0;
			if (TickPhaseAvailable && AllTickSkippable(xeno) && AllTickSkippable(endo))
				plan |= TickPlan;
			if (IntervalPhaseAvailable && AllIntervalSkippable(xeno) && AllIntervalSkippable(endo))
				plan |= IntervalPlan;
			return plan;
		}

		private static bool AllTickSkippable(List<Gene> genes)
		{
			if (genes == null)
				return true;

			for (var i = 0; i < genes.Count; i++)
			{
				var gene = genes[i];
				if (gene == null || (TypeFlagsOf(gene.GetType()) & TickFlag) == 0)
					return false;
			}
			return true;
		}

		private static bool AllIntervalSkippable(List<Gene> genes)
		{
			if (genes == null)
				return true;

			for (var i = 0; i < genes.Count; i++)
			{
				var gene = genes[i];
				if (gene?.def == null || (TypeFlagsOf(gene.GetType()) & IntervalFlag) == 0)
					return false;

				// Gene.TickInterval is a no-op unless all three static conditions hold.
				if (ModsConfig.BiotechActive &&
					gene.def.mentalBreakMtbDays > 0f &&
					gene.def.mentalBreakDef != null)
					return false;
			}
			return true;
		}

		private static byte TypeFlagsOf(Type type)
		{
			byte flags;
			if (TypeFlags.TryGetValue(type, out flags))
				return flags;

			try
			{
				flags = 0;
				if (ActiveIsVanilla(type))
				{
					if (DeclaresBaseMethod(type, nameof(Gene.Tick), null))
						flags |= TickFlag;
					if (DeclaresBaseMethod(type, nameof(Gene.TickInterval), IntervalParameters))
						flags |= IntervalFlag;
				}
			}
			catch (Exception)
			{
				flags = 0;
			}

			TypeFlags[type] = flags;
			return flags;
		}

		/// <summary>
		/// True when <c>Gene.Active</c> is not overridden outside the vanilla assembly. The tracker calls the
		/// getter for every gene before ticking it, so a mod override could do work there and skipping the
		/// loop would skip it. Vanilla overrides, such as <c>Gene_ChemicalDependency</c>, are read-only.
		/// </summary>
		private static bool ActiveIsVanilla(Type type)
		{
			var getter = type.GetProperty(nameof(Gene.Active),
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetGetMethod(true);
			return getter == null || getter.DeclaringType == typeof(Gene) ||
				getter.DeclaringType.Assembly == typeof(Gene).Assembly;
		}

		private static bool DeclaresBaseMethod(Type type, string name, Type[] parameters)
		{
			var method = type.GetMethod(name,
				BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
				parameters ?? Type.EmptyTypes, null);
			return method != null && method.DeclaringType == typeof(Gene);
		}

		private static int VersionOf(List<Gene> list)
		{
			return list == null ? 0 : UVersion(list);
		}

		private static bool HasForeignTranspiler(MethodBase method)
		{
			if (method == null)
				return true;

			var reasons = new List<string>(1);
			PatchConflictGuard.CollectForeignTranspilers(method, reasons);
			return reasons.Count > 0;
		}

		private static bool HasBlockingForeignPatch(MethodBase method,
			Func<MethodBase, Patch, bool> compatiblePatch)
		{
			if (method == null)
				return true;

			var reasons = new List<string>(1);
			PatchConflictGuard.CollectForeignConflicts(method, includeAll: true, reasons,
				compatiblePatch);
			return reasons.Count > 0;
		}

		/// <summary>
		/// GPP's hash-loop transpiler only rewrites the pure <c>IsHashIntervalTick</c> gate inside
		/// <c>Gene.TickInterval</c>. The branch behind that gate still starts with the per-def conditions a
		/// skipped plan already rejects, so the rewrite cannot make a skipped gene do work.
		/// </summary>
		private static bool IsCompatibleIntervalPatch(MethodBase target, Patch patch)
		{
			return patch?.PatchMethod?.DeclaringType?.FullName == GppHashLoopType &&
				patch.PatchMethod.ReturnType == typeof(IEnumerable<CodeInstruction>);
		}

		private static bool IsBaseBodyEmpty(MethodBase method)
		{
			var il = method?.GetMethodBody()?.GetILAsByteArray();
			if (il == null || il.Length == 0)
				return false;

			// Single-byte opcodes only, so a real instruction anywhere in the body fails the test.
			var sawRet = false;
			for (var i = 0; i < il.Length; i++)
			{
				if (il[i] == OpCodes.Ret.Value)
				{
					sawRet = true;
					continue;
				}
				if (il[i] != OpCodes.Nop.Value)
					return false;
			}
			return sawRet;
		}
	}
}
