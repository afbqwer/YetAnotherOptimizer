using HarmonyLib;
using RimWorld;
using System.Runtime.CompilerServices;
using UnityEngine;
using YaOpt.Helpers;

namespace YaOpt.Patches
{
	/// <summary>Limits non-critical alerts to one recalculation every 60 frames.</summary>
	/// <remarks>
	/// Critical alerts are exempt: <see cref="AlertThrottleHelper"/> keeps them on the vanilla cadence
	/// on purpose, and throttling them here would delay a critical warning by up to a second while the
	/// cost-based scheduler is already covering the main scan. The throttle is also skipped entirely
	/// when that scheduler is on, so the two windows cannot override each other.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptAlertGlobalThrottle"/>
	/// <seealso cref="AlertThrottleHelper"/>
	[HarmonyPatch(typeof(Alert), nameof(Alert.Recalculate))]
	internal static class RimWorld_Alert_Recalculate
	{
		private const int MinimumIntervalFrames = 60;

		private static readonly ConditionalWeakTable<Alert, RecalculationState> States =
			new ConditionalWeakTable<Alert, RecalculationState>();

		static bool Prepare()
		{
			return YaOptGlobal.Settings?.OptAlertGlobalThrottle.Enabled == true;
		}

		static bool Prefix(Alert __instance, ref RecalculationState __state)
		{
			__state = null;
			if (!YaOptGlobal.IsInMainThread)
				return true;

			// Critical alerts keep the vanilla cadence, and the cost-based scheduler in
			// AlertsReadoutUpdate already owns the main scan when it is enabled.
			if (__instance.Priority == AlertPriority.Critical ||
				YaOptGlobal.Settings?.OptAlertThrottle._applied == true)
				return true;

			var state = States.GetOrCreateValue(__instance);
			if (Time.frameCount - state.LastFrame < MinimumIntervalFrames)
				return false;

			__state = state;
			return true;
		}

		static void Postfix(RecalculationState __state)
		{
			if (__state != null)
				__state.LastFrame = Time.frameCount;
		}

		private sealed class RecalculationState
		{
			public int LastFrame = -MinimumIntervalFrames;
		}
	}
}
