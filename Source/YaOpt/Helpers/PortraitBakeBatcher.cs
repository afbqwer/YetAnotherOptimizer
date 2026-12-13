using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using RimWorldWaylith.Rendering;
using UnityStubs.Rendering;
using Waylith.Graphics;
using Waylith.Rendering;
using Color = UnityEngine.Color;
using Rect = UnityEngine.Rect;
using RenderTexture = UnityEngine.RenderTexture;
using Shader = UnityEngine.Shader;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Collects the portrait bake requests raised during one frame and records them into a single
	/// command buffer that is submitted once, without anything waiting for it.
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
	/// The queue is drained at the end of the UI build (<c>ImGuiHost.EndFrame</c>), the last point in a
	/// frame where a portrait request can still be raised while the frame's own command buffer - recorded
	/// afterwards on the render thread - samples the finished texture. ImGui binds an external render
	/// texture by image view instead of copying it, so a bake that lands between the UI build and that
	/// record is still sampled after it has completed. The submit itself is left to the render thread,
	/// which sends it just before the frame's own submit: the graphics queue mutex is held across the
	/// present call, so a submit raised from the main thread waits out the rest of a frame for it. Queue
	/// order is unchanged, and a request raised after the drain waits for the next frame's drain. Nothing
	/// is ever left stranded: a queue that outgrows its cap is baked inline, a slot the render thread has
	/// not collected yet is sent by the main thread instead, and a request the batch cannot take - no
	/// baker, a disposed baker, a failed resolve - is handed back to the vanilla immediate path.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptPortraitBakeBatching"/>
	/// <seealso cref="Patches.RimWorldWaylith_CameraTextureBaker_Render"/>
	/// <seealso cref="Patches.RimWorldWaylith_ImGuiHost_EndFrame"/>
	internal static class PortraitBakeBatcher
	{
		// Hard stop for a queue that is never drained: a frame window that never closes must not be
		// able to hold unbounded rented draw items.
		private const int MaxQueued = 64;

		private sealed class PendingBake
		{
			public RenderTexture Target;

			public List<FinalDrawItem> Items;

			public CameraView View;

			public Rect Rect;

			public Color ClearColor;

			public bool Clear;
		}

		private static readonly List<PendingBake> _pending = new List<PendingBake>(32);

		private static readonly List<PendingBake> _flushing = new List<PendingBake>(64);

		private static volatile bool _failed;

		private static CameraTextureBaker _lastBaker;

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

		/// <summary>
		/// Queues a bake, or answers false when the caller must run the vanilla immediate render.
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

			// A queue that reached the cap means no flush point ran; bake it now rather than grow.
			if (_pending.Count >= MaxQueued)
				Flush(baker);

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

			// Nothing resolved: hand the request back so vanilla runs its own empty pass, which still
			// clears the target, exactly as it would have without this patch.
			if (items.Count == 0)
				return false;

			_pending.Add(new PendingBake
			{
				Target = target,
				Items = items,
				View = view,
				Rect = viewportRect,
				ClearColor = clearColor.GetValueOrDefault(),
				Clear = clearColor.HasValue
			});
			_lastBaker = baker;
			return true;
		}

		/// <summary>
		/// Records everything queued so far into one command buffer and submits it, without waiting for
		/// the GPU; the wait happens at the start of the next flush.
		/// </summary>
		public static void Flush(CameraTextureBaker baker)
		{
			if (_pending.Count == 0)
				return;

			// The queue belongs to the baker that produced the draw items, not to whichever instance
			// the renderer exposes now, so prefer that one when the caller has none.
			baker = baker ?? _lastBaker;

			_flushing.AddRange(_pending);
			_pending.Clear();

			try
			{
				// Unreachable while the queue is populated - only a bake that came from a baker lands
				// here - but if it ever happens the render textures are not ours to write any more and
				// dropping the batch leaves them at their previous, still valid, content.
				if (baker == null)
					return;

				lock (baker._sync)
				{
					// A disposed baker has released its targets: the render textures went with them, so
					// there is nothing left to bake into. Dropping here is a shutdown, not a stale frame.
					if (baker._disposed)
						return;

					Record(baker, _flushing);
				}
			}
			catch (Exception exception)
			{
				_failed = true;
				YaOptMod.Warning("Portrait bake batching failed and will stay off: " + exception);
			}
			finally
			{
				for (var i = 0; i < _flushing.Count; i++)
				{
					var items = _flushing[i].Items;
					for (var j = 0; j < items.Count; j++)
					{
						FinalDrawItem.Return(items[j]);
					}
				}
				_flushing.Clear();
			}
		}

		private static unsafe void Record(CameraTextureBaker baker, List<PendingBake> bakes)
		{
			var started = Stopwatch.GetTimestamp();
			GpuTextureService.FlushPendingTextureCommands();
			baker._graphicsDevice.MeshUploads.DrainPendingUploads();
			var drained = Stopwatch.GetTimestamp();

			var commandBuffer = AcquireCommandBuffer(baker);
			var acquired = Stopwatch.GetTimestamp();
			var device = baker._device;
			var viewContext = baker._renderContext;
			var frameResources = viewContext.FrameResources;
			var frameIndex = viewContext.FrameIndex;
			var resources = (uint)frameIndex < (uint)frameResources.Length
				? frameResources[frameIndex]
				: frameResources[0];

			var begun = false;
			var passOpen = false;

			// Reused for every pass: BeginRenderPass consumes the pointer synchronously, so the same
			// stack slot can carry each bake's clear values.
			var clearValues = stackalloc VkClearValue[2];
			try
			{
				commandBuffer.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);
				begun = true;

				// One BeginFrame for the whole flush, the way the engine's own multi-target recorder
				// drives the batch renderer: it resets the encoder's per-submission frame state, which
				// carries the transient uniform ring and its descriptor pool, so a call per pass would
				// discard what the passes before it recorded. The number it takes is the retirement
				// horizon of the uploaded material ranges; the vanilla baker bumps it per bake because
				// each bake waits before the next one, but here the single submit has not been made yet,
				// so the whole flush shares one number and the baker's counter advances per flush.
				var viewFrame = new FrameContext(viewContext, resources, commandBuffer);
				baker._renderer.BeginFrame(in viewFrame, ++baker._frameNumber);

				for (var i = 0; i < bakes.Count; i++)
				{
					var bake = bakes[i];
					var target = baker.GetOrCreateTarget(bake.Target);
					if (target == null)
						continue;

					var area = ResolveArea(bake.Rect, target.Width, target.Height);
					if (area.Extent.Width == 0 || area.Extent.Height == 0)
						continue;

					// The baker itself wraps the real context in an OffscreenRenderContext, which only
					// overrides the render pass, the extent and the two formats; the nine-argument
					// FrameContext constructor applies the same overrides, so the batch renderer sees
					// the identical frame state as the single-bake path.
					var frameContext = new FrameContext(
						viewContext,
						resources,
						commandBuffer,
						target.RenderPass,
						resources.Framebuffer,
						new VkExtent2D
						{
							Width = target.Width,
							Height = target.Height
						},
						VkSampleCountFlags._1Bit,
						VkFormat.R8G8B8A8UNorm,
						VkFormat.D32SFloatS8UInt);

					clearValues[0] = new VkClearValue
					{
						Color = new VkClearColorValue
						{
							Float32 = new Brutal.Numerics.float4(bake.ClearColor.r, bake.ClearColor.g,
								bake.ClearColor.b, bake.ClearColor.a)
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

					commandBuffer.BeginRenderPass(new VkRenderPassBeginInfo
					{
						RenderPass = bake.Clear ? target.ClearRenderPass : target.RenderPass,
						Framebuffer = target.Framebuffer,
						RenderArea = area,
						ClearValueCount = 2,
						ClearValues = clearValues
					}, VkSubpassContents.Inline);
					passOpen = true;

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

					baker._renderer.RecordBatch(in frameContext, bake.Items, bake.View, null);

					commandBuffer.EndRenderPass();
					passOpen = false;
				}
			}
			finally
			{
				if (passOpen)
					commandBuffer.EndRenderPass();

				// A begin that threw never opened anything: ending it anyway would be a command buffer
				// state error on top of the original failure.
				if (begun)
					commandBuffer.End();
			}

			var recorded = Stopwatch.GetTimestamp();

			// Published, not submitted. The submit belongs to the render thread, where the queue mutex is
			// free; taking it here would wait out the render thread's present, which holds the same mutex
			// across vkQueuePresentKHR - a whole frame of waiting, inside the UI build.
			PublishSlot();
			var ended = Stopwatch.GetTimestamp();
			LogBatch(started, drained, acquired, recorded, ended, bakes.Count);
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
		/// Only the paths that destroy GPU objects the submission may reference need this - a released
		/// target, whose framebuffer and depth buffer are freed on the spot, and a readback that wants the
		/// finished bake rather than queue ordering. A recording entry point such as a camera capture or
		/// an offscreen GUI bake does not: it resets the encoder state of <c>SubmissionFrameIndex</c>, and
		/// our submission used the slot of the frame before, which the engine keeps separate for at least
		/// two frames in flight.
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

			baker._device.WaitForFence(fence, -1);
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
					device.ResetFences(new ReadOnlySpan<VkFence>(in fence));
					var submitted = buffer;
					baker._graphicsDevice.SubmitGraphics(default, default,
						new Span<CommandBuffer>(ref submitted), default, fence, "YaOpt",
						"PortraitBakeBatcher.SubmitPending");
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
		/// Waits for everything in flight, then destroys the fences and frees the command buffers, so the
		/// baker can destroy the pool they came from. Called before <c>CameraTextureBaker.Dispose</c>.
		/// </summary>
		/// <remarks>
		/// The device idle that <c>Dispose</c> performs right after this covers the GPU anyway; this is
		/// what makes the handles we allocated ours to hand back rather than the pool's to sweep up.
		/// </remarks>
		public static void Release()
		{
			CameraTextureBaker baker;
			lock (_flightSync)
			{
				baker = _bufferOwner;
				if (baker == null)
					return;

				for (var i = 0; i < _fences.Length; i++)
				{
					// Only a slot that actually reached the queue is waited for; a published one never
					// signals and is simply dropped with its command buffer.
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
