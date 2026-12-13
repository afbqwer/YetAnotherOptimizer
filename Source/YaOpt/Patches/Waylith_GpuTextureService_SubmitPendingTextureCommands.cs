using System;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using Waylith.Rendering;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>
	/// Times the texture flush that the engine runs before every submit, so a slow submit can be told apart
	/// from time spent waiting for the graphics queue.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>GpuTextureService</c> installs <c>SubmitPendingTextureCommands</c> as
	/// <c>GraphicsDevice.BeforeSubmit</c>, so every <c>SubmitGraphics</c> - ours included - first closes and
	/// submits whatever texture batch is pending, under the service's own lock. That work happens inside the
	/// submit bracket of the caller, and if it is the expensive part then a submit that reads as slow is not
	/// waiting for the queue at all.
	/// </para>
	/// <para>
	/// This is measurement only: the prefix and postfix do nothing but timestamp, and the number lands in
	/// the batcher's flush line as <c>texture batch</c>. It is installed only while
	/// <see cref="YaOptSettings.OptPortraitBakeBatching"/> is enabled, and disappears if the member does.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptPortraitBakeBatching"/>
	/// <seealso cref="Helpers.PortraitBakeBatcher"/>
	[HarmonyPatch]
	internal static class Waylith_GpuTextureService_SubmitPendingTextureCommands
	{
		[ThreadStatic]
		private static long _started;

		static MethodBase TargetMethod()
		{
			return AccessTools.Method(typeof(GpuTextureService), "SubmitPendingTextureCommands");
		}

		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptPortraitBakeBatching.Enabled
				&& AccessTools.Method(typeof(GpuTextureService), "SubmitPendingTextureCommands") != null;
		}

		static void Prefix()
		{
			_started = Stopwatch.GetTimestamp();
		}

		static void Postfix()
		{
			var started = _started;
			_started = 0L;
			if (started == 0L)
				return;

			var elapsed = Stopwatch.GetTimestamp() - started;
			if (elapsed > Stopwatch.Frequency / 1000)
				PortraitBakeBatcher.NoteTextureFlush(elapsed);
		}
	}
}
