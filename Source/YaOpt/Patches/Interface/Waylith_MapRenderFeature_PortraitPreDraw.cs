using System;
using HarmonyLib;

namespace YaOpt.Patches
{
	/// <summary>
	/// Schedules the colonist-bar portrait pre-draw batch at the start of <c>MapRenderFeature.CaptureFrame</c>
	/// and waits for it before the UI build reads the portraits.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>CaptureFrame</c> runs on the main thread after the game update and before the UI feature that
	/// builds the colonist bar and calls <c>PortraitsCache.Get</c>. The prefix collects and schedules the
	/// eligible portraits; the postfix and the finalizer wait for the worker batch, so the preparation
	/// overlaps with the rest of the map capture instead of blocking the UI build. The finalizer keeps the
	/// original exception and only settles the job on the error path.
	/// </para>
	/// <para>
	/// The Waylith feature type is resolved by name at install time; the other prefixes, postfixes and
	/// transpilers already on <c>CaptureFrame</c> are left untouched and are not unpatchable.
	/// </para>
	/// </remarks>
	[ManualPatch]
	internal static class Waylith_MapRenderFeature_PortraitPreDraw
	{
		static void Patch(Harmony harmony)
		{
			var settings = YaOptGlobal.Settings;
			if (settings == null || !settings.OptPortraitPreDrawBatching.Enabled)
				return;

			if (!PortraitPreDrawBatcher.EnsureBound())
			{
				// EnsureBound already recorded the shared binding failure; this site does not need to
				// duplicate it.
				return;
			}

			var featureType = AccessTools.TypeByName("RimWorldWaylith.Rendering.MapRenderFeature");
			var capture = featureType == null ? null : AccessTools.Method(featureType, "CaptureFrame");
			if (capture == null)
			{
				YaOptMod.Warning("OptPortraitPreDrawBatching: MapRenderFeature.CaptureFrame could not be resolved; CaptureFrame left vanilla.");
				PortraitPreDrawBatcher.ReportCaptureFrameSkipped();
				YaOptGlobal.InvalidateMarkers();
				return;
			}

			try
			{
				harmony.Patch(capture,
					prefix: new HarmonyMethod(typeof(Waylith_MapRenderFeature_PortraitPreDraw), nameof(CapturePrefix)),
					postfix: new HarmonyMethod(typeof(Waylith_MapRenderFeature_PortraitPreDraw), nameof(CapturePostfix)),
					finalizer: new HarmonyMethod(typeof(Waylith_MapRenderFeature_PortraitPreDraw), nameof(CaptureFinalizer)));
				PortraitPreDrawBatcher.ClearCaptureFrameSkipped();
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("OptPortraitPreDrawBatching: could not patch MapRenderFeature.CaptureFrame: " + ex.Message);
				PortraitPreDrawBatcher.ReportCaptureFrameSkipped();
				YaOptGlobal.InvalidateMarkers();
			}
		}

		private static void CapturePrefix()
		{
			PortraitPreDrawBatcher.BeginFrameAndCollect();
		}

		private static void CapturePostfix()
		{
			PortraitPreDrawBatcher.Complete();
		}

		private static Exception CaptureFinalizer(Exception __exception)
		{
			PortraitPreDrawBatcher.Complete();
			return __exception;
		}
	}
}
