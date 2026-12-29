using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Gilzoide.ManagedJobs;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Unity.Jobs;
using UnityEngine;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Pre-draws dirty colonist-bar portraits on worker threads inside the map capture window.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The colonist bar reads its portraits during the UI build, after the map capture finishes. A dirty
	/// portrait's first <c>PortraitsCache.Get</c> runs the pawn's CPU-side
	/// <c>PawnRenderTree.ParallelPreDraw</c> on the main thread inside that UI build. The batcher takes
	/// that preparation earlier: at the start of the map capture it enumerates the visible colonists,
	/// keeps the ones whose cached portrait is dirty or has no render texture, and runs their
	/// <c>ParallelPreDraw</c> in one worker batch. The batch is waited on at the end of the capture, so
	/// the trees are ready before the UI build reads them. <see cref="ParallelPreDrawOrSkip"/> replaces
	/// the vanilla call inside <c>PawnRenderer.RenderCache</c> and skips the repeat main-thread pass when
	/// every recorded parameter still matches the ones the vanilla body would see.
	/// </para>
	/// <para>
	/// The fingerprint covers every <see cref="PawnDrawParms"/> field that vanilla <c>ShouldRecache</c>
	/// and the render tree care about: pawn, matrix, facing, rot draw mode, posture, flags, tint, bed,
	/// skip flags, head flip, foam, death, crawling, swimming, carried thing and statue color. A mismatch,
	/// a failed worker, a missing cached texture or an unrecognized member always falls back to the
	/// vanilla main-thread pass. This path only prepares the CPU tree; the GPU bake still happens at the
	/// portrait's own call site, exactly as in vanilla.
	/// </para>
	/// <para>
	/// Reflection against the private <c>PortraitsCache</c> internals resolves once at startup; any
	/// member that fails to resolve puts the batcher in fail-closed mode, and every call below runs the
	/// vanilla path.
	/// </para>
	/// </remarks>
	internal static class PortraitPreDrawBatcher
	{
		private struct PendingPortrait
		{
			public Pawn Pawn;

			public PawnRenderTree Tree;

			public PawnDrawParms Parms;

			public PawnDrawParms AdjustedParms;

			public PawnRenderNode RootNode;

			public AnimationDef CurrentAnimation;

			public int AnimationStartTick;

			public bool Consumed;

			public bool Invalid;
		}

		private struct PortraitPreDrawJob : IJobParallelFor
		{
			public List<PendingPortrait> Items;

			public void Execute(int index)
			{
				EnterJobPass();
				try
				{
					Items[index].Tree.ParallelPreDraw(Items[index].Parms);
				}
				catch (Exception ex)
				{
					// JobHandle.Complete does not guarantee rethrowing worker exceptions, so the first
					// one is captured here and inspected on the main thread after the handle settles.
					Interlocked.CompareExchange(ref PortraitPreDrawBatcher._jobException, ex, null);
				}
				finally
				{
					ExitJobPass();
				}
			}
		}

		private static bool _bound;
		private static bool _bindingFailed;

		private static FieldInfo _cachedPortraitsField;
		private static Type _cachedPortraitType;
		private static FieldInfo _pSize;
		private static FieldInfo _pCameraOffset;
		private static FieldInfo _pCameraZoom;
		private static FieldInfo _pRotation;
		private static FieldInfo _pRenderHeadgear;
		private static FieldInfo _pRenderClothes;
		private static FieldInfo _pStylingStation;
		private static FieldInfo _pOverrideApparelColors;
		private static FieldInfo _pOverrideHairColor;
		private static FieldInfo _pOverrideHealthState;
		private static PropertyInfo _cDirty;
		private static PropertyInfo _cRenderTexture;

		private static readonly List<PendingPortrait> _pending = new List<PendingPortrait>(32);
		private static readonly Dictionary<PawnRenderTree, int> _lookup = new Dictionary<PawnRenderTree, int>(32);
		private static readonly HashSet<int> _seenPawnIds = new HashSet<int>();
		private static JobHandle _handle;
		private static bool _scheduled;
		private static bool _completed;
		private static bool _failed;
		private static Exception _jobException;

		[ThreadStatic] private static int _inJob;

		// Per-site install skip flags: the two patches install independently, so one site's failure
		// must not clear the other's skip marker. The binding flag covers the shared reflection step.
		private static string _installNote;
		private static bool _bindingSkipped;
		private static bool _renderCacheSkipped;
		private static bool _captureFrameSkipped;
		private const string InstallSkipFallback =
			"The portrait pre-draw batching internals or the RenderCache call site could not be resolved; vanilla portrait pre-draw is kept this session.";

		static PortraitPreDrawBatcher()
		{
			UpdateCallbackHelper.RegisterClearCacheCallback(Reset);
		}

		/// <summary>
		/// Resolves the reflected PortraitsCache members once. Returns false when any member is missing,
		/// in which case the batcher stays fail-closed.
		/// </summary>
		internal static bool EnsureBound()
		{
			if (_bound)
				return !_bindingFailed;

			_bound = true;
			try
			{
				_cachedPortraitsField = AccessTools.Field(typeof(PortraitsCache), "cachedPortraits");
				var paramsType = AccessTools.Inner(typeof(PortraitsCache), "PortraitParams");
				_cachedPortraitType = AccessTools.Inner(typeof(PortraitsCache), "CachedPortrait");
				if (_cachedPortraitsField == null || paramsType == null || _cachedPortraitType == null)
					throw new MissingMemberException("PortraitsCache nested state");

				_pSize = AccessTools.Field(paramsType, "size");
				_pCameraOffset = AccessTools.Field(paramsType, "cameraOffset");
				_pCameraZoom = AccessTools.Field(paramsType, "cameraZoom");
				_pRotation = AccessTools.Field(paramsType, "rotation");
				_pRenderHeadgear = AccessTools.Field(paramsType, "renderHeadgear");
				_pRenderClothes = AccessTools.Field(paramsType, "renderClothes");
				_pStylingStation = AccessTools.Field(paramsType, "stylingStation");
				_pOverrideApparelColors = AccessTools.Field(paramsType, "overrideApparelColors");
				_pOverrideHairColor = AccessTools.Field(paramsType, "overrideHairColor");
				_pOverrideHealthState = AccessTools.Field(paramsType, "overrideHealthState");
				_cDirty = AccessTools.Property(_cachedPortraitType, "Dirty");
				_cRenderTexture = AccessTools.Property(_cachedPortraitType, "RenderTexture");

				if (_pSize == null || _pCameraOffset == null || _pCameraZoom == null || _pRotation == null
					|| _pRenderHeadgear == null || _pRenderClothes == null || _pStylingStation == null
					|| _pOverrideApparelColors == null || _pOverrideHairColor == null || _pOverrideHealthState == null
					|| _cDirty == null || _cRenderTexture == null)
					throw new MissingMemberException("PortraitParams / CachedPortrait member");

				_bindingFailed = false;
			}
			catch (Exception ex)
			{
				_bindingFailed = true;
				_bindingSkipped = true;
				YaOptMod.Warning("OptPortraitPreDrawBatching: could not resolve PortraitsCache internals; pre-draw batching skipped: " + ex.Message);
			}

			return !_bindingFailed;
		}

		internal static void ReportRenderCacheSkipped()
		{
			_renderCacheSkipped = true;
		}

		internal static void ClearRenderCacheSkipped()
		{
			_renderCacheSkipped = false;
		}

		internal static void ReportCaptureFrameSkipped()
		{
			_captureFrameSkipped = true;
		}

		internal static void ClearCaptureFrameSkipped()
		{
			_captureFrameSkipped = false;
		}

		/// <summary>
		/// Re-writes the option's skip marker after the install pass, mirroring the other startup
		/// detectors.
		/// </summary>
		internal static void ApplyInstallNote()
		{
			var option = YaOptMod.Instance?.Settings?.OptPortraitPreDrawBatching;
			var active = !(_bindingSkipped || _renderCacheSkipped || _captureFrameSkipped);
			RuntimeSkipNote.Apply(option, active, ref _installNote, InstallSkipFallback);
		}

		/// <summary>
		/// Runs on the CaptureFrame prefix: settles the previous frame's batch, then collects and
		/// schedules this frame's eligible colonist-bar portraits. Never throws into the original method.
		/// </summary>
		internal static void BeginFrameAndCollect()
		{
			if (!EnsureBound() || _bindingFailed)
				return;

			if (_scheduled)
			{
				Complete();
				if (_failed)
					return;
			}

			// Settle succeeded (or nothing was scheduled): a stale failure from a previous frame must
			// not keep this frame's entries on the vanilla path.
			_failed = false;

			if (!ConditionsSatisfied())
			{
				ClearPending();
				return;
			}

			try
			{
				Collect();
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("OptPortraitPreDrawBatching: portrait collection failed; vanilla path kept: " + ex.Message);
				ClearPending();
			}
		}

		/// <summary>
		/// Waits for the scheduled batch and validates its result. Called from the CaptureFrame postfix
		/// and finalizer; idempotent and safe on the failure path.
		/// </summary>
		internal static void Complete()
		{
			if (!_scheduled)
				return;

			_scheduled = false;
			try
			{
				_handle.Complete();
			}
			catch (Exception ex)
			{
				Fail(ex);
				return;
			}

			if (_jobException != null)
			{
				Fail(_jobException);
				return;
			}

			_jobException = null;
			FinalizeCompletedBatch();
		}

		/// <summary>
		/// Replacement for the <c>PawnRenderTree.ParallelPreDraw</c> call inside <c>RenderCache</c>.
		/// Skips the repeat main-thread pass only when the recorded batch entry still matches; otherwise
		/// runs the vanilla call.
		/// </summary>
		internal static void ParallelPreDrawOrSkip(PawnRenderTree tree, PawnDrawParms parms)
		{
			if (tree == null)
				return;

			if (!UnityData.IsInMainThread || _inJob > 0)
			{
				tree.ParallelPreDraw(parms);
				return;
			}

			// The batch may still be running on workers: wait here before reading any shared tree state
			// so the main-thread pass never races a worker writing the same tree.
			if (_scheduled)
				Complete();

			if (_failed || !_completed || _pending.Count == 0)
			{
				tree.ParallelPreDraw(parms);
				return;
			}

			var index = FindIndex(tree);
			if (index < 0)
			{
				tree.ParallelPreDraw(parms);
				return;
			}

			var entry = _pending[index];
			if (entry.Invalid || entry.Consumed)
			{
				tree.ParallelPreDraw(parms);
				return;
			}

			if (tree.rootNode == null || !ReferenceEquals(tree.rootNode, entry.RootNode) || ParallelPreDrawHelper.FastRecacheRequested(tree.rootNode))
			{
				tree.ParallelPreDraw(parms);
				return;
			}

			if (!ReferenceEquals(tree.currentAnimation, entry.CurrentAnimation)
				|| tree.animationStartTick != entry.AnimationStartTick)
			{
				tree.ParallelPreDraw(parms);
				return;
			}

			// The raw prepared parms carry skipFlags/flipHead zeroed; AdjustParms derives those from
			// apparel and genes, so compare the incoming parms both raw and adjusted against the batch's
			// captured state.
			var adjusted = parms;
			tree.AdjustParms(ref adjusted);
			if (!ParmsEqual(tree.oldParms, entry.AdjustedParms)
				|| !ParmsEqual(adjusted, entry.AdjustedParms)
				|| !ParmsEqual(parms, entry.Parms))
			{
				tree.ParallelPreDraw(parms);
				return;
			}

			entry.Consumed = true;
			_pending[index] = entry;
		}

		/// <summary>
		/// Read-save cleanup on load/reset. Any still-running handle is settled before the trees are
		/// dirtied so a half-written batch cannot leave a stale portrait tree behind.
		/// </summary>
		internal static void Reset()
		{
			if (_scheduled)
			{
				try
				{
					_handle.Complete();
				}
				catch (Exception ex)
				{
					YaOptMod.Warning("OptPortraitPreDrawBatching: pending job failed during reset: " + ex.Message);
				}

				for (var i = 0; i < _pending.Count; i++)
				{
					try
					{
						_pending[i].Tree?.SetDirty();
					}
					catch
					{
						// Keep the reset going even if one tree rejects the dirty call.
					}
				}
			}

			ClearPending();
			_completed = false;
			_failed = false;
			_jobException = null;
		}

		private static bool ConditionsSatisfied()
		{
			if (!UnityData.IsInMainThread)
				return false;
			if (Current.ProgramState != ProgramState.Playing)
				return false;
			if (!WorldRendererUtility.DrawingMap)
				return false;
			if (MapGenerator.mapBeingGenerated != null)
				return false;
			if (Find.CurrentMap == null)
				return false;

			var bar = Find.ColonistBar;
			if (bar == null || !bar.Visible)
				return false;

			if (RimWorldWaylith.LongEventState.EventWithoutStandardWindowRunning)
				return false;
			if (DebugViewSettings.singleThreadedDrawing)
				return false;

			return true;
		}

		private static void Collect()
		{
			_pending.Clear();
			_lookup.Clear();
			_seenPawnIds.Clear();

			var bar = Find.ColonistBar;
			var entries = bar.Entries;
			var portraitDict = FindColonistPortraitDictionary();

			var settings = YaOptGlobal.Settings;
			var throttleOn = settings != null && settings.OptPortraitRebuildThrottle.Enabled && settings.PortraitRebuildWindowMs > 0;

			for (var i = 0; i < entries.Count; i++)
			{
				var pawn = entries[i].pawn;
				if (pawn == null || pawn.Dead || pawn.Destroyed)
					continue;
				if (!_seenPawnIds.Add(pawn.thingIDNumber))
					continue;

				var drawer = pawn.Drawer;
				if (drawer == null)
					continue;
				var renderer = drawer.renderer;
				if (renderer == null)
					continue;
				var tree = renderer.renderTree;
				if (tree == null)
					continue;

				if (portraitDict != null && portraitDict.Contains(pawn))
				{
					if (!EntryNeedsRender(portraitDict[pawn]))
						continue;
				}
				else if (portraitDict == null)
				{
					// The colonist-bar parameter set has not been built yet: treat the pawn like a
					// cache miss, so the first Get's main-thread pass can still be warmed in advance.
				}

				if (throttleOn && !PortraitRebuildThrottle.WouldRebuild(pawn))
					continue;

				try
				{
					AddPending(pawn, renderer, tree);
				}
				catch (Exception ex)
				{
					YaOptMod.Debug("OptPortraitPreDrawBatching: skip pre-draw setup for " + pawn + ": " + ex.Message);
				}
			}

			if (_pending.Count == 0)
			{
				_scheduled = false;
				_completed = false;
				return;
			}

			// Batch size 1: a colony only has a few dozen portraits, so one job item per pawn spreads
			// the work across workers instead of chaining several portraits onto the same one. The
			// wrapper's own DisposeJob frees the GCHandle after the batch completes; the handle here
			// only keeps the main job for the main-thread wait.
			_jobException = null;
			var job = new PortraitPreDrawJob { Items = _pending };
			var managed = new ManagedJobParallelFor(job);
			_handle = managed.Schedule(_pending.Count, 1);
			_scheduled = true;
			_completed = false;
			_failed = false;
		}

		private static IDictionary FindColonistPortraitDictionary()
		{
			var portraits = _cachedPortraitsField.GetValue(null) as IDictionary;
			if (portraits == null)
				return null;

			foreach (DictionaryEntry entry in portraits)
			{
				if (KeyMatchesColonistBar(entry.Key))
					return entry.Value as IDictionary;
			}

			return null;
		}

		private static bool KeyMatchesColonistBar(object key)
		{
			if (key == null)
				return false;

			var size = (Vector2)_pSize.GetValue(key);
			var offset = (Vector3)_pCameraOffset.GetValue(key);
			var zoom = (float)_pCameraZoom.GetValue(key);
			var rotation = (Rot4)_pRotation.GetValue(key);
			var renderHeadgear = (bool)_pRenderHeadgear.GetValue(key);
			var renderClothes = (bool)_pRenderClothes.GetValue(key);
			var stylingStation = (bool)_pStylingStation.GetValue(key);
			var overrideApparelColors = _pOverrideApparelColors.GetValue(key);
			var overrideHairColor = _pOverrideHairColor.GetValue(key);
			var overrideHealthState = _pOverrideHealthState.GetValue(key);

			// PortraitsCache.Get applies the supersample factor before the UI scale, in this order.
			var expectedSize = ColonistBarColonistDrawer.PawnTextureSize * 1.25f * Prefs.UIScale;
			return size == expectedSize
				&& offset == ColonistBarColonistDrawer.PawnTextureCameraOffset
				&& zoom == ColonistBarColonistDrawer.PawnTextureCameraZoom
				&& rotation == Rot4.South
				&& renderHeadgear
				&& renderClothes
				&& !stylingStation
				&& overrideApparelColors == null
				&& overrideHairColor == null
				&& overrideHealthState == null;
		}

		private static bool EntryNeedsRender(object cached)
		{
			if (cached == null)
				return true;

			var dirty = (bool)_cDirty.GetValue(cached);
			if (dirty)
				return true;

			var rt = _cRenderTexture.GetValue(cached) as RenderTexture;
			return rt == null || !rt.IsCreated();
		}

		private static void AddPending(Pawn pawn, PawnRenderer renderer, PawnRenderTree tree)
		{
			renderer.EnsureGraphicsInitialized();

			var renderHead = pawn.health.hediffSet.HasHead;
			var flags = renderer.DefaultRenderFlagsNow
				| PawnRenderFlags.Cache
				| PawnRenderFlags.DrawNow
				| PawnRenderFlags.Portrait
				| PawnRenderFlags.Headgear
				| PawnRenderFlags.Clothes;
			if (!renderHead)
				flags |= PawnRenderFlags.HeadStump;

			// Mirror PortraitParams.RenderPortrait: downed/non-mobile pawns get the lying-down camera
			// angle and the offset along the body, mobile pawns get the plain camera.
			var needsLyingAngle = pawn.health.State != PawnHealthState.Mobile && !pawn.ageTracker.CurLifeStage.alwaysDowned;
			var angle = needsLyingAngle ? 85f : 0f;
			var offset = needsLyingAngle ? new Vector3(-0.18f, 0f, -0.18f) : Vector3.zero;

			var parms = renderer.GetDrawParms(Vector3.zero + offset, angle, Rot4.South, renderer.CurRotDrawMode, flags);

			_pending.Add(new PendingPortrait
			{
				Pawn = pawn,
				Tree = tree,
				Parms = parms,
				RootNode = tree.rootNode,
				CurrentAnimation = tree.currentAnimation,
				AnimationStartTick = tree.animationStartTick
			});
		}

		private static void FinalizeCompletedBatch()
		{
			_completed = true;
			for (var i = 0; i < _pending.Count; i++)
			{
				var entry = _pending[i];
				var tree = entry.Tree;
				if (tree == null
					|| tree.rootNode == null
					|| !ReferenceEquals(tree.rootNode, entry.RootNode)
					|| !ReferenceEquals(tree.oldParms.pawn, entry.Pawn))
				{
					entry.Invalid = true;
				}
				else
				{
					entry.AdjustedParms = tree.oldParms;
				}

				_pending[i] = entry;
			}

			_lookup.Clear();
		}

		private static void Fail(Exception ex)
		{
			_failed = true;
			_completed = false;
			_jobException = null;
			YaOptMod.Warning("OptPortraitPreDrawBatching: worker pre-draw failed; affected trees dirtied and vanilla path kept: " + ex.Message);

			for (var i = 0; i < _pending.Count; i++)
			{
				try
				{
					// oldParms may already carry the portrait parms, so ShouldRecache could misjudge a
					// later vanilla pass; SetDirty clears oldParms, rootNode and drawRequests.
					_pending[i].Tree?.SetDirty();
				}
				catch
				{
					// Keep the failure cleanup going past a rejecting tree.
				}
			}

			ClearPending();
		}

		private static void ClearPending()
		{
			_pending.Clear();
			_lookup.Clear();
			_handle = default;
			_scheduled = false;
		}

		private static int FindIndex(PawnRenderTree tree)
		{
			if (_lookup.Count != _pending.Count)
			{
				_lookup.Clear();
				for (var i = 0; i < _pending.Count; i++)
					_lookup[_pending[i].Tree] = i;
			}

			return _lookup.TryGetValue(tree, out var index) ? index : -1;
		}

		private static bool ParmsEqual(in PawnDrawParms a, in PawnDrawParms b)
		{
			if (!ReferenceEquals(a.pawn, b.pawn))
				return false;
			if (!a.matrix.Equals(b.matrix))
				return false;
			if (!(a.facing == b.facing))
				return false;
			if (a.rotDrawMode != b.rotDrawMode)
				return false;
			if (a.posture != b.posture)
				return false;
			if (a.flags != b.flags)
				return false;
			if (!(a.tint == b.tint))
				return false;
			if (!ReferenceEquals(a.bed, b.bed))
				return false;
			if (a.skipFlags != b.skipFlags)
				return false;
			if (a.flipHead != b.flipHead)
				return false;
			if (a.coveredInFoam != b.coveredInFoam)
				return false;
			if (a.dead != b.dead)
				return false;
			if (a.crawling != b.crawling)
				return false;
			if (a.swimming != b.swimming)
				return false;
			if (!ReferenceEquals(a.carriedThing, b.carriedThing))
				return false;
			return StatueColorEqual(a.statueColor, b.statueColor);
		}

		private static bool StatueColorEqual(Color? a, Color? b)
		{
			if (a.HasValue != b.HasValue)
				return false;
			return !a.HasValue || a.Value.Equals(b.Value);
		}

		private static void EnterJobPass()
		{
			_inJob++;
		}

		private static void ExitJobPass()
		{
			_inJob--;
		}
	}
}
