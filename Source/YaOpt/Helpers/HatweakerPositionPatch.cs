using System;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Removes AB's Head Apparel Tweaker's transpiler from <see cref="Thing.Position"/>'s setter.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>HarmonyPatchA5.TranSetPosition</c> inserts an <c>IsPositionChange</c> call after the
	/// <c>positionInt</c> store, so every pawn cell change runs <c>NeedRedrawGraphics</c>: two room
	/// lookups through <c>UsesOutdoorTemperature</c>, two thing-list scans for a bed, and on
	/// Odyssey two vacuum lookups, before it can decide to call <c>SetAllGraphicsDirty</c>. That
	/// exists to keep the mod's location-driven apparel rendering current; a player who does not
	/// use that system pays for the test on every pawn step anyway.
	/// </para>
	/// <para>
	/// The transpiler is installed unconditionally from the mod's constructor
	/// (<c>HATweakerMod</c> calls <c>HarmonyPatchA5.PatchAllByHAT</c>), so it is already in place
	/// before any static constructor or long event runs. This removal therefore happens from
	/// <see cref="Patches.Patcher"/>'s startup pass.
	/// </para>
	/// <para>
	/// Removing a transpiler means Harmony rebuilds the wrapper from the remaining patch list. If
	/// any other transpiler targets the same method the removal is refused: transpilers run over
	/// one shared instruction stream and each matches anchors emitted by the others, so dropping
	/// one can silently desynchronize the rest. Prefixes, postfixes and finalizers are unaffected
	/// by this and are deliberately left alone.
	/// </para>
	/// <para>
	/// There is no way back at runtime: re-adding a foreign transpiler would mean patching another
	/// mod's private method under our own Harmony id, which the option is not worth. The setting is
	/// therefore marked as restart-required and is applied once per launch.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptUnpatchHatweakerPositionSetter"/>
	internal static class HatweakerPositionPatch
	{
		// Harmony reports the patch's DeclaringType.FullName, which includes the namespace.
		private const string PatchTypeName = "HeadApparelTweaker.HarmonyPatchA5";

		private const string PatchMethodName = "TranSetPosition";

		internal static void TryRemove()
		{
			if (YaOptGlobal.Settings?.OptUnpatchHatweakerPositionSetter._applied != true)
				return;

			// The option only appears when the mod is active, but a saved choice outlives an
			// uninstalled mod, so the value can be on with nothing to remove.
			if (!YaOptGlobal.HasMod("AB.HATweaker"))
				return;

			var start = StartupTiming.Now();
			try
			{
				Remove();
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("HATweaker position-setter unpatch failed: " + ex);
			}
			StartupTiming.Report("HatweakerPositionPatch.TryRemove", start);
		}

		private static void Remove()
		{
			var setter = typeof(Thing)
				.GetProperty(nameof(Thing.Position), BindingFlags.Instance | BindingFlags.Public)
				?.GetSetMethod(nonPublic: true);
			if (setter == null)
			{
				YaOptMod.Warning("HATweaker position-setter unpatch: Thing.Position setter not found; left as is.");
				return;
			}

			var patches = Harmony.GetPatchInfo(setter);
			if (patches == null || patches.Transpilers.Count == 0)
			{
				// Already absent: either the mod is gone or the transpiler never installed.
				YaOptMod.Debug("HATweaker position-setter unpatch: no transpiler on Thing.Position.");
				return;
			}

			MethodInfo target = null;
			for (var i = 0; i < patches.Transpilers.Count; i++)
			{
				var method = patches.Transpilers[i].PatchMethod;
				if (method == null || method.Name != PatchMethodName)
					continue;
				if (method.DeclaringType == null || method.DeclaringType.FullName != PatchTypeName)
					continue;
				target = method;
				break;
			}

			if (target == null)
			{
				YaOptMod.Warning("HATweaker position-setter unpatch: no " + PatchTypeName + "." +
					PatchMethodName + " among " + patches.Transpilers.Count +
					" transpiler(s); left as is.");
				return;
			}

			if (patches.Transpilers.Count != 1)
			{
				YaOptMod.Warning("HATweaker position-setter unpatch: " + patches.Transpilers.Count +
					" transpilers target Thing.Position, so removing one could desynchronize the rest; left as is.");
				return;
			}

			YaOptMod.Instance.Harmony.Unpatch(setter, target);

			var after = Harmony.GetPatchInfo(setter);
			if (after != null && after.Transpilers.Count != 0)
			{
				YaOptMod.Warning("HATweaker position-setter unpatch: transpiler still present after removal.");
				return;
			}

			YaOptMod.Debug("HATweaker position-setter unpatch: removed " + PatchTypeName + "." +
				PatchMethodName + " from Thing.Position.");
		}
	}
}
