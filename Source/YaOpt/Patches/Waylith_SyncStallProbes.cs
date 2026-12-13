using System;
using System.Collections;
using System.Reflection;
using Brutal.VulkanApi;
using HarmonyLib;
using Waylith.Graphics;
using Waylith.Graphics.Meshes;
using Waylith.Rendering;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Times the engine calls that can block the main thread on the GPU or on the render thread, and logs
	/// the slow ones with their caller.
	/// </summary>
	/// <remarks>
	/// <para>
	/// These are the calls inside a feature's capture scope that can actually wait:
	/// </para>
	/// <list type="bullet">
	/// <item><c>GpuTextureService.FlushPendingTextureCommands</c> - retires submitted texture batches, and
	/// retiring one waits for its fence. It runs at the start of every mesh capture and at the start of the
	/// batched portrait flush, so it is the first thing to suspect when a capture scope spikes.</item>
	/// <item><c>MeshUploader.DrainPendingUploads</c> - the same for mesh uploads, including retiring an
	/// upload command buffer's fence. The line carries how many meshes were waiting in that uploader, because
	/// "one drain took 15 ms" means nothing without it: a burst of new geometry is CPU work in this call,
	/// while an empty queue that still takes that long was blocked on something else.</item>
	/// <item><c>MeshUploader.SubmitUploadCommandBuffer</c> - the queue submit inside that upload, so the
	/// recording and the submit can be told apart.</item>
	/// <item><c>RenderThread.TryWaitUntilIdleFromProducer</c> - a main-thread wait for the render thread to
	/// go idle, used before deferred texture disposal is retired; its timeout is a second.</item>
	/// <item><c>GraphicsDevice.SubmitGraphicsAndPresent</c> - the render thread's own submit and present,
	/// timed so a stall on that side can be told apart from a stall on this one.</item>
	/// </list>
	/// <para>
	/// Measurement only. It is installed whether or not portrait batching is on, because a stall here is
	/// independent of it.
	/// </para>
	/// </remarks>
	/// <seealso cref="Helpers.SyncStallLog"/>
	[HarmonyPatch]
	internal static class Waylith_GpuTextureService_FlushPendingTextureCommands_Stall
	{
		static MethodBase TargetMethod()
		{
			return AccessTools.Method(typeof(GpuTextureService), nameof(GpuTextureService.FlushPendingTextureCommands));
		}

		static void Prefix()
		{
			SyncStallLog.Begin();
		}

		static void Postfix()
		{
			SyncStallLog.End("FlushPendingTextureCommands");
		}
	}

	/// <seealso cref="Waylith_GpuTextureService_FlushPendingTextureCommands_Stall"/>
	[HarmonyPatch]
	internal static class Waylith_MeshUploader_DrainPendingUploads_Stall
	{
		private static FieldInfo _pendingField;

		static MethodBase TargetMethod()
		{
			return AccessTools.Method(typeof(MeshUploader), nameof(MeshUploader.DrainPendingUploads));
		}

		static void Prefix(MeshUploader __instance, out int __state)
		{
			// Counted before the timing starts: reading one field is diagnostic bookkeeping and must not
			// be charged to the call it describes.
			__state = PendingMeshCount(__instance);
			SyncStallLog.Begin();
		}

		static void Postfix(int __state)
		{
			SyncStallLog.End("DrainPendingUploads",
				__state < 0 ? string.Empty : $" ({__state} mesh(es) queued)");
		}

		/// <summary>
		/// How many meshes that uploader had queued when the drain started. The queue is private, so it is
		/// read through reflection; a field that no longer exists reports -1 and the line simply omits it.
		/// </summary>
		private static int PendingMeshCount(MeshUploader uploader)
		{
			try
			{
				if (_pendingField == null)
				{
					_pendingField = AccessTools.Field(typeof(MeshUploader), "pendingMeshes")
						?? AccessTools.Field(typeof(MeshUploader), "_pendingMeshes");
					if (_pendingField == null)
						return -1;
				}

				return _pendingField.GetValue(uploader) is ICollection queue ? queue.Count : -1;
			}
			catch
			{
				return -1;
			}
		}
	}

	/// <summary>
	/// The queue submit inside a mesh upload batch: one <c>SubmitGraphics</c> plus fence creation.
	/// </summary>
	/// <seealso cref="Waylith_MeshUploader_DrainPendingUploads_Stall"/>
	[HarmonyPatch]
	internal static class Waylith_MeshUploader_SubmitUploadCommandBuffer_Stall
	{
		static MethodBase TargetMethod()
		{
			return AccessTools.Method(typeof(MeshUploader), "SubmitUploadCommandBuffer");
		}

		static bool Prepare()
		{
			if (TargetMethod() != null)
				return true;
			YaOptMod.Warning("MeshUploader.SubmitUploadCommandBuffer no longer resolves; the submit is " +
				"not separated from the rest of the upload batch.");
			return false;
		}

		static void Prefix()
		{
			SyncStallLog.Begin();
		}

		static void Postfix()
		{
			SyncStallLog.End("SubmitUploadCommandBuffer");
		}
	}

	/// <seealso cref="Waylith_GpuTextureService_FlushPendingTextureCommands_Stall"/>
	[HarmonyPatch]
	internal static class Waylith_RenderThread_TryWaitUntilIdleFromProducer_Stall
	{
		static MethodBase TargetMethod()
		{
			return AccessTools.Method(typeof(RenderThread), "TryWaitUntilIdleFromProducer");
		}

		static void Prefix()
		{
			SyncStallLog.Begin();
		}

		static void Postfix()
		{
			SyncStallLog.End("TryWaitUntilIdleFromProducer");
		}
	}

	/// <seealso cref="Waylith_GpuTextureService_FlushPendingTextureCommands_Stall"/>
	[HarmonyPatch]
	internal static class Waylith_GraphicsDevice_SubmitGraphicsAndPresent_Stall
	{
		static MethodBase TargetMethod()
		{
			return AccessTools.Method(typeof(GraphicsDevice), "SubmitGraphicsAndPresent", new[]
			{
				typeof(Span<VkSemaphore>), typeof(Span<VkPipelineStageFlags>),
				typeof(Span<CommandBuffer>), typeof(Span<VkSemaphore>), typeof(VkFence),
				typeof(Func<VkResult>), typeof(string), typeof(string)
			});
		}

		static void Prefix()
		{
			SyncStallLog.Begin();
		}

		static void Postfix()
		{
			SyncStallLog.End("SubmitGraphicsAndPresent");
		}
	}
}
