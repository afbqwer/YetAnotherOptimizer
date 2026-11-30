using System;
using Waylith.Profiling;
using Waylith.Rendering;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Frame-profiler scopes and diagnostic counters for <c>MapRenderFeature.CaptureFrame()</c>.
	/// </summary>
	/// <remarks>
	/// Diagnostic-only instrumentation, gated by a hidden setting. All state is thread-static:
	/// engine helpers are shared with other render features and with the render thread, so a
	/// scope is only opened while a map capture is in progress on the current thread.
	/// A default ScopeHandle is a no-op on Dispose, so End/Abort calls are safe even when the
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

		/// <summary>
		/// True only while the instrumented MapRenderFeature.CaptureFrame is executing on this
		/// thread. Shared engine helpers use this to avoid labelling unrelated features.
		/// </summary>
		public static bool InMapCapture => _inMapCapture;

		public static bool ShouldInstrument => YaOptGlobal.Settings.OptMapRenderProfiling.Enabled && _inMapCapture;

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
			if (YaOptGlobal.Settings.OptMapRenderProfiling.Enabled && ++_captureCounter % CounterLogInterval == 0)
				LogCounters();
		}

		public static void BeginFlushTextures() => Enter(ref _flushTextures, FlushTexturesLabel);

		public static void EndFlushTextures() => Leave(ref _flushTextures);

		public static void BeginDrainMeshUploads() => Enter(ref _drainMeshUploads, DrainMeshUploadsLabel);

		public static void EndDrainMeshUploads() => Leave(ref _drainMeshUploads);

		public static void BeginSnapshotCommands() => Enter(ref _snapshotCommands, SnapshotCommandsLabel);

		public static void EndSnapshotCommands() => Leave(ref _snapshotCommands);

		public static void BeginDepthOrder() => Enter(ref _depthOrder, DepthOrderLabel);

		public static void EndDepthOrder() => Leave(ref _depthOrder);

		public static void BeginMakeDrawItems() => Enter(ref _makeDrawItems, MakeDrawItemsLabel);

		public static void EndMakeDrawItems() => Leave(ref _makeDrawItems);

		public static void BeginPersistAndGrabs() => Enter(ref _persistAndGrabs, PersistAndGrabsLabel);

		public static void EndPersistAndGrabs() => Leave(ref _persistAndGrabs);

		public static void BeginFinalize() => Enter(ref _finalize, FinalizeLabel);

		public static void EndFinalize() => Leave(ref _finalize);

		public static void EnterTryMake()
		{
			if (!ShouldInstrument)
				return;
			_tryMakeCalls++;
			_tryMakeCounter++;
			_sampleTryMake = _tryMakeCounter % TryMakeSampleInterval == 0;
			_inTryMake = true;
		}

		public static void LeaveTryMake()
		{
			if (!_inTryMake)
				return;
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
			YaOptMod.Log("[MRF counters] captures=" + _captureCounter +
				" tryMake=" + _tryMakeCalls +
				" resolveFail=" + _resolveFailures +
				" meshNew=" + _meshGeometryNew +
				" bindingNew=" + _bindingNew +
				" bindingUpdate=" + _bindingUpdates +
				" overrideCommands=" + _overrideCommands +
				" properties=" + _propertyCount +
				" rents=" + _rentCalls);
			_tryMakeCalls = 0;
			_resolveFailures = 0;
			_meshGeometryNew = 0;
			_bindingNew = 0;
			_bindingUpdates = 0;
			_overrideCommands = 0;
			_propertyCount = 0;
			_rentCalls = 0;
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
