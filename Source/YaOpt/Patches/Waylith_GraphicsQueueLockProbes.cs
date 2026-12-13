using System;
using System.Reflection;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using HarmonyLib;
using Waylith.Graphics;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Times the entries and the parts of the graphics queue mutex: who holds it, for how long, and how
	/// much of a blocked entry was spent waiting for it rather than working under it.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The four entries are the calls that take the mutex: <c>SubmitGraphics</c>, <c>WaitIdle</c>,
	/// <c>WaitIdleAndRun</c> and <c>SubmitGraphicsAndPresent</c>. The parts are the calls that run while
	/// it is held: the queue submit itself, the present, and the device idle wait. Subtracting the parts
	/// from an entry's total leaves the acquisition wait, which is the number that tells a blocked submit
	/// apart from a slow GPU.
	/// </para>
	/// <para>
	/// <c>WaitForFence</c> is timed as well, separately from any lock: a fence wait is the other way a
	/// capture can block, and reporting both sides is what lets a spike be attributed to one of them.
	/// </para>
	/// <para>
	/// Measurement only. Installed whether or not any optimisation is on, because a stall here is
	/// independent of them.
	/// </para>
	/// </remarks>
	/// <seealso cref="Helpers.QueueLockWatch"/>
	[HarmonyPatch]
	internal static class Waylith_GraphicsDevice_SubmitGraphics_Lock
	{
		static MethodBase TargetMethod()
		{
			return AccessTools.Method(typeof(GraphicsDevice), "SubmitGraphics", new[]
			{
				typeof(Span<VkSemaphore>), typeof(Span<VkPipelineStageFlags>),
				typeof(Span<CommandBuffer>), typeof(Span<VkSemaphore>), typeof(VkFence),
				typeof(string), typeof(string)
			});
		}

		static bool Prepare()
		{
			if (TargetMethod() != null)
				return true;
			YaOptMod.Warning("GraphicsDevice.SubmitGraphics no longer matches the expected signature; " +
				"submits are not attributed to the queue lock.");
			return false;
		}

		static void Prefix()
		{
			QueueLockWatch.LockedBegin("SubmitGraphics");
		}

		static void Postfix()
		{
			QueueLockWatch.LockedEnd("SubmitGraphics");
		}
	}

	/// <seealso cref="Waylith_GraphicsDevice_SubmitGraphics_Lock"/>
	[HarmonyPatch]
	internal static class Waylith_GraphicsDevice_WaitIdle_Lock
	{
		static MethodBase TargetMethod()
		{
			return AccessTools.Method(typeof(GraphicsDevice), "WaitIdle", Type.EmptyTypes);
		}

		static bool Prepare()
		{
			if (TargetMethod() != null)
				return true;
			YaOptMod.Warning("GraphicsDevice.WaitIdle no longer resolves; a device-idle wait is not " +
				"attributed to the queue lock.");
			return false;
		}

		static void Prefix()
		{
			QueueLockWatch.LockedBegin("WaitIdle");
		}

		static void Postfix()
		{
			QueueLockWatch.LockedEnd("WaitIdle");
		}
	}

	/// <seealso cref="Waylith_GraphicsDevice_SubmitGraphics_Lock"/>
	[HarmonyPatch]
	internal static class Waylith_GraphicsDevice_WaitIdleAndRun_Lock
	{
		static MethodBase TargetMethod()
		{
			return AccessTools.Method(typeof(GraphicsDevice), "WaitIdleAndRun", new[] { typeof(Action) });
		}

		static bool Prepare()
		{
			if (TargetMethod() != null)
				return true;
			YaOptMod.Warning("GraphicsDevice.WaitIdleAndRun no longer resolves; a device-idle wait is not " +
				"attributed to the queue lock.");
			return false;
		}

		static void Prefix()
		{
			QueueLockWatch.LockedBegin("WaitIdleAndRun");
		}

		static void Postfix()
		{
			QueueLockWatch.LockedEnd("WaitIdleAndRun");
		}
	}

	/// <summary>
	/// The frame's own submit and present. This prefix runs first, so the time it reports is the entry
	/// from before anything else attached to this method has run, including the batched portrait submit.
	/// </summary>
	/// <seealso cref="Waylith_GraphicsDevice_SubmitGraphics_Lock"/>
	[HarmonyPatch]
	internal static class Waylith_GraphicsDevice_SubmitGraphicsAndPresent_Lock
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

		static bool Prepare()
		{
			if (TargetMethod() != null)
				return true;
			YaOptMod.Warning("GraphicsDevice.SubmitGraphicsAndPresent no longer matches the expected " +
				"signature; the frame's present is not attributed to the queue lock.");
			return false;
		}

		[HarmonyPriority(Priority.First)]
		static void Prefix()
		{
			QueueLockWatch.LockedBegin("SubmitGraphicsAndPresent");
		}

		static void Postfix()
		{
			QueueLockWatch.LockedEnd("SubmitGraphicsAndPresent");
		}
	}

	/// <summary>
	/// <c>vkQueuePresentKHR</c> and the window's presentation scope, which run with the mutex held.
	/// </summary>
	/// <seealso cref="Waylith_GraphicsDevice_SubmitGraphicsAndPresent_Lock"/>
	[HarmonyPatch]
	internal static class Waylith_WindowRenderContext_PresentFrame_Segment
	{
		static MethodBase TargetMethod()
		{
			return AccessTools.Method(typeof(WindowRenderContext), "PresentFrame", Type.EmptyTypes);
		}

		static bool Prepare()
		{
			if (TargetMethod() != null)
				return true;
			YaOptMod.Warning("WindowRenderContext.PresentFrame no longer resolves; the present is not " +
				"separated from the wait for the queue lock.");
			return false;
		}

		static void Prefix()
		{
			QueueLockWatch.SegmentBegin("present");
		}

		static void Postfix()
		{
			QueueLockWatch.SegmentEnd("present");
		}
	}

	/// <summary>
	/// The queue submit itself, which runs with the mutex held and is the part that is expected to be
	/// cheap: an entry whose submit took milliseconds is not waiting on the GPU.
	/// </summary>
	/// <seealso cref="Waylith_GraphicsDevice_SubmitGraphicsAndPresent_Lock"/>
	[HarmonyPatch]
	internal static class Waylith_GpuCrashDiagnostics_Submit_Segment
	{
		static MethodBase TargetMethod()
		{
			return AccessTools.Method(typeof(GpuCrashDiagnostics), "Submit");
		}

		static bool Prepare()
		{
			if (TargetMethod() != null)
				return true;
			YaOptMod.Warning("GpuCrashDiagnostics.Submit no longer resolves; the queue submit is not " +
				"separated from the rest of the lock entry.");
			return false;
		}

		static void Prefix()
		{
			QueueLockWatch.SegmentBegin("queueSubmit");
		}

		static void Postfix()
		{
			QueueLockWatch.SegmentEnd("queueSubmit");
		}
	}

	/// <summary>
	/// <c>vkDeviceWaitIdle</c>, called with the mutex held by the two idle waits above and by the
	/// teardown path.
	/// </summary>
	/// <seealso cref="Waylith_GraphicsDevice_WaitIdle_Lock"/>
	[HarmonyPatch]
	internal static class Waylith_DeviceEx_WaitIdle_Segment
	{
		static MethodBase TargetMethod()
		{
			return AccessTools.Method(typeof(DeviceEx), "WaitIdle", Type.EmptyTypes);
		}

		static bool Prepare()
		{
			if (TargetMethod() != null)
				return true;
			YaOptMod.Warning("DeviceEx.WaitIdle no longer resolves; the device idle wait is not separated " +
				"from the wait for the queue lock.");
			return false;
		}

		static void Prefix()
		{
			QueueLockWatch.SegmentBegin("deviceIdle");
		}

		static void Postfix()
		{
			QueueLockWatch.SegmentEnd("deviceIdle");
		}
	}

	/// <summary>
	/// Every fence wait in the engine, with its caller. This is the other side of the same question:
	/// a capture that blocks here was waiting on the GPU, not on the mutex.
	/// </summary>
	/// <seealso cref="Helpers.SyncStallLog"/>
	[HarmonyPatch]
	internal static class Waylith_DeviceEx_WaitForFence_Stall
	{
		static MethodBase TargetMethod()
		{
			return AccessTools.Method(typeof(DeviceEx), "WaitForFence", new[] { typeof(VkFence), typeof(long) });
		}

		static bool Prepare()
		{
			if (TargetMethod() != null)
				return true;
			YaOptMod.Warning("DeviceEx.WaitForFence no longer matches the expected signature; fence waits " +
				"are not reported.");
			return false;
		}

		static void Prefix()
		{
			SyncStallLog.Begin();
		}

		static void Postfix()
		{
			SyncStallLog.End("WaitForFence");
		}
	}
}
