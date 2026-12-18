using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Brutal.Memory;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using HarmonyLib;
using RimWorldWaylith.Rendering;
using UnityStubs.Rendering;
using Verse;
using Waylith.Graphics;
using Waylith.Rendering;
using Color = UnityEngine.Color;
using Rect = UnityEngine.Rect;
using RenderTexture = UnityEngine.RenderTexture;
using Shader = UnityEngine.Shader;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Records each portrait bake into one per-frame command buffer at the bake's own call site, and
	/// submits that buffer once at the end of the frame, without anything waiting for it.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>CameraTextureBaker.Render</c> records one render pass per request into its own one-shot
	/// command buffer, submits it, and then blocks the calling thread on a fence. That wait is the
	/// expensive part, not the handful of draws: it costs a full submit/fence round trip per portrait,
	/// on the main thread, inside the UI build. A colony that re-renders every portrait each frame
	/// therefore pays that round trip once per pawn per frame.
	/// </para>
	/// <para>
	/// Here the same work is recorded into one command buffer: one begin, one render pass per target,
	/// one end, one submit for the whole frame - and no wait for it. The submission goes into a
	/// two-slot ring, so the wait before a slot is reused lands on a submission the GPU has had two
	/// frames to finish instead of one; waiting for the slot just retired would keep the CPU a frame
	/// behind the GPU on every frame that dirties portraits, which is a stall inside the UI build even
	/// though nothing blocks in the submit itself. Draw commands are resolved into
	/// <see cref="FinalDrawItem"/>s at queue time, because the material/property arena the commands
	/// point into is only valid inside the capture window they were recorded in; the pass indices and
	/// area come from the same target bookkeeping the baker uses, so a reused or resized render texture
	/// re-creates its framebuffer exactly as before.
	/// </para>
	/// <para>
	/// The recording itself happens where the vanilla body does it, not at the end of the frame: inside the
	/// bake's own call, on the main thread, under the baker's lock. The first bake of a frame begins the
	/// command buffer and the encoder's frame; every bake after it records its render pass into the same
	/// buffer, clearing the per-frame caches first; the end of the UI build (<c>ImGuiHost.EndFrame</c>)
	/// closes it and publishes it, and the render thread sends it just before the frame's own submit, where
	/// the graphics queue mutex is free. Recording every bake at the drain instead reads a draw's material
	/// data later than the bake that produced it, which is observable: a layer whose material the game
	/// rewrites later in the same frame comes out in that later state. Only the submit is deferred.
	/// </para>
	/// <para>
	/// What is given up against vanilla is the per-bake fence wait - <c>WaitForFence(_fence, -1)</c> after
	/// every bake's submit - and nothing else. ImGui binds an external render texture by image view instead
	/// of copying it, so a bake that lands before the frame's own record is still sampled after it has
	/// completed. Queue order is unchanged, and a request raised after the drain waits for the next frame's
	/// drain. Nothing is ever left stranded: a slot the render thread has not collected yet is sent by the
	/// main thread instead, the entry points that destroy a target first submit what is still pending and
	/// then wait, and a request the batch cannot take - no baker, a disposed baker, a worker thread, a
	/// failed resolve or a failed record - is handed back to the vanilla immediate path.
	/// </para>
	/// <para>
	/// Re-audit this on every engine update. The batcher is a structural replica of a method the game
	/// rewrites between versions, not a call into it: it re-does the baker's target lookup, its pass
	/// indices, its clear handling and its submit. It owns a separate <see cref="MeshBatchRenderer"/>
	/// so vanilla entry points cannot reset the encoder frame state its pending command buffer points
	/// into, and its frame-state slot and retirement counter follow its own two-slot ring rather than
	/// the baker's <c>SubmissionFrameIndex</c> and <c>_frameNumber</c>. Read
	/// <c>CameraTextureBaker.Render</c>, <c>RecordAndSubmit</c>, <c>DestroyTarget</c> and the encoder
	/// frame-state in <c>VulkanMeshDrawEncoder</c> before trusting the two-slot ring again. Target
	/// destruction is guarded by the prefix on <c>DestroyTarget</c>.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptPortraitBakeBatching"/>
	/// <seealso cref="Patches.RimWorldWaylith_CameraTextureBaker_Render"/>
	/// <seealso cref="Patches.RimWorldWaylith_ImGuiHost_EndFrame"/>
	internal static class PortraitBakeBatcher
	{
		/// <summary>
		/// A view of the real render context whose encoder frame slot is fixed to the batcher's command
		/// buffer slot, and whose frame count is fixed to the batcher's two-slot ring.
		/// </summary>
		/// <remarks>
		/// The batcher owns a <see cref="MeshBatchRenderer"/> separate from the baker's, so no vanilla path
		/// resets the frame state the batched command buffer points into. The encoder still indexes its frame
		/// states by the context's submission index, and the live context's index is advanced by the render
		/// thread every engine frame, independently of when the batcher records. Pinning both values here makes
		/// the encoder's frame state follow the batcher's own slot: the slot is waited in
		/// <see cref="AcquireCommandBuffer"/> before it is reset in <see cref="OpenFrame"/>.
		/// </remarks>
		private sealed class SlotRenderContext : IRenderContext
		{
			private readonly IRenderContext _real;

			private readonly int _submissionFrameIndex;

			public SlotRenderContext(IRenderContext real, int submissionFrameIndex)
			{
				_real = real;
				_submissionFrameIndex = submissionFrameIndex;
			}

			public GraphicsDevice GraphicsDevice => _real.GraphicsDevice;

			public VkSampleCountFlags SampleCount => _real.SampleCount;

			public VkFormat ColorFormat => _real.ColorFormat;

			public VkFormat DepthFormat => _real.DepthFormat;

			public DeviceEx Device => _real.Device;

			public int FrameIndex => _real.FrameIndex;

			public int SubmissionFrameIndex => _submissionFrameIndex;

			public int FramesInFlight => _buffers.Length;

			public int ImageCount => _real.ImageCount;

			public FrameResources[] FrameResources => _real.FrameResources;

			public VkRenderPass GetRenderPass()
			{
				return _real.GetRenderPass();
			}

			public VkExtent2D GetExtent()
			{
				return _real.GetExtent();
			}

			public Device GetDevice()
			{
				return _real.GetDevice();
			}

			public VkCommandPool GetCommandPool()
			{
				return _real.GetCommandPool();
			}

			public void PollEvents()
			{
				throw new NotSupportedException("SlotRenderContext only feeds the encoder's frame-state selection.");
			}

			public FrameAcquireResult TryAcquireNextFrame()
			{
				throw new NotSupportedException("SlotRenderContext only feeds the encoder's frame-state selection.");
			}

			public FrameResult TrySubmitFrame()
			{
				throw new NotSupportedException("SlotRenderContext only feeds the encoder's frame-state selection.");
			}

			public FrameResult TrySubmitFrame(Span<VkSemaphore> additionalWaitSemaphores,
				Span<VkPipelineStageFlags> additionalWaitStages, Span<VkSemaphore> additionalSignalSemaphores)
			{
				throw new NotSupportedException("SlotRenderContext only feeds the encoder's frame-state selection.");
			}

			public PtrOwner<VkPipelineViewportStateCreateInfo> GetViewportState()
			{
				throw new NotSupportedException("SlotRenderContext only feeds the encoder's frame-state selection.");
			}

			public void Rebuild()
			{
				throw new NotSupportedException("SlotRenderContext only feeds the encoder's frame-state selection.");
			}

			public void Dispose()
			{
			}
		}

		private static volatile bool _failed;

		// The frame's open command buffer. A bake records its pass into it at its own call site - the point
		// in the frame the vanilla body records at, so what a draw resolves out of its material is the state
		// that belongs to this bake rather than whatever the end of the frame leaves behind - and the UI
		// build's end closes it and hands it to the render thread. Only the main thread touches these; a
		// worker-raised bake keeps the vanilla path.
		private static bool _recording;

		private static bool _passOpen;

		private static int _recordingBakes;

		private static CameraTextureBaker _recordingBaker;

		private static CommandBuffer _recordingBuffer;

		// The engine's frame index at the moment the buffer above was opened. A bake that arrives with a
		// different index means the frame that opened the buffer never reached ImGuiHost.EndFrame, which is
		// the only point that closes it; that is handled by closing it there instead of leaving it open.
		// -1 until the first frame opens.
		private static int _recordingFrame = -1;

		private static long _frameStarted;

		private static long _frameDrained;

		private static long _frameAcquired;

		// Per-bake frame-state isolation. A vanilla bake begins its own frame, and the engine's BeginFrame
		// clears three caches that the draw path fills - the per-frame material descriptor sets, the
		// texture image-info map and its two fallback slots - so every vanilla bake started from empty ones.
		// A flush begins once, so without this a later bake renders with a descriptor set or an image view
		// an earlier bake had cached, which is how an override-material layer ends up painted from another
		// graphic's texture.
		//
		// These members live in the Waylith assembly, which is publicized for this project, so they are read
		// and written directly: a renamed member or a call on the wrong instance is a compile error, not a
		// run-time throw. What direct access cannot catch is a shipped engine that differs from the copy we
		// compiled against, so the install still probes the four fields and both methods once (see
		// BindFrameIsolation) and refuses the option when one is gone.
		//
		// A run-time read that comes back null only skips its own step; these three keep that to one log line
		// per member per session.
		private static bool _imageInfoSkipLogged;

		private static bool _nullInfoSkipLogged;

		private static bool _materialSetSkipLogged;

		private static string _installNote;

		private static bool _frameIsolationProbed;

		/// <summary>The engine members that the install probe could not find, or null when it found all.</summary>
		internal static string FrameIsolationMissing;

		// Two slots, one submit per flush, and the submit itself handed to the render thread. A slot is
		// only reused two frames later, which keeps the main thread from ever blocking on a bake it
		// recorded; waiting for the slot just retired would put the CPU behind the GPU by a frame.
		private const int SlotFree = 0;

		private const int SlotPending = 1;

		private const int SlotInFlight = 2;

		private static readonly CommandBuffer[] _buffers = new CommandBuffer[2];

		private static readonly VkFence[] _fences = new VkFence[2];

		private static readonly int[] _slotState = new int[2];

		private static int _slot = 1;

		// Guards the slot state above: the main thread records into a slot and marks it pending, the render
		// thread picks it up and submits it, and the readback path waits on whatever is in flight.
		private static readonly object _flightSync = new object();

		private static CameraTextureBaker _bufferOwner;

		// The batcher's own MeshBatchRenderer. Vanilla baker entry points (Render fallback, RenderItems,
		// RecordAndSubmit) keep using baker._renderer, whose encoder frame states are reset by whatever
		// SubmissionFrameIndex the render thread is on. Sharing it let those resets land on frame states a
		// pending or in-flight batched command buffer still pointed into; this instance is only begun from
		// OpenFrame, after AcquireCommandBuffer has waited the frame state's previous command buffer.
		private static MeshBatchRenderer _batchRenderer;

		private static CameraTextureBaker _batchRendererBaker;

		// Retirement horizon of the batcher's own renderer, counted in batched frames: the renderer's
		// CollectRetiredMaterialResources frees what was retired at frame N when OpenFrame passes N + 2,
		// after AcquireCommandBuffer has waited the command buffer recorded at N.
		private static int _batchFrameNumber;

		// Rate limit for the flush timing line, so a slow batch reports itself without flooding the log.
		private static long _lastLog;

		// Time the last submit spent flushing texture batches, written by the engine's submit callback.
		private static long _textureFlushTicks;

		// Time the last actual queue submit took, on whichever thread made it.
		private static long _submitTicks;

		// The queue is plain state, not synchronized: both the queueing call and the drain run on the
		// main thread. A portrait read raised from a worker keeps the vanilla immediate path instead.
		// Resolved on the first bake that arrives after startup has marked the main thread, so a type
		// that is first touched from a worker cannot capture the wrong thread and stay silent forever.
		private static int _mainThreadId;

		// Set while the vanilla bake body runs for this thread, around the queueing decision in the Render
		// prefix. A bake that could not be recorded - no draw item maker, a resolved list that came back
		// empty, a worker thread, a failed record - renders inline and drains the upload queue inside that
		// same call, so the deferred submit would land after the CB that draws its result. Per thread because
		// a worker-raised bake blocks nothing.
		[ThreadStatic]
		private static int _vanillaBakeDepth;

		/// <summary>True while this thread is inside the vanilla bake body rather than the batch.</summary>
		public static bool InVanillaBake => _vanillaBakeDepth > 0;

		public static void BeginVanillaBake()
		{
			_vanillaBakeDepth++;
		}

		public static void EndVanillaBake()
		{
			if (_vanillaBakeDepth > 0)
				_vanillaBakeDepth--;
		}

		/// <summary>
		/// Checks the engine members this batch reads by name, once, before the install decides.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The isolation below is ordinary field access against the publicized engine assembly, so anything
		/// wrong on our side is a compile error. The case this probe exists for is the other direction: the
		/// game ships an engine whose private members differ from the copy we were built against - a member
		/// moved or renamed between game updates - and the mismatch would otherwise surface as a type-load or
		/// field-access failure on the first bake. Probing the four fields and the two methods here turns that
		/// into the ordinary runtime-skip channel: the option does not install, the warning names the member.
		/// </para>
		/// <para>
		/// Nothing is cached to be invoked later: the probe answers yes or no and keeps nothing that could go
		/// stale, and every access below reads the instance out of its field at the moment of use.
		/// </para>
		/// </remarks>
		internal static bool BindFrameIsolation()
		{
			if (_frameIsolationProbed)
				return FrameIsolationMissing == null;

			_frameIsolationProbed = true;
			var type = typeof(MeshBatchRenderer);
			var missing = string.Empty;
			if (AccessTools.Field(type, "frameImageInfoCache") == null)
				missing = Append(missing, "MeshBatchRenderer.frameImageInfoCache");
			if (AccessTools.Field(type, "frameNullImageInfoCache") == null)
				missing = Append(missing, "MeshBatchRenderer.frameNullImageInfoCache");
			if (AccessTools.Field(type, "frameNullArrayImageInfoCache") == null)
				missing = Append(missing, "MeshBatchRenderer.frameNullArrayImageInfoCache");
			if (AccessTools.Field(type, "perFrameMaterialSetCache") == null)
				missing = Append(missing, "MeshBatchRenderer.perFrameMaterialSetCache");
			if (AccessTools.Method(type, "InvalidateCommandBufferBindings", Type.EmptyTypes) == null)
				missing = Append(missing, "MeshBatchRenderer.InvalidateCommandBufferBindings");
			if (AccessTools.Method(typeof(CameraTextureBaker), "DestroyTarget") == null)
				missing = Append(missing, "CameraTextureBaker.DestroyTarget");

			FrameIsolationMissing = missing.Length == 0 ? null : missing;
			return FrameIsolationMissing == null;
		}

		private static string Append(string list, string member)
		{
			return list.Length == 0 ? member : list + ", " + member;
		}

		/// <summary>
		/// Clears what a vanilla <c>BeginFrame</c> would have cleared, before one bake records its pass.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Only the caches and the bound-state flags are cleared. The encoder's frame state - its transient
		/// uniform/instance/storage/indirect rings and its descriptor pools - is deliberately left alone:
		/// resetting it would rewind rings that the passes recorded earlier in this command buffer are still
		/// pointing into, overwriting their uniforms before the submission runs. That is why the flush begins
		/// once, and why this exists instead of a <c>BeginFrame</c> per bake.
		/// </para>
		/// <para>
		/// Nothing here throws. A field that reads null skips its own step, says so once, and lets the bake
		/// proceed: a bake without that clearing is no worse than the one the engine would have recorded, and
		/// throwing here would take the whole flush down on its first frame and quietly return the session to
		/// the vanilla path.
		/// </para>
		/// </remarks>
		private static void IsolateFrameState(MeshBatchRenderer renderer)
		{
			var imageInfos = renderer.frameImageInfoCache;
			if (imageInfos != null)
				imageInfos.Clear();
			else
				MissingOnce(ref _imageInfoSkipLogged, "frameImageInfoCache");

			var nullInfos = renderer.frameNullImageInfoCache;
			if (nullInfos != null && nullInfos.Length != 0)
				Array.Clear(nullInfos, 0, nullInfos.Length);
			else
				MissingOnce(ref _nullInfoSkipLogged, "frameNullImageInfoCache");

			renderer.frameNullArrayImageInfoCache = null;

			var materialSets = renderer.perFrameMaterialSetCache;
			if (materialSets != null)
				materialSets.Clear();
			else
				MissingOnce(ref _materialSetSkipLogged, "perFrameMaterialSetCache");

			// The engine does the same on a fresh frame: no pipeline, frame set, material set or mesh binding
			// may survive into another bake's render pass.
			renderer.InvalidateCommandBufferBindings();
		}

		private static void MissingOnce(ref bool logged, string member)
		{
			if (logged)
				return;

			logged = true;
			YaOptMod.Debug("portrait bake batching: MeshBatchRenderer." + member + " read null, so that " +
				"cache is not cleared between bakes this session");
		}

		/// <summary>Drops any refusal recorded by an earlier install pass.</summary>
		internal static void ForgetInstallRefusal()
		{
			_installNote = null;
		}

		/// <summary>
		/// Records that this install pass could not attach, with the detail that says why.
		/// </summary>
		/// <remarks>
		/// The row note cannot be written here: the install pass clears every capability row's runtime-skip
		/// reason right after the installs it ran, so <see cref="ApplyInstallNote" /> writes it afterwards.
		/// </remarks>
		internal static void RefuseInstall(string detail)
		{
			YaOptMod.Warning(detail);
			_installNote = "YaOpt.Setting.Note.PortraitBakeNeedsFrameIsolation";
		}

		/// <summary>
		/// Writes the row note for a refused install. Called once after the patch pass has cleared the notes
		/// it was about to invalidate, so this one survives until the next pass.
		/// </summary>
		internal static void ApplyInstallNote()
		{
			var note = _installNote;
			if (note == null)
				return;

			var settings = YaOptGlobal.Settings;
			if (settings == null)
				return;

			var option = settings.FindOption("OptPortraitBakeBatching");
			if (option == null)
				return;

			var reason = note.Translate().ToString();
			if (option.RuntimeSkipReason != reason)
				option.RuntimeSkipReason = reason;
		}

		/// <summary>
		/// Records one bake into the frame's command buffer, or answers false when the caller must run the
		/// vanilla immediate render.
		/// </summary>
		public static bool TryQueue(CameraTextureBaker baker, RenderTexture target,
			IReadOnlyList<MeshDrawCommand> commands, CameraView view, Rect viewportRect,
			Color? clearColor)
		{
			if (_failed || baker == null || target == null || commands == null || commands.Count == 0)
				return false;
			if (_mainThreadId == 0 && YaOptGlobal.IsInMainThread)
				_mainThreadId = Environment.CurrentManagedThreadId;
			if (baker._disposed || _mainThreadId == 0 ||
				Environment.CurrentManagedThreadId != _mainThreadId)
				return false;

			var maker = MeshDrawSubmission.DrawItemMaker;
			if (maker == null)
				return false;

			var arena = MeshDrawSubmission.ActiveArena;
			var keywordKey = Shader.GlobalKeywordKey;

			var items = new List<FinalDrawItem>(commands.Count);
			var unresolved = 0;
			for (var i = 0; i < commands.Count; i++)
			{
				var item = maker.TryMake(commands[i], arena, keywordKey, i, null, 0);
				if (item != null)
					items.Add(item);
				else
					unresolved++;
			}

			if (unresolved > 0)
			{
				// A mesh the portrait render tree has just built still sits in the upload queue, and
				// TryMake rejects a mesh that has no GPU buffers yet. The vanilla path drains both
				// queues right before it resolves, so a freshly recached tree renders in full that
				// frame. Draining only after a failure keeps the steady state at nothing here, and the
				// whole list is resolved again rather than patched up, so the command order survives.
				GpuTextureService.FlushPendingTextureCommands();
				baker._graphicsDevice.MeshUploads.DrainPendingUploads();

				for (var i = 0; i < items.Count; i++)
				{
					FinalDrawItem.Return(items[i]);
				}

				items.Clear();
				for (var i = 0; i < commands.Count; i++)
				{
					var item = maker.TryMake(commands[i], arena, keywordKey, i, null, 0);
					if (item != null)
						items.Add(item);
				}
			}

			// The engine's Render now flushes pending texture commands after building the item list,
			// because TryMake's new residency pass can queue batched texture uploads for items it
			// touches. Mirror that placement for every bake of the frame, not only the one that
			// opens it: OpenFrame's flush below therefore runs for an already-empty queue in the
			// steady state and only the mesh drain can still have work there.
			GpuTextureService.FlushPendingTextureCommands();

			// Nothing resolved: hand the request back so vanilla runs its own empty pass, which still
			// clears the target, exactly as it would have without this patch.
			if (items.Count == 0)
				return false;

			try
			{
				RecordBake(baker, target, items, view, viewportRect, clearColor);
				return true;
			}
			catch (Exception exception)
			{
				// A failure inside the record leaves the open buffer in a state nothing can describe, and a
				// buffer left begun would hold its slot for the rest of the session. Close it without
				// publishing, and let every later bake take the vanilla path: the earlier bakes of this frame
				// are then simply not sent, and their targets keep their previous content.
				_failed = true;
				YaOptMod.Warning("Portrait bake batching failed and will stay off: " + exception);
				AbandonRecording();
				return false;
			}
		}

		/// <summary>
		/// Closes the frame's command buffer and publishes it for the render thread. Called at the end of the
		/// UI build, the last point in a frame where a portrait request can still be raised while the frame's
		/// own command buffer - recorded afterwards on the render thread - samples the finished texture.
		/// </summary>
		/// <remarks>
		/// The buffer that gets closed belongs to the baker that recorded into it, not to whichever instance
		/// the renderer exposes now, so the argument is only there for the drain site's symmetry.
		/// </remarks>
		public static void Flush(CameraTextureBaker baker)
		{
			CloseRecording();
		}

		/// <summary>
		/// Ends the frame's command buffer, publishes it, and logs how the frame split its time.
		/// </summary>
		private static void CloseRecording()
		{
			if (!_recording)
				return;

			var commandBuffer = _recordingBuffer;
			var bakes = _recordingBakes;
			var started = _frameStarted;
			var drained = _frameDrained;
			var acquired = _frameAcquired;
			var recorded = Stopwatch.GetTimestamp();
			var published = false;

			try
			{
				EndRecording(commandBuffer);
				published = true;
			}
			catch (Exception exception)
			{
				_failed = true;
				YaOptMod.Warning("Portrait bake batching failed and will stay off: " + exception);
			}
			finally
			{
				_recording = false;
				_passOpen = false;
				_recordingBakes = 0;
				_recordingBaker = null;
				_recordingBuffer = default;
				_recordingFrame = -1;
			}

			// Published, not submitted. The submit belongs to the render thread, where the queue mutex is
			// free; taking it here would wait out the render thread's present, which holds the same mutex
			// across vkQueuePresentKHR - a whole frame of waiting, inside the UI build.
			if (published)
				PublishSlot();

			var ended = Stopwatch.GetTimestamp();
			LogBatch(started, drained, acquired, recorded, ended, bakes);
		}

		/// <summary>
		/// Ends the open render pass, then the command buffer itself.
		/// </summary>
		private static void EndRecording(CommandBuffer commandBuffer)
		{
			if (_passOpen)
			{
				commandBuffer.EndRenderPass();
				_passOpen = false;
			}

			commandBuffer.End();
		}

		/// <summary>
		/// Drops the frame's buffer without submitting it, after a record failed part-way through.
		/// </summary>
		/// <remarks>
		/// The buffer is still closed: one that was begun has to leave the recording state, and the
		/// session-long failure flag keeps the slot it occupies from being recorded into again. Nothing is
		/// published, so it cannot reach the queue either.
		/// </remarks>
		private static void AbandonRecording()
		{
			if (!_recording)
				return;

			var commandBuffer = _recordingBuffer;
			try
			{
				EndRecording(commandBuffer);
			}
			catch (Exception)
			{
				// Best effort. An end that fails leaves a buffer the device cannot describe, which the
				// session-long failure flag already keeps from being reused.
			}

			_recording = false;
			_passOpen = false;
			_recordingBakes = 0;
			_recordingBaker = null;
			_recordingBuffer = default;
			_recordingFrame = -1;
		}

		/// <summary>
		/// Begins the frame's command buffer and the encoder's frame, once per frame.
		/// </summary>
		/// <remarks>
		/// The mesh drain here matches the one the vanilla body performs before resolving a bake; the
		/// pending-texture flush is repeated as a safety net, because every bake now flushes right after
		/// item creation. Both run once,
		/// when the frame opens, and again on the failure path in <see cref="TryQueue" />, which is the only
		/// case where a newly uploaded mesh changes what gets resolved.
		/// <para>
		/// What the setting row does not spell out, and what this buffer therefore has to: a frame is recorded
		/// bake by bake, each bake at the moment its own draw request arrives, so colors, facing and textures
		/// are the ones that request saw rather than the ones the frame ends with. The buffer is closed at
		/// ImGuiHost.EndFrame and submitted once per frame on the render thread; the frame that recorded never
		/// waits on it, and the previous frame's submit is settled here, in AcquireCommandBuffer's WaitSlot, as
		/// the next frame opens. The recording frame's own command buffer goes out later inside that same submit
		/// call (the bake submit is a Priority.Normal prefix of GraphicsDevice.SubmitGraphicsAndPresent, and the
		/// main frame's buffer is submitted after it in the same method body), and the GPU executes in submit
		/// order - so a frame samples what it wrote before it sampled, and a portrait baked in a frame is
		/// visible in that frame rather than one frame late.
		/// </para>
		/// <para>
		/// The encoder frame state belongs to the batcher's own <see cref="MeshBatchRenderer"/>, not the
		/// baker's: vanilla entry points reset the baker renderer's frame state for whatever submission index
		/// the render thread is on, which is not synchronised with this buffer's slot. The frame context
		/// passed to <c>BeginFrame</c> pins the encoder's slot to this buffer's slot through
		/// <see cref="SlotRenderContext"/>, and <see cref="AcquireCommandBuffer"/> has just waited that slot,
		/// so the frame state being reset cannot still be referenced by an in-flight submission.
		/// </para>
		/// <para>
		/// The frame number is the retirement horizon of the batcher renderer's uploaded material ranges,
		/// and advances once per batched frame. A set retired at frame number N gets retireAfterFrame N + 2
		/// because the batcher context reports <c>FramesInFlight == 2</c>, and is freed here at frame number
		/// N + 2 - after <see cref="AcquireCommandBuffer"/> has waited the slot recorded at N. Advancing it
		/// per bake as vanilla does would free last frame's retired sets at this frame's open while last
		/// frame's slot is still on the queue.
		/// </para>
		/// </remarks>
		private static void OpenFrame(CameraTextureBaker baker)
		{
			_frameStarted = Stopwatch.GetTimestamp();
			using (ProfilerBlock.Scope("PortraitBakeBatcher.DrainUploads"))
			{
				GpuTextureService.FlushPendingTextureCommands();
				baker._graphicsDevice.MeshUploads.DrainPendingUploads();
			}
			_frameDrained = Stopwatch.GetTimestamp();

			CommandBuffer commandBuffer;
			using (ProfilerBlock.Scope("PortraitBakeBatcher.AcquireCommandBuffer"))
			{
				commandBuffer = AcquireCommandBuffer(baker);
			}
			_frameAcquired = Stopwatch.GetTimestamp();

			commandBuffer.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);
			_recording = true;
			_passOpen = false;
			_recordingBakes = 0;
			_recordingBaker = baker;
			_recordingBuffer = commandBuffer;

			var viewContext = baker._renderContext;
			var frameResources = viewContext.FrameResources;
			var frameIndex = viewContext.FrameIndex;
			_recordingFrame = frameIndex;
			var resources = (uint)frameIndex < (uint)frameResources.Length
				? frameResources[frameIndex]
				: frameResources[0];

			// One BeginFrame for the whole frame. It resets the encoder's per-submission frame state - the
			// transient uniform/instance/storage/indirect rings and their descriptor pools - which every pass
			// in this buffer points into, so a BeginFrame per bake would rewind those rings and overwrite what
			// the earlier bakes recorded, before the one submit this frame makes ever runs. What each bake does
			// need from a fresh frame is the trio of caches and the bound-state flags, and those are cleared
			// per bake in RecordBake (IsolateFrameState) instead of by resetting the frame state. Do not
			// "complete" this into one BeginFrame per bake: the rings would be rewound inside a single
			// command buffer.
			var renderer = EnsureBatchRenderer(baker);
			_batchFrameNumber++;
			var slotContext = new SlotRenderContext(viewContext, _slot);
			var viewFrame = new FrameContext(slotContext, resources, commandBuffer);
			using (ProfilerBlock.Scope("PortraitBakeBatcher.BeginFrame"))
			{
				renderer.BeginFrame(in viewFrame, _batchFrameNumber);
			}
		}

		/// <summary>
		/// Returns the batcher's own renderer for this baker, creating it on first use and replacing it when
		/// the baker changes.
		/// </summary>
		/// <remarks>
		/// The caller has already waited the previous owner's submissions in <see cref="AcquireCommandBuffer"/>,
		/// so disposing the previous renderer here cannot free frame state still on the queue.
		/// </remarks>
		private static MeshBatchRenderer EnsureBatchRenderer(CameraTextureBaker baker)
		{
			if (_batchRenderer != null && ReferenceEquals(_batchRendererBaker, baker))
				return _batchRenderer;

			var previous = _batchRenderer;
			_batchRenderer = null;
			_batchRendererBaker = null;
			_batchFrameNumber = 0;
			if (previous != null)
			{
				using (ProfilerBlock.Scope("PortraitBakeBatcher.DisposeRenderer"))
				{
					previous.Dispose();
				}
			}

			using (ProfilerBlock.Scope("PortraitBakeBatcher.CreateRenderer"))
			{
				_batchRenderer = new MeshBatchRenderer(baker._graphicsDevice, baker._renderContext);
			}
			_batchRendererBaker = baker;
			return _batchRenderer;
		}

		/// <summary>
		/// Records one bake's render pass into the frame's open command buffer.
		/// </summary>
		/// <remarks>
		/// This runs inside the bake's own call, on the main thread, under the baker's lock - the place the
		/// vanilla body records at - so the pass is recorded against what the materials hold at that moment.
		/// Recording at the drain instead would read whatever the end of the frame leaves in them, and a layer
		/// the game rewrites later in the frame would come out in its later state.
		/// </remarks>
		private static unsafe void RecordBake(CameraTextureBaker baker, RenderTexture target,
			List<FinalDrawItem> items, CameraView view, Rect rect, Color? clearColor)
		{
			try
			{
				lock (baker._sync)
				{
					// A disposed baker has released its targets: the render textures went with them, so there
					// is nothing left to bake into.
					if (baker._disposed)
						return;

					var viewContext = baker._renderContext;
					var frameIndex = viewContext.FrameIndex;

					if (_recording &&
						(!ReferenceEquals(_recordingBaker, baker) || _recordingFrame != frameIndex))
					{
						// Two things end a frame's buffer early. A different baker took the frame over, so the
						// slot must be handed on with the old buffer closed. And the frame that opened this
						// buffer never reached the drain - a skipped UI build, or a path that ends the frame
						// elsewhere - so this is the first chance to notice that it is still open: closing it
						// publishes it, and the bakes land at the next present instead of accumulating across
						// frames in a buffer nothing would ever submit.
						CloseRecording();
					}

					// Look up the target before opening a frame or taking the buffer: a target that has to be
					// rebuilt calls DestroyTarget, whose patch waits for this batcher's submissions to retire
					// and, on the main thread, closes an open recording first. Starting the frame only after
					// this returns means the bake records into a buffer that was opened after the wait.
					var renderTarget = baker.GetOrCreateTarget(target);
					if (renderTarget == null)
						return;

					var area = ResolveArea(rect, renderTarget.Width, renderTarget.Height);
					if (area.Extent.Width == 0 || area.Extent.Height == 0)
						return;

					if (!_recording)
						OpenFrame(baker);

					frameIndex = _recordingFrame;
					var frameResources = viewContext.FrameResources;
					var resources = (uint)frameIndex < (uint)frameResources.Length
						? frameResources[frameIndex]
						: frameResources[0];

					var commandBuffer = _recordingBuffer;

					// The baker itself wraps the real context in an OffscreenRenderContext, which only
					// overrides the render pass, the extent and the two formats; the nine-argument
					// FrameContext constructor applies the same overrides, so the batch renderer sees
					// the identical frame state as the single-bake path.
					var frameContext = new FrameContext(
						viewContext,
						resources,
						commandBuffer,
						renderTarget.RenderPass,
						resources.Framebuffer,
						new VkExtent2D
						{
							Width = renderTarget.Width,
							Height = renderTarget.Height
						},
						VkSampleCountFlags._1Bit,
						VkFormat.R8G8B8A8UNorm,
						VkFormat.D32SFloatS8UInt);

					// Reused for every pass: BeginRenderPass consumes the pointer synchronously, so the same
					// stack slot can carry each bake's clear values.
					var clearValues = stackalloc VkClearValue[2];
					var clear = clearColor.GetValueOrDefault();
					clearValues[0] = new VkClearValue
					{
						Color = new VkClearColorValue
						{
							Float32 = new Brutal.Numerics.float4(clear.r, clear.g, clear.b, clear.a)
						}
					};
					clearValues[1] = new VkClearValue
					{
						DepthStencil = new VkClearDepthStencilValue
						{
							Depth = 0f,
							Stencil = 0
						}
					};

					// The one thing a vanilla bake got from beginning its own frame that the passes in this
					// frame cannot get the same way: empty per-frame caches and no bound-state guess left over
					// from a previous pass. Cleared here, per bake, so a later bake never records with a
					// descriptor set or an image view an earlier bake filled in.
					var renderer = EnsureBatchRenderer(baker);
					IsolateFrameState(renderer);

					commandBuffer.BeginRenderPass(new VkRenderPassBeginInfo
					{
						RenderPass = clearColor.HasValue ? renderTarget.ClearRenderPass : renderTarget.RenderPass,
						Framebuffer = renderTarget.Framebuffer,
						RenderArea = area,
						ClearValueCount = 2,
						ClearValues = clearValues
					}, VkSubpassContents.Inline);
					_passOpen = true;

					var viewport = new VkViewport
					{
						X = area.Offset.X,
						Y = area.Offset.Y,
						Width = area.Extent.Width,
						Height = area.Extent.Height,
						MinDepth = 0f,
						MaxDepth = 1f
					};
					commandBuffer.SetViewport(0, new ReadOnlySpan<VkViewport>(in viewport));
					commandBuffer.SetScissor(0, new ReadOnlySpan<VkRect2D>(in area));

					using (ProfilerBlock.Scope("PortraitBakeBatcher.RecordBatch"))
					{
						renderer.RecordBatch(in frameContext, items, view, null);
					}

					commandBuffer.EndRenderPass();
					_passOpen = false;
					_recordingBakes++;
				}
			}
			finally
			{
				ReturnItems(items);
			}
		}

		private static void ReturnItems(List<FinalDrawItem> items)
		{
			for (var i = 0; i < items.Count; i++)
			{
				FinalDrawItem.Return(items[i]);
			}
		}

		/// <summary>
		/// Submits whatever this batcher has published but not yet sent. Called on the render thread, just
		/// before the frame's own submit.
		/// </summary>
		/// <remarks>
		/// Queue order still puts the bakes before the frame's command buffer, which is what the UI samples,
		/// because this runs in the present call ahead of that submission. Nothing is lost if the render
		/// thread never gets here: a slot that is still pending when the main thread reaches it again is
		/// simply submitted on the spot.
		/// </remarks>
		public static void SubmitPending()
		{
			CameraTextureBaker baker;
			lock (_flightSync)
			{
				baker = _bufferOwner;
				if (baker == null)
					return;
			}

			for (var i = 0; i < _slotState.Length; i++)
				SubmitSlot(baker, i);
		}

		/// <summary>
		/// Waits for everything still in flight, if anything is.
		/// </summary>
		/// <remarks>
		/// Only the paths that destroy GPU objects the submission may reference need this - a released or
		/// rebuilt target, whose framebuffer and depth buffer are freed on the spot by <c>DestroyTarget</c>,
		/// and a readback that wants the finished bake rather than queue ordering. A recording entry point
		/// such as a camera capture or an offscreen GUI bake does not: it records with <c>baker._renderer</c>,
		/// whose encoder frame state is separate from the batcher's own renderer.
		/// <para>
		/// A slot that was published but not sent is settled before anything is waited for. It holds passes
		/// recorded against exactly what the caller is about to destroy, and a wait on a slot the queue has
		/// never seen would return at once while the submission it protects is still unsent - the destroy
		/// would then land on objects a buffer nobody has sent still refers to. An open frame is closed and
		/// published first for the same reason: until it is published, its buffer refers to the same objects
		/// and cannot be waited for at all. Only the recording thread can close it; a readback raised off
		/// the main thread settles just the published slots.
		/// </para>
		/// <para>
		/// What that leaves uncovered, deliberately: a readback on the render thread while the main thread has
		/// a frame open. The bake it wants is recorded but not published, so the readback sees the target's
		/// previous content. Closing the frame from there would race the main thread's recording state - the
		/// pass index, the render pass flag and the encoder's frame all belong to that thread - and the only
		/// sound alternative is a handshake that blocks the main thread in the middle of its UI build, which
		/// costs more than the one stale read it prevents. The readback path therefore waits for what was
		/// published and stops there.
		/// </para>
		/// </remarks>
		public static void WaitInFlight()
		{
			CameraTextureBaker baker;
			lock (_flightSync)
			{
				baker = _bufferOwner;
				if (baker == null)
					return;
			}

			if (Environment.CurrentManagedThreadId == _mainThreadId)
				CloseRecording();

			for (var i = 0; i < _slotState.Length; i++)
				SubmitSlot(baker, i);

			for (var i = 0; i < _slotState.Length; i++)
				WaitSlot(baker, i);
		}

		/// <summary>
		/// Waits for one slot's submission, if it has one, and returns it to free.
		/// </summary>
		private static void WaitSlot(CameraTextureBaker baker, int index)
		{
			VkFence fence;
			lock (_flightSync)
			{
				if (_slotState[index] != SlotInFlight)
					return;

				_slotState[index] = SlotFree;
				fence = _fences[index];
			}

			using (ProfilerBlock.Scope("PortraitBakeBatcher.WaitSlot"))
			{
				baker._device.WaitForFence(fence, -1);
			}
		}

		/// <summary>
		/// Sends the slot the main thread has just recorded, if it is still waiting to go.
		/// </summary>
		/// <remarks>
		/// The submit runs under the slot lock, so a release on the main thread can never destroy the fence
		/// between the reset and the call that signals it. It is a queue submission of one recorded command
		/// buffer, so the hold is short.
		/// </remarks>
		private static void SubmitSlot(CameraTextureBaker baker, int index)
		{
			lock (_flightSync)
			{
				if (_slotState[index] != SlotPending)
					return;

				var device = baker._device;
				var fence = _fences[index];
				var buffer = _buffers[index];
				var started = Stopwatch.GetTimestamp();
				try
				{
					using (ProfilerBlock.Scope("PortraitBakeBatcher.SubmitSlot"))
					{
						device.ResetFences(new ReadOnlySpan<VkFence>(in fence));
						var submitted = buffer;
						baker._graphicsDevice.SubmitGraphics(default, default,
							new Span<CommandBuffer>(ref submitted), default, fence, "YaOpt",
							"PortraitBakeBatcher.SubmitPending");
					}
				}
				catch (Exception exception)
				{
					// A fence that was reset but never submitted never signals, so the slot goes back to
					// free and nothing may wait on it. The feature stays off for the rest of the session.
					_slotState[index] = SlotFree;
					_failed = true;
					YaOptMod.Warning("Batched portrait submit failed and will stay off: " + exception);
					return;
				}

				_slotState[index] = SlotInFlight;
				Volatile.Write(ref _submitTicks, Stopwatch.GetTimestamp() - started);
			}
		}

		/// <summary>
		/// Hands the recorded slot over to the render thread.
		/// </summary>
		private static void PublishSlot()
		{
			lock (_flightSync)
			{
				_slotState[_slot] = SlotPending;
			}
		}

		/// <summary>
		/// Returns the command buffer for this flush, settling whatever that slot still owes.
		/// </summary>
		/// <remarks>
		/// Two slots is what keeps the flush out of the frame's critical path: waiting for the buffer just
		/// retired would put the CPU behind the GPU by exactly one frame, every frame. With two, the wait
		/// is on a submission the GPU has had two frames to finish. A slot the render thread has not
		/// collected yet is submitted here instead, so its command buffer is never recorded over while
		/// another thread is about to send it.
		/// </remarks>
		private static CommandBuffer AcquireCommandBuffer(CameraTextureBaker baker)
		{
			if (!ReferenceEquals(_bufferOwner, baker))
				CreateBuffers(baker);

			_slot ^= 1;
			if (Volatile.Read(ref _slotState[_slot]) == SlotPending)
				SubmitSlot(baker, _slot);

			WaitSlot(baker, _slot);
			return _buffers[_slot];
		}

		private static void CreateBuffers(CameraTextureBaker baker)
		{
			// The previous owner's submissions have to be waited for before their fences are dropped: a
			// fence that was never submitted never signals, and these waits have no timeout.
			WaitInFlight();

			lock (_flightSync)
			{
				_bufferOwner = baker;
				_slot = 1;

				for (var i = 0; i < _buffers.Length; i++)
				{
					_slotState[i] = SlotFree;
					_buffers[i] = baker._device.AllocateCommandBuffer(new VkCommandBufferAllocateInfo
					{
						CommandPool = baker._commandPool,
						Level = VkCommandBufferLevel.Primary
					});
					_fences[i] = baker._device.CreateFence(new VkFenceCreateInfo(), baker._device.VkAllocator);
				}
			}
		}

		/// <summary>
		/// Settles what is outstanding, then destroys the fences and frees the command buffers, so the baker
		/// can destroy the pool they came from. Called before <c>CameraTextureBaker.Dispose</c>.
		/// </summary>
		/// <remarks>
		/// The device idle that <c>Dispose</c> performs right after this covers the GPU anyway; this is what
		/// makes the handles we allocated ours to hand back rather than the pool's to sweep up.
		/// <para>
		/// A frame that is still recording owns one of those buffers, and a buffer cannot be freed while it
		/// is in the recording state, so it is closed first. It is abandoned rather than published: at
		/// dispose the bakes it holds are not wanted, and a published one would be sent to a queue that is
		/// about to go away. A slot that was already published is sent and waited for before it is dropped,
		/// because this also runs when the baker is replaced mid-session and dropping that frame's bakes
		/// there would leave their targets stale.
		/// </para>
		/// </remarks>
		public static void Release()
		{
			CameraTextureBaker baker;
			lock (_flightSync)
			{
				baker = _bufferOwner;
				if (baker == null)
					return;
			}

			AbandonRecording();

			MeshBatchRenderer renderer;
			lock (_flightSync)
			{
				for (var i = 0; i < _fences.Length; i++)
				{
					// A published slot is sent before it is waited for: a fence that was never submitted
					// never signals, so waiting on one would hang instead of settling anything.
					if (_slotState[i] == SlotPending)
						SubmitSlot(baker, i);

					if (_slotState[i] == SlotInFlight)
						baker._device.WaitForFence(_fences[i], -1);

					_slotState[i] = SlotFree;
					baker._device.DestroyFence(_fences[i], baker._device.VkAllocator);
					_fences[i] = default;

					var buffer = _buffers[i];
					_buffers[i] = default;
					if (!buffer.Handle.IsNull())
					{
						baker._device.FreeCommandBuffers(baker._commandPool,
							new ReadOnlySpan<CommandBuffer>(in buffer));
					}
				}

				_bufferOwner = null;
				renderer = _batchRenderer;
				_batchRenderer = null;
				_batchRendererBaker = null;
				_batchFrameNumber = 0;
			}

			// Every submission was waited for above, so disposing the batcher's own renderer cannot free
			// frame state still on the queue. It may still be dropped if the baker is replaced mid-session.
			if (renderer != null)
			{
				using (ProfilerBlock.Scope("PortraitBakeBatcher.DisposeRenderer"))
				{
					renderer.Dispose();
				}
			}
		}

		/// <summary>
		/// Logs how a flush split its time, when it took long enough to be worth a line.
		/// </summary>
		/// <remarks>
		/// The built-in profiler labels the whole capture scope as the feature, so a slow flush shows up
		/// as <c>ImGuiRenderFeature</c> with no way to see which part of it was the cost. This is the
		/// split: the upload drains, the ring slot's own fence, the recording, and the submit - which now
		/// runs on the render thread, so its number is carried over from there.
		/// </remarks>
		private static void LogBatch(long started, long drained, long acquired, long recorded, long ended,
			int count)
		{
			var submit = Elapsed(0, Volatile.Read(ref _submitTicks));

			if (Elapsed(started, ended) + submit < 4f)
				return;

			var now = Stopwatch.GetTimestamp();
			if (Elapsed(_lastLog, now) < 1000f)
				return;
			_lastLog = now;

			var textureFlush = Elapsed(0, Volatile.Read(ref _textureFlushTicks));
			Volatile.Write(ref _textureFlushTicks, 0);

			YaOptMod.Debug($"portrait batch: {count} bakes, drain {Elapsed(started, drained):F1} ms, " +
				$"queue {Elapsed(drained, acquired):F1} ms, record {Elapsed(acquired, recorded):F1} ms, " +
				$"publish {Elapsed(recorded, ended):F1} ms, submit {submit:F1} ms " +
				$"(texture batch {textureFlush:F1} ms)");
		}

		/// <summary>
		/// Records how long the submit spent flushing pending texture batches for the last log line.
		/// </summary>
		internal static void NoteTextureFlush(long ticks)
		{
			Volatile.Write(ref _textureFlushTicks, ticks);
		}

		private static float Elapsed(long from, long to)
		{
			return (float)((to - from) * 1000.0 / Stopwatch.Frequency);
		}

		private static VkRect2D ResolveArea(Rect rect, int width, int height)
		{
			var x = (int)MathF.Round(rect.x * width);
			var w = (int)MathF.Round(rect.width * width);
			var h = (int)MathF.Round(rect.height * height);
			var y = (int)MathF.Round((1f - rect.y - rect.height) * height);
			x = Math.Clamp(x, 0, width);
			y = Math.Clamp(y, 0, height);
			w = Math.Clamp(w, 0, width - x);
			h = Math.Clamp(h, 0, height - y);
			return new VkRect2D
			{
				Offset = new VkOffset2D
				{
					X = x,
					Y = y
				},
				Extent = new VkExtent2D
				{
					Width = w,
					Height = h
				}
			};
		}
	}
}