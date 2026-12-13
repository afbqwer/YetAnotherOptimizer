#if YAOPT_RENDER_PROBE
using System;
using System.Diagnostics;
using Waylith.Profiling;
using Waylith.Rendering;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Frame-profiler scopes and diagnostic counters for <c>MapRenderFeature.CaptureFrame()</c>.
	/// </summary>
	/// <remarks>
	/// Diagnostic-only instrumentation, and compiled only into a probe build
	/// (<c>-p:YaOptRenderProbe=true</c>, <c>YAOPT_RENDER_PROBE</c>): no normal build contains it. All
	/// state is thread-static: engine helpers are shared with other render features and with the
	/// render thread, so a scope is only opened while a map capture is in progress on the current
	/// thread. A default ScopeHandle is a no-op on Dispose, so End/Abort calls are safe even when the
	/// matching Begin was skipped.
	/// </remarks>
	internal static class MapRenderProfiler
	{
		private const string FlushTexturesLabel = "YaOpt/MRF/FlushTextures";

		private const string DrainMeshUploadsLabel = "YaOpt/MRF/DrainMeshUploads";

		private const string SnapshotCommandsLabel = "YaOpt/MRF/SnapshotCommands";

		private const string DepthOrderLabel = "YaOpt/MRF/DepthOrder";

		private const string MakeDrawItemsLabel = "YaOpt/MRF/MakeDrawItems";

		private const string PersistAndGrabsLabel = "YaOpt/MRF/PersistAndGrabs";

		private const string FinalizeLabel = "YaOpt/MRF/Finalize";

		private const string ResolveMeshLabel = "YaOpt/MRF/TryResolveMesh";

		private const string BindingResolveLabel = "YaOpt/MRF/BindingResolve";

		private const string ApplyOverridesLabel = "YaOpt/MRF/ApplyOverrides";

		private const string RentAndWriteLabel = "YaOpt/MRF/RentAndWrite";

		/// <summary>
		/// Per-command scopes are too expensive at full rate. Time sub-stages on one out of
		/// this many TryMake calls; counts are always exact.
		/// </summary>
		private const int TryMakeSampleInterval = 16;

		/// <summary>
		/// Matches the transparent cut-off in TransparentDepthOrder.Compute.
		/// </summary>
		private const int TransparentQueueMax = 2500;

		private const int CounterLogInterval = 60;

		[ThreadStatic]
		private static FrameProfiler.ScopeHandle _flushTextures;

		[ThreadStatic]
		private static FrameProfiler.ScopeHandle _drainMeshUploads;

		[ThreadStatic]
		private static FrameProfiler.ScopeHandle _snapshotCommands;

		[ThreadStatic]
		private static FrameProfiler.ScopeHandle _depthOrder;

		[ThreadStatic]
		private static FrameProfiler.ScopeHandle _makeDrawItems;

		[ThreadStatic]
		private static FrameProfiler.ScopeHandle _persistAndGrabs;

		[ThreadStatic]
		private static FrameProfiler.ScopeHandle _finalize;

		[ThreadStatic]
		private static FrameProfiler.ScopeHandle _resolveMesh;

		[ThreadStatic]
		private static FrameProfiler.ScopeHandle _bindingResolve;

		[ThreadStatic]
		private static FrameProfiler.ScopeHandle _applyOverrides;

		[ThreadStatic]
		private static FrameProfiler.ScopeHandle _rentAndWrite;

		[ThreadStatic]
		private static bool _inMapCapture;

		/// <summary>
		/// Set once when the profiling patches are installed. It used to be a settings lookup, which
		/// walked a flag check, a multiplayer check and a banned-definition set several times per
		/// TryMake call; that cost was charged to the very stages being measured and inflated the per-command
		/// numbers. The build switch is now a compile-time one, so this only separates "probe build, patches
		/// not yet installed" from "installed".
		/// </summary>
		private static bool _enabled;

		[ThreadStatic]
		private static bool _inTryMake;

		[ThreadStatic]
		private static bool _sampleTryMake;

		[ThreadStatic]
		private static int _tryMakeCounter;

		[ThreadStatic]
		private static int _captureCounter;

		[ThreadStatic]
		private static int _tryMakeCalls;

		[ThreadStatic]
		private static int _resolveFailures;

		[ThreadStatic]
		private static int _meshGeometryNew;

		[ThreadStatic]
		private static int _bindingNew;

		[ThreadStatic]
		private static int _bindingUpdates;

		[ThreadStatic]
		private static int _overrideCommands;

		[ThreadStatic]
		private static int _propertyCount;

		[ThreadStatic]
		private static int _rentCalls;

		[ThreadStatic]
		private static int _depthOrderCommands;

		[ThreadStatic]
		private static int _transparentCommands;

		/// <summary>
		/// Depth-order invocations in the current window. This, not the capture count, is the
		/// denominator for per-frame rates: a window is sixty captures, but a frame can produce
		/// more than one capture, and the two were being confused for each other.
		/// </summary>
		[ThreadStatic]
		private static int _depthOrderFrames;

		/// <summary>
		/// <c>GlobalShaderState.Version</c> at the last counter reset. Every set of a global moves
		/// it, and the map capture sets a global texture unconditionally on every frame, so the
		/// delta per frame says whether the engine's binding cache is being invalidated once per
		/// frame by design.
		/// </summary>
		private static long _globalVersionAtReset;

		private static long _registrationVersionAtReset;

		/// <summary>
		/// Wall-clock time inside <c>DrawItemFactory.TryMake</c> itself, accumulated with a
		/// timestamp pair per call. The scopes cannot answer this: they sample one call in
		/// sixteen, and a sampled scope leaves the other fifteen calls inside <c>Unprofiled</c>,
		/// which is how a 2ms stage and a 150ns per-command benchmark can describe the same loop.
		/// Two timestamp reads per command cost about 40ns each, so the reported average is
		/// inflated by roughly that much and nothing else.
		/// </summary>
		[ThreadStatic]
		private static long _tryMakeTicks;

		[ThreadStatic]
		private static long _tryMakeStarted;

		[ThreadStatic]
		private static int _tryMakeTimed;

		/// <summary>
		/// Set while the micro-benchmark drives TryMake in a tight loop. Those calls come from a
		/// measurement, not from a frame's draw list, so counting them would corrupt the
		/// per-frame rates the counters exist to report.
		/// </summary>
		private static bool _suppress;

		public static void Suspend()
		{
			_suppress = true;
			// The sampling phase is a per-thread counter; if a benchmark starts on an "on"
			// phase, every one of its thousands of TryMake calls would open scopes.
			_sampleTryMake = false;
			// The benchmark calls TryMake in a tight loop, which goes through the fast-path
			// prefix and would add tens of thousands of hits to a window that is supposed to
			// describe real frames.
			MapDrawItemCache.Counting = false;
		}

		public static void Resume()
		{
			_suppress = false;
			MapDrawItemCache.Counting = _enabled;
		}

		/// <summary>
		/// True only while the instrumented MapRenderFeature.CaptureFrame is executing on this
		/// thread. Shared engine helpers use this to avoid labelling unrelated features.
		/// </summary>
		public static bool InMapCapture => _inMapCapture;

		public static bool ShouldInstrument => _enabled && _inMapCapture;

		/// <summary>
		/// Must be called when the profiling patches are installed. Nothing else turns instrumentation
		/// on: the patches themselves are only applied when the option is enabled.
		/// </summary>
		public static void Enable()
		{
			_enabled = true;
			MapDrawItemCache.Counting = true;
		}

		/// <summary>
		/// True only inside a sampled TryMake call. Sub-stage scopes use this to bound the
		/// number of profiler zone events per frame.
		/// </summary>
		private static bool ShouldInstrumentTryMake => ShouldInstrument && _inTryMake && _sampleTryMake;

		public static void EnterMapCapture()
		{
			_inMapCapture = true;
		}

		public static void LeaveMapCapture()
		{
			AbortAll();
			_inMapCapture = false;
			if (_enabled && ++_captureCounter % CounterLogInterval == 0)
				LogCounters();
		}

		public static void BeginFlushTextures() => Enter(ref _flushTextures, FlushTexturesLabel);

		public static void EndFlushTextures() => Leave(ref _flushTextures);

		public static void BeginDrainMeshUploads() => Enter(ref _drainMeshUploads, DrainMeshUploadsLabel);

		public static void EndDrainMeshUploads() => Leave(ref _drainMeshUploads);

		public static void BeginSnapshotCommands() => Enter(ref _snapshotCommands, SnapshotCommandsLabel);

		public static void EndSnapshotCommands() => Leave(ref _snapshotCommands);

		public static void BeginDepthOrder()
		{
			_depthOrderFrames++;
			Enter(ref _depthOrder, DepthOrderLabel);
		}

		public static void EndDepthOrder() => Leave(ref _depthOrder);

		/// <summary>
		/// Wall-clock cost of the last draw-item loop and how many commands it visited. The
		/// micro-benchmark walks the same commands through the same factory, so pairing these two
		/// numbers is the only way to tell whether an isolated measurement is representative of a
		/// real frame.
		/// </summary>
		public static long LastMakeDrawItemsTicks;

		public static int LastMakeDrawItemsCommands;

		/// <summary>
		/// Commands the depth-order stage saw on the last frame. This is the real per-frame command
		/// count: <see cref="LastMakeDrawItemsCommands"/> only counts calls that reached the original
		/// <c>TryMake</c> body, and the fast path skips that body entirely.
		/// </summary>
		public static int LastCommandCount;

		private static long _makeDrawItemsStarted;

		private static int _makeDrawItemsCallsAtStart;

		/// <summary>
		/// Marks the whole draw-item loop as "inside TryMake". The per-command entry point
		/// (<see cref="EnterTryMake"/>) only has to take the sampling decision, so it can be
		/// emitted straight into <c>TryMake</c> as a single static call instead of going through
		/// a Harmony prefix/postfix/finalizer trio, which cost more than the work being measured.
		/// </summary>
		public static void BeginMakeDrawItems()
		{
			_inTryMake = true;
			_makeDrawItemsStarted = Stopwatch.GetTimestamp();
			_makeDrawItemsCallsAtStart = _tryMakeCalls;
			Enter(ref _makeDrawItems, MakeDrawItemsLabel);
		}

		public static void EndMakeDrawItems()
		{
			Leave(ref _makeDrawItems);
			LeaveTryMake();
			LastMakeDrawItemsTicks = Stopwatch.GetTimestamp() - _makeDrawItemsStarted;
			LastMakeDrawItemsCommands = _tryMakeCalls - _makeDrawItemsCallsAtStart;
		}

		public static void BeginPersistAndGrabs() => Enter(ref _persistAndGrabs, PersistAndGrabsLabel);

		public static void EndPersistAndGrabs() => Leave(ref _persistAndGrabs);

		public static void BeginFinalize() => Enter(ref _finalize, FinalizeLabel);

		public static void EndFinalize() => Leave(ref _finalize);

		/// <summary>
		/// Per-command entry point, emitted directly into <c>DrawItemFactory.TryMake</c>. Only the
		/// counter and the sampling decision live here: the enclosing loop owns
		/// <see cref="_inTryMake"/>, so there is nothing to push or pop per call.
		/// </summary>
		public static void EnterTryMake()
		{
			if (_suppress)
				return;
			_tryMakeStarted = Stopwatch.GetTimestamp();
			if (!ShouldInstrument)
				return;
			_tryMakeCalls++;
			_tryMakeCounter++;
			_sampleTryMake = _tryMakeCounter % TryMakeSampleInterval == 0;
		}

		/// <summary>
		/// Emitted before every <c>ret</c> of <c>TryMake</c>. A call that was never entered
		/// (suppressed benchmark, or the patch is not installed) contributes nothing.
		/// </summary>
		public static void EndTryMake()
		{
			if (_suppress)
				return;
			_tryMakeTicks += Stopwatch.GetTimestamp() - _tryMakeStarted;
			_tryMakeTimed++;
		}

		/// <summary>
		/// Closes any sub-stage scope left open by an exception and leaves TryMake context.
		/// Inert handles make this safe to call when nothing was opened.
		/// </summary>
		public static void LeaveTryMake()
		{
			EndTryResolveMesh();
			EndBindingResolve();
			EndApplyOverrides();
			EndRentAndWrite();
			_inTryMake = false;
			_sampleTryMake = false;
		}

		public static void BeginTryResolveMesh()
		{
			if (ShouldInstrumentTryMake)
				Enter(ref _resolveMesh, ResolveMeshLabel);
		}

		public static void EndTryResolveMesh() => Leave(ref _resolveMesh);

		public static void BeginBindingResolve()
		{
			if (ShouldInstrumentTryMake)
				Enter(ref _bindingResolve, BindingResolveLabel);
		}

		public static void EndBindingResolve() => Leave(ref _bindingResolve);

		public static void BeginApplyOverrides()
		{
			if (ShouldInstrumentTryMake)
				Enter(ref _applyOverrides, ApplyOverridesLabel);
		}

		public static void EndApplyOverrides() => Leave(ref _applyOverrides);

		public static void BeginRentAndWrite()
		{
			if (ShouldInstrumentTryMake)
				Enter(ref _rentAndWrite, RentAndWriteLabel);
		}

		public static void EndRentAndWrite() => Leave(ref _rentAndWrite);

		public static void CountResolveFailure()
		{
			if (ShouldInstrument)
				_resolveFailures++;
		}

		public static void CountMeshGeometryNew()
		{
			if (ShouldInstrument)
				_meshGeometryNew++;
		}

		public static void CountBindingNew()
		{
			if (ShouldInstrument)
				_bindingNew++;
		}

		public static void CountBindingUpdate()
		{
			if (ShouldInstrument)
				_bindingUpdates++;
		}

		public static void CountOverrideCommand()
		{
			if (ShouldInstrument)
				_overrideCommands++;
		}

		public static void CountProperties(int count)
		{
			if (ShouldInstrument && count > 0)
				_propertyCount += count;
		}

		public static void CountPropertySpan(ReadOnlySpan<DrawProperty> properties)
		{
			CountProperties(properties.Length);
		}

		public static void CountResolveFailureIfFalse(bool result)
		{
			if (!result)
				CountResolveFailure();
		}

		public static void CountRent()
		{
			if (ShouldInstrument)
				_rentCalls++;
		}

		/// <summary>
		/// Records how many commands the depth-order stage visited and how many of them took the
		/// transparent branch, which is the size of the sort that stage performs. Entries can only be
		/// dropped from the sort when the projected depth is not finite, so the transparent count is
		/// an upper bound that is exact in practice.
		/// </summary>
		/// <remarks>
		/// The scan is O(n) but sits outside the measured scope, so it does not inflate the
		/// <c>DepthOrder</c> number; it does add real time to the instrumented frame.
		/// </remarks>
		public static void CountDepthOrderCommands(MeshDrawCommand[] commands, int count)
		{
			if (!ShouldInstrument)
				return;

			_depthOrderCommands += count;
			LastCommandCount = count;
			for (var i = 0; i < count; i++)
			{
				ref var command = ref commands[i];
				var renderQueue = command.RenderQueueOverride > 0
					? command.RenderQueueOverride
					: command.Material != null ? command.Material.RenderQueue : 0;
				if (renderQueue > TransparentQueueMax)
					_transparentCommands++;
			}
		}

		/// <summary>
		/// Closes any scope left open by an exception. A default handle is inert.
		/// </summary>
		public static void AbortAll()
		{
			Leave(ref _flushTextures);
			Leave(ref _drainMeshUploads);
			Leave(ref _snapshotCommands);
			Leave(ref _depthOrder);
			Leave(ref _makeDrawItems);
			Leave(ref _persistAndGrabs);
			Leave(ref _finalize);
			LeaveTryMake();
		}

		private static void LogCounters()
		{
			var tryMakeUs = _tryMakeTicks * 1_000_000.0 / Stopwatch.Frequency;
			var tryMakeAverage = _tryMakeTimed == 0
				? 0.0
				: tryMakeUs * 1000.0 / _tryMakeTimed;
			var sortUs = TransparentDepthTimer.Ticks * 1_000_000.0 / Stopwatch.Frequency;
			var sortAverageUs = TransparentDepthTimer.Frames == 0 ? 0.0 : sortUs / TransparentDepthTimer.Frames;
			var frames = Math.Max(1, _depthOrderFrames);
			var globalVersionDelta = GlobalShaderState.Version - _globalVersionAtReset;
			var registrationDelta = GlobalShaderState.RegistrationVersion - _registrationVersionAtReset;
			YaOptMod.Log("[MRF counters] captures=" + _captureCounter +
				" frames=" + frames +
				" cmdPerFrame=" + _depthOrderCommands / frames +
				" slowPerFrame=" + _tryMakeCalls / frames +
				" globalVerPerFrame=" + (globalVersionDelta / (double)frames).ToString("F2") +
				" globalRegDelta=" + registrationDelta +
				" tryMake=" + _tryMakeCalls +
				" resolveFail=" + _resolveFailures +
				" meshNew=" + _meshGeometryNew +
				" bindingNew=" + _bindingNew +
				" bindingUpdate=" + _bindingUpdates +
				" overrideCommands=" + _overrideCommands +
				" properties=" + _propertyCount +
				" rents=" + _rentCalls +
				" drawCmd=" + _depthOrderCommands +
				" transparent=" + _transparentCommands +
				" geomHit=" + MapDrawItemCache.GeometryHits +
				" geomMiss=" + MapDrawItemCache.GeometryMisses +
				" bindHit=" + MapDrawItemCache.BindingHits +
				" bindMiss=" + MapDrawItemCache.BindingMisses +
				" fusedHit=" + MapDrawItemCache.FusedHits +
				" fusedMiss=" + MapDrawItemCache.FusedMisses +
				" tryMakeTime=" + tryMakeUs.ToString("F0") + "us" +
				" tryMakeAvg=" + tryMakeAverage.ToString("F0") + "ns" +
				" | depth: sort=" + sortUs.ToString("F0") + "us" +
				" sortAvg=" + sortAverageUs.ToString("F0") + "us" +
				" fusedKeyMiss=" + MapDrawItemCache.FusedKeyMisses +
				" recovered=" + MapDrawItemCache.FusedRecoveredMesh +
				" staleMesh=" + MapDrawItemCache.FusedStaleMesh +
				" staleMat=" + MapDrawItemCache.FusedStaleMaterial +
				" staleReg=" + MapDrawItemCache.FusedStaleRegistration +
				" staleGlobals=" + MapDrawItemCache.FusedStaleGlobals +
				" staleShader=" + MapDrawItemCache.FusedStaleShader);
			_tryMakeCalls = 0;
			_resolveFailures = 0;
			_meshGeometryNew = 0;
			_bindingNew = 0;
			_bindingUpdates = 0;
			_overrideCommands = 0;
			_propertyCount = 0;
			_rentCalls = 0;
			_depthOrderCommands = 0;
			_transparentCommands = 0;
			_depthOrderFrames = 0;
			_tryMakeTicks = 0L;
			_tryMakeTimed = 0;
			MapDrawItemCache.GeometryHits = 0;
			MapDrawItemCache.GeometryMisses = 0;
			MapDrawItemCache.BindingHits = 0;
			MapDrawItemCache.BindingMisses = 0;
			MapDrawItemCache.FusedHits = 0;
			MapDrawItemCache.FusedMisses = 0;
			MapDrawItemCache.FusedKeyMisses = 0;
			MapDrawItemCache.FusedStaleMisses = 0;
			MapDrawItemCache.FusedStaleMesh = 0;
			MapDrawItemCache.FusedRecoveredMesh = 0;
			MapDrawItemCache.FusedStaleMaterial = 0;
			MapDrawItemCache.FusedStaleRegistration = 0;
			MapDrawItemCache.FusedStaleGlobals = 0;
			MapDrawItemCache.FusedStaleShader = 0;
			TransparentDepthTimer.Reset();
			_globalVersionAtReset = GlobalShaderState.Version;
			_registrationVersionAtReset = GlobalShaderState.RegistrationVersion;
		}

		private static void Enter(ref FrameProfiler.ScopeHandle handle, string label)
		{
			handle = FrameProfiler.Scope(label);
		}

		private static void Leave(ref FrameProfiler.ScopeHandle handle)
		{
			handle.Dispose();
			handle = default;
		}
	}
}
#endif
