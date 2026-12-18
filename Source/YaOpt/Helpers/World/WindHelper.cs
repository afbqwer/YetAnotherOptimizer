using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// The render-frame half of <see cref="YaOptSettings.OptWindUpdate"/>: the last value that reached
	/// the plant materials, and the gate that decides whether this frame has to write again.
	/// </summary>
	/// <remarks>
	/// <c>WindManager.plantMaterials</c> is a process-wide static list shared by every map, and the
	/// shader value is a single float, so map identity cannot make the stored value stale: whatever
	/// the materials hold is the value this gate recorded. That is why no map bookkeeping and no
	/// force-rewrite on map or save change is needed here - the value, the list identity and its
	/// length are the complete state. The length is part of it because a material appended to an
	/// unchanged list (which is how vanilla registers new plant materials) must receive the current
	/// value even when the value itself has not moved, e.g. while paused.
	///
	/// Failure never uninstalls anything. <see cref="DeferredMaterialCount"/> reports the real length
	/// once <see cref="_failed"/> is set, which makes the vanilla loop run exactly as vanilla runs it,
	/// while <see cref="UpdateFor"/> stops writing so the two paths cannot overlap. Unpatching from a
	/// render callback would need the Harmony id in here and would still leave the prefix installed
	/// for the frames before the transpiler came back out.
	/// </remarks>
	/// <seealso cref="YaOpt.Patches.MultiTargets_WindMaterialDeferral"/>
	internal static class WindHelper
	{
		/// <summary>
		/// <c>WindManager.plantSwayHead</c>, read once per render frame instead of publishing it from
		/// a tick-time postfix.
		/// </summary>
		private static AccessTools.FieldRef<WindManager, float> _swayHead;

		/// <summary>
		/// <c>WindManager.plantMaterials</c>, read every frame so a list replaced by another mod is
		/// followed rather than written to through a stale reference.
		/// </summary>
		private static AccessTools.FieldRef<List<Material>> _plantMaterials;

		private static float _appliedSway = float.NaN;

		private static List<Material> _appliedList;

		private static int _appliedCount = -1;

		private static bool _failed;

		/// <summary>
		/// Frames between two debug reports. Matches the window convention the probes use: one line
		/// every ten seconds at 60fps instead of one per frame.
		/// </summary>
		private const int ReportFrames = 600;

		private static int _reportFrames;

		/// <summary>
		/// Batches vanilla would have written: one per tick of the current map, which is exactly how
		/// often <see cref="DeferredMaterialCount"/> is called while the frame path owns the writes.
		/// </summary>
		private static long _tickBatches;

		/// <summary>
		/// Batches this helper actually wrote. Anything below <see cref="_tickBatches"/> is work the
		/// vanilla loop would have repeated inside the same frame.
		/// </summary>
		private static long _writeBatches;

		static WindHelper()
		{
			UpdateCallbackHelper.RegisterClearCacheCallback(ClearCache);
		}

		/// <summary>
		/// Binds the two vanilla fields this helper reads. Returns false when either is missing, which
		/// keeps the caller from installing either half of the patch.
		/// </summary>
		internal static bool Bind(FieldInfo swayHead, FieldInfo plantMaterials)
		{
			if (swayHead == null || plantMaterials == null)
				return false;

			_swayHead = AccessTools.FieldRefAccess<WindManager, float>(swayHead);
			_plantMaterials = AccessTools.StaticFieldRefAccess<List<Material>>(plantMaterials);
			return _swayHead != null && _plantMaterials != null;
		}

		private static void ClearCache()
		{
			_appliedSway = float.NaN;
			_appliedList = null;
			_appliedCount = -1;
			_failed = false;
			_reportFrames = 0;
			_tickBatches = 0;
			_writeBatches = 0;
		}

		/// <summary>
		/// Writes the current sway phase into every plant material, if it differs from what was written
		/// last. Called from the render frame that is about to draw <paramref name="map"/>.
		/// </summary>
		internal static void UpdateFor(Map map)
		{
			if (YaOptGlobal.IsDebug && ++_reportFrames >= ReportFrames)
			{
				_reportFrames = 0;
				Report();
			}

			if (_failed || map == null || !ReferenceEquals(map, Find.CurrentMap))
				return;

			var wind = map.windManager;
			if (wind == null)
				return;

			var sway = _swayHead(wind);
			// A NaN phase would reach every plant in the frame and leave the gate below comparing
			// unequal forever, i.e. it would restore the per-frame write cost without any sway.
			if (float.IsNaN(sway))
				return;

			var materials = _plantMaterials();
			if (materials == null)
				return;

			var count = materials.Count;
			if (sway == _appliedSway && ReferenceEquals(materials, _appliedList) && count == _appliedCount)
				return;

			try
			{
				for (var i = 0; i < count; i++)
					materials[i].SetFloat(ShaderPropertyIDs.SwayHead, sway);
			}
			catch (Exception ex)
			{
				Fail(ex);
				return;
			}

			_writeBatches++;

			// Recorded only after every write landed: a throwing loop must be retried through the
			// vanilla path, not skipped from now on by a gate that already claimed success.
			_appliedSway = sway;
			_appliedList = materials;
			_appliedCount = count;
		}

		/// <summary>
		/// Substituted for <c>List&lt;Material&gt;.get_Count</c> inside the vanilla write loop, and
		/// called once per tick for the current map.
		/// </summary>
		/// <remarks>
		/// Zero is what the loop must see while the render-frame path owns the writes. After a failure
		/// the real length is reported instead, which hands the writes back to vanilla on the next
		/// tick with vanilla's own timing and value - the only fallback that needs no patch surgery.
		/// </remarks>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		internal static int DeferredMaterialCount(List<Material> materials)
		{
			if (_failed)
				return materials == null ? 0 : materials.Count;
			_tickBatches++;
			return 0;
		}

		/// <summary>
		/// One line under <c>DebugLogging</c>: how many plant materials exist right now, how many write
		/// batches vanilla would have issued since the last save load, and how many were actually
		/// issued. The difference is what this option bought, measured rather than derived from the
		/// tps/fps ratio the design assumes. Counters are cumulative on purpose - the frame window
		/// below only decides how often the line is printed, not what it covers.
		/// </summary>
		private static void Report()
		{
			var materials = _plantMaterials == null ? null : _plantMaterials();
			var count = materials == null ? 0 : materials.Count;
			var skipped = _tickBatches - _writeBatches;
			var ratio = _tickBatches > 0 ? (100f * skipped / _tickBatches).ToString("0.#") + "%" : "n/a";
			YaOptMod.Debug(
				"Plant sway: materials=" + count + ", vanilla batches=" + _tickBatches +
				", written batches=" + _writeBatches + ", skipped=" + skipped + " (" + ratio + ")" +
				(_failed ? ", running on the vanilla path after a failure" : ""));
		}

		private static void Fail(Exception ex)
		{
			if (_failed)
				return;

			_failed = true;
			YaOptMod.Warning(
				"Plant sway frame update threw and was handed back to the vanilla per-tick write: " + ex);
		}
	}
}
