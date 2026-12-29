using RimWorld;
using System;
using System.Collections.Generic;
using System.Reflection;
using Unity.Mathematics;
using UnityEngine;
using Verse;

namespace YaOpt
{
	public class YaOptSettings : ModSettings
	{

		public OptimizationOption DebugOutput { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.DebugOutput",
			Desc = "YaOpt.Setting.Option.DebugOutput.Desc",
			Category = OptimizationCategory.Main,
			SubCategory = OptimizationSubCategory.Diagnostics,
			Flags = OptimizationFlags.IgnoreEnableAll | OptimizationFlags.IgnoreDisableAll | OptimizationFlags.NoSnapshot,
			Default = false
		};

		/// <summary>
		/// Caps how many toils a driver may advance through in one tick.
		/// </summary>
		/// <remarks>
		/// <c>JobDriver.TryActuallyStartNextToil</c> executes the next toil's initAction on the
		/// current stack frame. Instant toils keep cascading, and PatherArrival toils complete
		/// synchronously when the pawn is already at the target, so a toil graph that jumps back
		/// into such a toil recurses without bound. On CoreCLR a stack overflow cannot be caught
		/// and kills the process. Excess advances are postponed to the next tick; a driver that
		/// still cannot advance for one second has its job ended with an error instead of looping
		/// forever. Normal jobs never reach the limit.
		/// </remarks>
		/// <seealso cref="Patches.Verse_AI_JobDriver_TryActuallyStartNextToil"/>
		/// <seealso cref="YaOpt.Helpers.ToilRecursionGuard"/>
		public OptimizationOption OptToilRecursionGuard { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ToilRecursionGuard",
			Desc = "YaOpt.Setting.Option.ToilRecursionGuard.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Misc,
			SubCategory = OptimizationSubCategory.Stability,
			Flags = OptimizationFlags.IgnoreEnableAll | OptimizationFlags.IgnoreDisableAll
		};

		/// <summary>
		/// Legacy setting retained for save compatibility; its 1.6 implementation has been removed.
		/// </summary>
		public OptimizationOption OptMaterialGetColor { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.MaterialGetColor",
			Desc = "YaOpt.Setting.Option.MaterialGetColor.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics
		};

		/// <summary>
		/// Replaces the glow combine pass with a section-indexed implementation.
		/// </summary>
		/// <remarks>
		/// Vanilla re-evaluates every light for every dirty cell, so a single light-blocking wall can
		/// trigger millions of rect tests. The replacement keeps a per-section light index and a
		/// compact dirty-cell list, reducing per-cell candidates to the handful of lights that overlap
		/// the cell's 17x17 section. Accumulation order is preserved, so light colors are unchanged.
		/// </remarks>
		/// <seealso cref="Patches.Verse_GlowGrid_GlowGridUpdate_First"/>
		/// <seealso cref="Patches.Verse_GlowGrid_DirtyCell"/>
		public OptimizationOption OptGlowGridCombine { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.GlowGridCombine",
			Desc = "YaOpt.Setting.Option.GlowGridCombine.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics
		};

		/// <summary>
		/// Replaces the gas grid's fixed-size random-cell sweeps with a bitmap-driven skip.
		/// </summary>
		/// <remarks>
		/// Vanilla processes <c>area/64</c> dissipation positions and <c>area/32</c> diffusion
		/// positions every tick whether or not the map holds any gas. The replacement keeps a
		/// one-bit-per-cell occupancy bitmap in <c>cellsInRandomOrder</c> order, so the same
		/// positions are covered per tick but empty 64-cell buckets cost a single word test.
		/// </remarks>
		/// <seealso cref="Patches.Verse_GasGrid_Tick"/>
		/// <seealso cref="Patches.Verse_GasGrid_SetDirect_Densities"/>
		/// <seealso cref="Patches.Verse_GasGrid_SetDirect_Packed"/>
		public OptimizationOption OptGasGridTick { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.GasGridTick",
			Desc = "YaOpt.Setting.Option.GasGridTick.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.MapAndWorld
		};

		/// <summary>
		/// Ticks flecks in place instead of copying each struct out of the list and writing it back.
		/// </summary>
		/// <remarks>
		/// Vanilla <c>FleckSystemBase&lt;T&gt;.Tick</c> performs a full struct copy on read and another on
		/// write for every fleck every tick (about 160 B for <see cref="Verse.FleckStatic"/> and 270 B for
		/// <see cref="Verse.FleckThrown"/>). The replacement iterates the same list through a span, so the
		/// constrained <c>TimeInterval</c> call mutates the element directly. Fleck physics, lifetimes and
		/// removal order are unchanged.
		/// </remarks>
		/// <seealso cref="Patches.Verse_FleckManager_FleckManagerTick"/>
		public OptimizationOption OptFleckTickLoop { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FleckTickLoop",
			Desc = "YaOpt.Setting.Option.FleckTickLoop.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Flecks
		};

		/// <summary>
		/// Draws unrotated flecks without building a rotation quaternion.
		/// </summary>
		/// <remarks>
		/// <c>Graphic_Fleck.DrawFleck</c> always calls <c>Quaternion.AngleAxis</c> (one sin/cos pair).
		/// Static and splash flecks never rotate, and thrown flecks without a <c>rotationRate</c> stay at
		/// zero, so most draws can use the identity quaternion and produce the same matrix.
		/// </remarks>
		/// <seealso cref="Patches.Verse_Graphic_Fleck_DrawFleck"/>
		public OptimizationOption OptFleckFastDraw { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FleckFastDraw",
			Desc = "YaOpt.Setting.Option.FleckFastDraw.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Flecks
		};

		/// <summary>
		/// Builds a new fleck in place inside its system's list instead of copying it in afterwards.
		/// </summary>
		/// <remarks>
		/// Vanilla constructs each fleck as a local, runs <c>Setup</c> there and then appends a full copy
		/// of the 160-270 B struct. Growing the list first and running <c>Setup</c> on the new element
		/// removes that copy. Fleck data and ordering are unchanged.
		/// </remarks>
		/// <seealso cref="Patches.Verse_FleckManager_CreateFleck"/>
		public OptimizationOption OptFleckCreateInPlace { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FleckCreateInPlace",
			Desc = "YaOpt.Setting.Option.FleckCreateInPlace.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Flecks
		};

		/// <summary>
		/// Enables GPU instancing on fleck defs whose shader can consume per-instance data.
		/// </summary>
		/// <remarks>
		/// Vanilla instances only the defs that set <c>renderInstanced</c>, but whether that works depends
		/// on the shader declaring the <c>_InstanceTransforms</c> and <c>_Color</c> storage buffers that
		/// <c>DrawBatch.Flush</c> binds. This scans every <see cref="Verse.FleckDef"/>, keeps plain
		/// <c>Graphic_Fleck</c> graphics only (the pulse/splash graphics use a per-fleck property block and
		/// can never batch), and flips <c>renderInstanced</c> on where the material layout declares both
		/// buffers. Off by default because it changes render submission for defs vanilla left on the
		/// per-object path.
		/// </remarks>
		/// <seealso cref="Patches.Verse_FleckManager_Constructor"/>
		public OptimizationOption OptFleckAutoInstancing { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FleckAutoInstancing",
			Desc = "YaOpt.Setting.Option.FleckAutoInstancing.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.FleckAutoInstancing.Compatibility",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Flecks,
			Default = false
		};

		/// <summary>
		/// Removes the per-sound LINQ allocations and the O(n*m) cleanup pass from the one-shot manager.
		/// </summary>
		/// <remarks>
		/// <c>CanAddPlayingOneShot</c> and <c>TryAddPlayingOneShot</c> count matching samples through
		/// <c>Where(...).Count()</c> on every one-shot the game starts, and
		/// <c>SampleOneShotManagerUpdate</c> removes finished samples with
		/// <c>RemoveAll(s =&gt; cleanupList.Contains(s))</c> every frame. The replacements are direct scans
		/// and an in-place compaction with identical decisions and ordering.
		/// </remarks>
		/// <seealso cref="Patches.Verse_Sound_SampleOneShotManager_CanAddPlayingOneShot"/>
		/// <seealso cref="Patches.Verse_Sound_SampleOneShotManager_TryAddPlayingOneShot"/>
		/// <seealso cref="Patches.Verse_Sound_SampleOneShotManager_SampleOneShotManagerUpdate"/>
		public OptimizationOption OptSoundOneShotManager { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.SoundOneShotManager",
			Desc = "YaOpt.Setting.Option.SoundOneShotManager.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Audio
		};

		/// <summary>
		/// Answers <c>Sample.IsAmbient</c> once per sound def instead of once per sample per frame.
		/// </summary>
		/// <remarks>
		/// The property walks every sub-sound of the parent def and every mapping inside it, looking for
		/// an ambient-volume source, and <c>ContextVolumeMultiplier</c> asks it on every sample every
		/// frame. It is a pure function of the def, so the walk becomes one dictionary lookup. The
		/// registry is dropped whenever the game's caches are cleared.
		/// </remarks>
		/// <seealso cref="Patches.Verse_Sound_Sample_ContextVolumeMultiplier"/>
		public OptimizationOption OptSoundAmbientCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.SoundAmbientCache",
			Desc = "YaOpt.Setting.Option.SoundAmbientCache.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Audio
		};

		/// <summary>
		/// Keeps <c>Sample.Update</c> from rewriting a pitch that cannot have changed.
		/// </summary>
		/// <remarks>
		/// The pitch of a sample is <c>resolvedPitch * pitchFactor</c>, multiplied by the tick-rate
		/// multiplier only for tempo-affected sub-sounds, unless a parameter mapping targets pitch. For
		/// everything else the value written on the sample's first frame stays correct, so the per-frame
		/// native write is dropped. Volume, muting and the pause block are copied from vanilla unchanged.
		/// </remarks>
		/// <seealso cref="Patches.Verse_Sound_Sample_Update"/>
		public OptimizationOption OptSoundSampleUpdate { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.SoundSampleUpdate",
			Desc = "YaOpt.Setting.Option.SoundSampleUpdate.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Audio
		};

		/// <summary>
		/// Optimizes <see cref="ColoredText.Resolve(TaggedString)"/> and <see cref="ColoredText.StripTags(string)"/>.
		/// Replaces <see cref="string.IndexOf(string)"/> (culture-sensitive) with <see cref="string.IndexOf(string, StringComparison)"/>
		/// using <see cref="StringComparison.Ordinal"/> to avoid unnecessary overhead during text tagging.
		/// </summary>
		/// <seealso cref="Patches.MultiTargets_ColoredText"/>
		public OptimizationOption OptColoredText { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ColoredText",
			Desc = "YaOpt.Setting.Option.ColoredText.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Interface
		};

		/// <summary>
		/// Stops the portrait animation pass from re-rendering every frame while the game is paused.
		/// </summary>
		/// <remarks>
		/// The pass re-dirties portraits whose pawn reports a recent damage flash, and that report is
		/// measured in game ticks. Pausing freezes the tick counter, so a pawn hurt shortly before the
		/// pause keeps its portrait dirty on every frame, and each of those frames costs a full portrait
		/// camera render. With the interval at zero the pass is skipped while paused; a non-zero interval
		/// keeps the flash animating at that cadence instead.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_PortraitsCache_PortraitsCacheUpdate"/>
		public OptimizationOption OptPortraitPauseGuard { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PortraitPauseGuard",
			Desc = "YaOpt.Setting.Option.PortraitPauseGuard.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Interface,
			FuncPostDraw = SettingsPanel.PortraitPauseGuardPostDraw,
			FuncReset = SettingDefaults.PortraitPauseGuard.Reset,
			FuncExposeData = (settings) =>
			{
				var interval = settings.PortraitPauseRefreshMs;
				Scribe_Values.Look(ref interval, "OptPortraitPauseGuard_RefreshMs",
					SettingDefaults.PortraitPauseGuard.RefreshMs);
				settings.PortraitPauseRefreshMs = interval;
			}
		};

		/// <summary>
		/// The minimum real-time interval between portrait animation passes while paused, in milliseconds.
		/// Zero freezes them.
		/// </summary>
		public int PortraitPauseRefreshMs
		{
			get => _portraitPauseRefreshMs;
			set => _portraitPauseRefreshMs = math.clamp(value, 0, 250);
		}

		/// <summary>
		/// Collapses repeated <c>PortraitsCache.SetDirty</c> calls for one pawn inside one frame.
		/// </summary>
		/// <remarks>
		/// Each call walks every cached portrait parameter set to set a flag that is already set, so a
		/// mod that dirties a pawn from a per-frame path pays that walk per frame for no effect. The
		/// first call in a frame is untouched.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_PortraitsCache_SetDirty"/>
		public OptimizationOption OptPortraitSetDirtyDedup { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PortraitSetDirtyDedup",
			Desc = "YaOpt.Setting.Option.PortraitSetDirtyDedup.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Interface
		};

		/// <summary>
		/// Caps how often one pawn's portrait is rebuilt when the dirty flag keeps coming back.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The cost on this path is not the dirty mark - that is a handful of dictionary lookups - but the
		/// <c>RenderPortrait</c> that the next <c>PortraitsCache.Get</c> runs, which prepares a render tree and
		/// renders the pawn into a render texture. A settled colony reads every colonist's portrait sixty
		/// times a second, so an episode of repeated invalidation (a burst of wounds, a mod that dirties the
		/// pawn every frame) turns straight into one camera render per read.
		/// </para>
		/// <para>
		/// The throttle works on the read side and never drops an update: a suppressed rebuild leaves the
		/// cached entry dirty, so the next read after the window renders the current appearance. The window is
		/// therefore the worst-case staleness, not a lost repaint.
		/// </para>
		/// <para>
		/// Off by default, because <see cref="OptPortraitBakeBatching"/> is on by default: a batched bake no
		/// longer blocks the main thread on the GPU, so the window buys no frame time and only delays faces.
		/// The two are alternatives of the same problem, and the row says so.
		/// </para>
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_PortraitsCache_Get_RebuildThrottle"/>
		/// <seealso cref="Helpers.PortraitRebuildThrottle"/>
		public OptimizationOption OptPortraitRebuildThrottle { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PortraitRebuildThrottle",
			Desc = "YaOpt.Setting.Option.PortraitRebuildThrottle.Desc",
			NoteSuggestion = "YaOpt.Setting.Option.PortraitRebuildThrottle.Suggestion",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Interface,
			FuncPostDraw = SettingsPanel.PortraitRebuildThrottlePostDraw,
			FuncReset = SettingDefaults.PortraitRebuildThrottle.Reset,
			FuncExposeData = (settings) =>
			{
				var window = settings.PortraitRebuildWindowMs;
				Scribe_Values.Look(ref window, "OptPortraitRebuildThrottle_WindowMs",
					SettingDefaults.PortraitRebuildThrottle.WindowMs);
				settings.PortraitRebuildWindowMs = window;
			}
		};

		/// <summary>
		/// The minimum real-time interval between two portrait rebuilds of one pawn, in milliseconds. Zero
		/// disables the throttle.
		/// </summary>
		public int PortraitRebuildWindowMs
		{
			get => _portraitRebuildWindowMs;
			set => _portraitRebuildWindowMs = math.clamp(value, 0, 1000);
		}

		/// <summary>
		/// Bakes every portrait raised in one frame together, sharing one command buffer, one submit and
		/// one fence wait.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Each portrait bake costs a full submit-and-wait round trip on the main thread, inside the UI
		/// build where the portraits are read. A colony that re-renders its portraits every frame - a
		/// damage flash, an animated face mod - pays that round trip once per pawn per frame, which is
		/// what makes a per-frame portrait cost more than the handful of draws it contains.
		/// </para>
		/// <para>
		/// The batcher records the whole frame's bakes into one command buffer and submits them once, and
		/// nothing waits for that submission in the same frame: the wait moves to the next flush, by which
		/// time the GPU has finished. It also resolves each draw command into its final draw item
		/// immediately, so the property arena it points into is still the one the command was recorded
		/// against, and drains the pending texture and mesh uploads only when a command fails to resolve.
		/// </para>
		/// <para>
		/// The bakes are recorded before the frame's own command buffer, so a portrait read during the UI
		/// build is sampled after the bake has completed, by queue order rather than by a blocked main
		/// thread. The one observable difference is a CPU readback of a portrait render texture taken
		/// before the next flush, which sees the previous contents; nothing in vanilla reads a portrait
		/// back, and every built-in readback works on its own capture target.
		/// </para>
		/// <para>
		/// This option takes the reason <see cref="OptPortraitRebuildThrottle"/> exists away from it: a
		/// throttled rebuild is cheap because a single bake no longer blocks the main thread on the GPU, so
		/// the window only buys latency on faces and damage flashes. The settings row says so.
		/// </para>
		/// <para>
		/// GPP's bake-wait deferral (<c>bakeWaitDefer</c>) is the one foreign feature that contends with this
		/// batch. It removes the fence wait at the tail of <c>RecordAndSubmit</c> and waits again only at
		/// the next entry into six methods of the same baker - <c>Render</c>, <c>RenderItems</c>,
		/// <c>RecordIntoTarget</c>, <c>TryReadPixels</c>, <c>ReleaseTarget</c>, <c>Dispose</c> - plus its own
		/// per-frame flush. Our flush is none of those, and both paths still share the baker's targets and framebuffers:
		/// the deferred bake and the batched bakes draw into the same <c>TargetResources</c>, and a target
		/// destroyed or rebuilt while either submission is still in flight is a use-after-free of its
		/// framebuffer or depth image. Our own batcher settles its submissions before a target is released or
		/// rebuilt (prefixes on <c>ReleaseTarget</c> and <c>DestroyTarget</c>), but that does not cover a
		/// deferred vanilla submission GPP has not waited for. With both on, a deferred submission can still
		/// be in flight, so a portrait can arrive half drawn, with the previous expression, or cleared to the
		/// background for one frame.
		/// </para>
		/// <para>
		/// The pair is settled by the duplicate table, not by this option: <c>portrait.bake</c> is a row in
		/// <see cref="Helpers.ForeignDuplicateRegistry"/> whose default owner is ours, so the conflict
		/// detector reports it as arbitrable and the main menu asks the player to pick a side. Picking ours
		/// turns theirs off for the next launch; this session still steps aside, because the switch it
		/// writes is only read at the next install. The batch keeps running when GPP installed the deferral
		/// but removed no wait.
		/// </para>
		/// </remarks>
		/// <seealso cref="Patches.RimWorldWaylith_CameraTextureBaker_Render"/>
		/// <seealso cref="Patches.RimWorldWaylith_ImGuiHost_EndFrame"/>
		/// <seealso cref="Helpers.PortraitBakeBatcher"/>
		/// <seealso cref="Helpers.PatchConflictDetector.CheckPortraitBakeBatching"/>
		public OptimizationOption OptPortraitBakeBatching { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PortraitBakeBatching",
			Desc = "YaOpt.Setting.Option.PortraitBakeBatching.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.PortraitBakeBatching.Compatibility",
			NoteSuggestion = "YaOpt.Setting.Option.PortraitBakeBatching.Suggestion",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Interface,
			// Enabled by default once the batched record path was seen working in game: a per-frame portrait
			// redraw no longer pays one GPU round trip per pawn.
			Default = true
		};

		/// <summary>
		/// Prepares the render trees of dirty colonist-bar portraits on worker threads during the map capture window.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The colonist bar reads every portrait during the UI build, and a dirty portrait's first
		/// <c>PortraitsCache.Get</c> runs the pawn's CPU-side <c>PawnRenderTree.ParallelPreDraw</c> on the
		/// main thread, inside the UI build that follows the map capture. This option takes that preparation
		/// earlier: at the start of the map capture, it enumerates the visible colonists, collects the ones
		/// whose cached portrait is dirty or has no render texture, and runs their <c>ParallelPreDraw</c> in
		/// one worker batch. The batch finishes before the UI build reads the portraits, so the main thread
		/// skips the repeat pass when the parameters still match.
		/// </para>
		/// <para>
		/// Every reuse is fingerprinted against the parameters the vanilla body would see: pawn, matrix,
		/// facing, posture, flags, tint, bed, skip flags, head flip, foam, carried thing, death, crawling,
		/// swimming and statue color. A mismatch, a failed worker, or an unrecognized vanilla shape falls
		/// back to the vanilla main-thread pass. The CPU preparation itself draws nothing; the GPU bake
		/// still happens at the portrait's own call site, exactly as in vanilla.
		/// </para>
		/// <para>
		/// Off by default. It moves CPU work off the UI build, but the colonist bar portrait trees are small
		/// and the savings are only visible on a colony whose portraits redirty often in a frame.
		/// </para>
		/// </remarks>
		/// <seealso cref="Patches.Verse_PawnRenderer_RenderCache"/>
		/// <seealso cref="Patches.Waylith_MapRenderFeature_PortraitPreDraw"/>
		/// <seealso cref="Helpers.PortraitPreDrawBatcher"/>
		public OptimizationOption OptPortraitPreDrawBatching { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PortraitPreDrawBatching",
			Desc = "YaOpt.Setting.Option.PortraitPreDrawBatching.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Interface,
			Default = false
		};

		/// <summary>
		/// Skips the portrait invalidation that <c>HediffSet.DirtyCache</c> raises for a pawn whose hediffs
		/// cannot change how it looks.
		/// </summary>
		/// <remarks>
		/// <para>
		/// <c>DirtyCache</c> ends with <c>PortraitsCache.SetDirty(pawn)</c>, and the notify methods behind it
		/// run on every hediff change - a wound's bleed rate crossing an integer boundary is enough. On the
		/// next read that mark costs a full portrait render. A pawn whose every hediff is invisible in the
		/// portrait cannot have changed appearance through its health, so the mark turns into a render of a
		/// picture that is already correct.
		/// </para>
		/// <para>
		/// The test is static and fail-closed: a hediff def is only ever called neutral when its class is a
		/// permitted vanilla one, it declares no render nodes and no added-part definition, and it washes
		/// neither skin nor hair. Anything unknown - a modded hediff class, a hediff that draws something on
		/// the body - answers "not neutral" and the invalidation runs exactly as in vanilla. <c>displayWound</c>
		/// and <c>woundAnchorRange</c> are appearance: wounds are drawn into the portrait by
		/// <c>PawnRenderNodeWorker_OverlayWounds</c>, which is why vanilla's own <c>Hediff_Injury.PostRemoved</c>
		/// calls <c>SetDirty</c> itself.
		/// </para>
		/// <para>
		/// Off by default. It is a correctness trade, not a pure win, and a set that stops being all-neutral
		/// still needs its one invalidation: the gate remembers the previous verdict per pawn and forces a
		/// mark on a change of verdict.
		/// </para>
		/// </remarks>
		/// <seealso cref="Patches.Verse_HediffSet_DirtyCache_PortraitGate"/>
		/// <seealso cref="Helpers.HediffAppearanceClassifier"/>
		public OptimizationOption OptHediffPortraitSkip { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.HediffPortraitSkip",
			Desc = "YaOpt.Setting.Option.HediffPortraitSkip.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.HediffPortraitSkip.Compatibility",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Interface,
			Default = false,
			FuncPostDraw = SettingsPanel.HediffPortraitSkipPostDraw,
			FuncReset = SettingDefaults.HediffPortraitSkip.Reset,
			FuncExposeData = (settings) =>
			{
				var aggressive = settings.HediffPortraitSkipAggressive;
				Scribe_Values.Look(ref aggressive, "OptHediffPortraitSkip_Aggressive",
					SettingDefaults.HediffPortraitSkip.Aggressive);
				settings.HediffPortraitSkipAggressive = aggressive;
			}
		};

		/// <summary>
		/// Whether <see cref="OptHediffPortraitSkip"/> accepts more than <c>Hediff_Injury</c> as neutral.
		/// </summary>
		/// <remarks>
		/// Conservative (the shipped sub-default) accepts only vanilla hediff and comp classes whose def
		/// declares no visual channel and draws no wound, so diseases, addictions, drug highs and the three
		/// wound-free injury defs all qualify while every injury that shows a wound stays appearance-affecting.
		/// Aggressive additionally trusts a hediff or comp class from another assembly on the same def-data
		/// proof. Both tiers remember the previous verdict per pawn and force one invalidation when a set
		/// changes between all-invisible and not.
		/// </remarks>
		public bool HediffPortraitSkipAggressive
		{
			get => _hediffPortraitSkipAggressive;
			set => _hediffPortraitSkipAggressive = value;
		}

		/// <summary>
		/// Caches pawn name labels and their measured widths for a short period.
		/// Vanilla rebuilds the label string and measures it at least twice per rendered pawn per frame.
		/// </summary>
		/// <seealso cref="Patches.GenMapUI_GetPawnLabel"/>
		/// <seealso cref="Patches.GenMapUI_GetPawnLabelNameWidth"/>
		public OptimizationOption OptPawnLabelCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PawnLabelCache",
			Desc = "YaOpt.Setting.Option.PawnLabelCache.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Interface
		};

		/// <summary>
		/// Starts dynamic culling and pawn render preparation before the map mesh is drawn so worker
		/// threads can process them while the main thread renders terrain.
		/// </summary>
		/// <seealso cref="Patches.EarlyRenderPrepare"/>
		public OptimizationOption OptEarlyRenderPrepare { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.EarlyRenderPrepare",
			Desc = "YaOpt.Setting.Option.EarlyRenderPrepare.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.EarlyRenderPrepare.Compatibility",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics
		};

		/// <summary>
		/// Reduces dynamic render-preparation chunks to four items to reduce load-imbalance tail latency.
		/// </summary>
		/// <seealso cref="Patches.Verse_DynamicDrawManager_PreDrawVisibleThings"/>
		public OptimizationOption OptPrepareBatchCount { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PrepareBatchCount",
			Desc = "YaOpt.Setting.Option.PrepareBatchCount.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics
		};

		/// <summary>
		/// Prepares vanilla pawn material property blocks during parallel render preparation.
		/// </summary>
		/// <remarks>
		/// Writes each node's own <see cref="Verse.PawnRenderNode.MatPropBlock"/>, which matches the
		/// vanilla one-request-per-node render path. Material properties come from a main-thread
		/// fact cache so workers never touch Unity material accessors. Workers with custom render or
		/// material logic and deferred materials stay on the main thread.
		/// </remarks>
		/// <seealso cref="Patches.Verse_PawnRenderTree_ParallelPreDraw"/>
		/// <seealso cref="Patches.Verse_PawnRenderNodeWorker_PreDraw"/>
		/// <seealso cref="Patches.Verse_PawnRenderNodeWorker_GetMaterialPropertyBlock"/>
		/// <seealso cref="Patches.Verse_DynamicDrawManager_DrawDynamicThings_ParallelMaterialUpdate"/>
		public OptimizationOption OptParallelMaterialUpdate { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ParallelMaterialUpdate",
			Desc = "YaOpt.Setting.Option.ParallelMaterialUpdate.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics
		};

		/// <summary>
		/// Reuses a dead pawn's prepared draw requests and matrices while its draw inputs stay unchanged.
		/// </summary>
		/// <remarks>
		/// Limited to dead pawns and refreshed at least every 30 calls. A tree with an active animation,
		/// per-request materials or a pending recache always runs the vanilla method.
		/// </remarks>
		/// <seealso cref="Patches.Verse_PawnRenderTree_ParallelPreDraw_CorpseCache"/>
		public OptimizationOption OptReuseCorpseRender { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ReuseCorpseRender",
			Desc = "YaOpt.Setting.Option.ReuseCorpseRender.Desc",
			RequiresRestart = true,
			NoteCompatibility = "YaOpt.Setting.Option.ReuseCorpseRender.Compatibility",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics,
			Default = true
		};

		/// <summary>
		/// Optimizes the check for whether an object needs to regenerate render parameters.
		/// Vanilla checks this by recursively calling every child node in the render tree.
		/// Since 97% of render trees are shallow (less than or equal to 4 layers),
		/// this optimization inlines the check for the first 4 layers into a single function,
		/// avoiding virtual function call overhead.
		/// </summary>
		/// <seealso cref="Patches.Verse_PawnRenderNode_EnsureInitialized"/>
		/// <seealso cref="Patches.Verse_PawnRenderTree_ParallelPreDraw"/>
		public OptimizationOption OptFastRecacheRequested { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FastRecacheRequested",
			Desc = "YaOpt.Setting.Option.FastRecacheRequested.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics,
			FuncShow = (_) => ParallelPreDrawHelper.FastRecacheRequestedAvailable
		};

		/// <summary>
		/// Throttles the update frequency of the map mesh (terrain rendering).
		/// In vanilla, any change in snow or dust thickness triggers an immediate mesh update in the rendering frame,
		/// consuming significant resources during frequent changes (e.g., snowfall or melting).
		/// This optimization imposes a minimum real-time interval between updates.
		/// </summary>
		/// <seealso cref="Patches.MultiTargets_MapMeshDirty"/>
		public OptimizationOption OptMapMeshUpdateThrottle { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.MapMeshUpdateThrottle",
			Desc = "YaOpt.Setting.Option.MapMeshUpdateThrottle.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics,
			FuncPostDraw = SettingsPanel.MapMeshUpdateThrottlePostDraw,
			FuncReset = SettingDefaults.MapMeshUpdateThrottle.Reset,
			FuncExposeData = (settings) =>
			{
				var interval = settings.MapMeshUpdateInterval;
				Scribe_Values.Look(ref interval, "OptMapMeshUpdateThrottle_Interval",
					SettingDefaults.MapMeshUpdateThrottle.Interval);
				settings.MapMeshUpdateInterval = interval;
			}
		};

		public int MapMeshUpdateInterval
		{
			get => _mapMeshUpdateInterval;
			set => _mapMeshUpdateInterval = math.clamp(value, 100, 1000);
		}

		/// <summary>
		/// Stops <c>OverlayDrawer.Disable</c> from creating an overlay handle it is about to no-op on.
		/// </summary>
		/// <remarks>
		/// Enable and Disable share <c>GetOverlaysHandle</c>, which adds an entry on first use. Every
		/// forbiddable item calls Disable during post-spawn setup, before it ever enables anything, so a
		/// large stockpile leaves one empty entry per item for the overlay pass to walk and fog-test on
		/// every frame.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_OverlayDrawer_Disable"/>
		public OptimizationOption OptOverlayEmptyHandle { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.OverlayEmptyHandle",
			Desc = "YaOpt.Setting.Option.OverlayEmptyHandle.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics
		};

		/// <summary>
		/// Culls thing overlays outside the visible rect and skips the pass when zoomed out too far.
		/// </summary>
		/// <remarks>
		/// Vanilla submits every non-fogged overlay on the map and never looks at the camera, so the
		/// per-overlay matrix, faded-material and batch lookups scale with the map instead of with the
		/// screen. The visible rect is cached once per frame and the per-thing test only runs above a
		/// handle-count floor, where it costs less than the submissions it removes. The size limit turns
		/// the whole pass off once a cell is down to the configured number of screen pixels, because by
		/// then the view spans much of the map and culling has little left to remove.
		/// </remarks>
		/// <seealso cref="Helpers.OverlayCull"/>
		/// <seealso cref="Patches.RimWorld_OverlayDrawer_DrawAllOverlays"/>
		/// <seealso cref="Patches.RimWorld_OverlayDrawer_DrawOverlay"/>
		public OptimizationOption OptOverlayCull { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.OverlayCull",
			Desc = "YaOpt.Setting.Option.OverlayCull.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.OverlayCull.Compatibility",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics,
			FuncPostDraw = SettingsPanel.OverlayCullPostDraw,
			FuncReset = SettingDefaults.OverlayCull.Reset,
			FuncExposeData = (settings) =>
			{
				var limit = settings.OverlayPixelLimit;
				Scribe_Values.Look(ref limit, "OptOverlayCull_PixelLimit", SettingDefaults.OverlayCull.PixelLimit);
				settings.OverlayPixelLimit = limit;
			}
		};

		/// <summary>
		/// Cell size in screen pixels at or below which the overlay pass stops drawing entirely,
		/// <see cref="SettingDefaults.OverlayCull.MinPixelLimit"/> to
		/// <see cref="SettingDefaults.OverlayCull.MaxPixelLimit"/>.
		/// </summary>
		public int OverlayPixelLimit
		{
			get => _overlayPixelLimit;
			set => _overlayPixelLimit = math.clamp(value,
				SettingDefaults.OverlayCull.MinPixelLimit, SettingDefaults.OverlayCull.MaxPixelLimit);
		}

		/// <summary>
		/// Skips the per-frame sort of the mesh submission list when it is already ordered.
		/// </summary>
		/// <remarks>
		/// The renderer sorts every submitted command each frame with a delegate comparer, but
		/// commands are enqueued in an order that is already ascending. The optimization keeps the
		/// same result and drops the O(n log n) delegate calls in that common case.
		/// </remarks>
		/// <seealso cref="Patches.Waylith_MeshDrawSubmission_SnapshotSort"/>
		public OptimizationOption OptMapSnapshotSortSkip { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.MapSnapshotSortSkip",
			Desc = "YaOpt.Setting.Option.MapSnapshotSortSkip.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics,
			Default = true
		};

		/// <summary>
		/// Caches the per-command mesh geometry and material binding lookups made while building the
		/// map draw list.
		/// </summary>
		/// <remarks>
		/// For every visible draw command, twice per frame, the renderer re-derives two lookups it
		/// already resolved on the previous frame. In the steady state neither answer changes, so the
		/// cache replays it after a few comparisons. Any mismatch, release or rebuild falls back to
		/// the original lookup.
		/// </remarks>
		/// <seealso cref="Patches.Waylith_DrawItemFactory_Cache"/>
		public OptimizationOption OptMapDrawItemCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.MapDrawItemCache",
			Desc = "YaOpt.Setting.Option.MapDrawItemCache.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics,
			Default = true
		};

		/// <summary>
		/// Sorts the transparent depth order with a stable radix sort instead of the generic array
		/// sort.
		/// </summary>
		/// <remarks>
		/// The depth keys are quantized to 1/4096 and clamped to a small negative range, so four
		/// stable 8-bit passes replace O(n log n) comparisons. Ranks are assigned per distinct key
		/// value, so they are identical either way; only the draw order inside one rank group can
		/// differ, because the generic sort is not stable.
		///
		/// On by default. The <c>transparent</c> counter reports how many commands reach the sort:
		/// a built-up map keeps that at ~1900 of ~2300 commands per frame (83%), where the
		/// comparison sort's ~11 levels cost far more than four linear passes.
		/// </remarks>
		/// <seealso cref="Patches.Waylith_TransparentDepthOrder_RadixSort"/>
		public OptimizationOption OptMapTransparentRadixSort { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.MapTransparentRadixSort",
			Desc = "YaOpt.Setting.Option.MapTransparentRadixSort.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics,
			Default = true
		};

		/// <summary>
		/// Resolves a whole draw command from one index-addressed table instead of two hashed
		/// lookups.
		/// </summary>
		/// <remarks>
		/// The per-command answers barely change between frames, but the two memo tables are
		/// hashed, so every command lands somewhere unrelated to the previous one and pays a cold
		/// access. Storing the same answer at the command's own index keeps the walk sequential,
		/// which lets the hardware prefetcher work. A hit also skips both engine lookups and the
		/// per-command property chains.
		///
		/// The decision runs at the call site: the command loop's <c>TryMake</c> call is rewritten to
		/// a static replacement, so a hit costs no Harmony wrapper at all. Thousands of wrapped calls
		/// per frame would otherwise be charged to the draw-item stage the map render profiler
		/// reports on.
		///
		/// Strictly additive: a miss runs the original method, and the existing memo tables keep
		/// answering as before.
		/// </remarks>
		/// <seealso cref="Patches.Waylith_DrawItemFactory_FastPath"/>
		public OptimizationOption OptMapDrawItemFastPath { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.MapDrawItemFastPath",
			Desc = "YaOpt.Setting.Option.MapDrawItemFastPath.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics,
			RequiresRestart = true,
			Default = true
		};

		[Unsaved]
		private int _mapMeshUpdateInterval = SettingDefaults.MapMeshUpdateThrottle.Interval;

		[Unsaved]
		private int _overlayPixelLimit = SettingDefaults.OverlayCull.PixelLimit;

		[Unsaved]
		private int _portraitPauseRefreshMs = SettingDefaults.PortraitPauseGuard.RefreshMs;

		[Unsaved]
		private int _portraitRebuildWindowMs = SettingDefaults.PortraitRebuildThrottle.WindowMs;

		[Unsaved]
		private int _optTaleCullWatermarkBatch = SettingDefaults.TaleCullWatermark.Batch;

		[Unsaved]
		private bool _hediffPortraitSkipAggressive = SettingDefaults.HediffPortraitSkip.Aggressive;

		/// <summary>
		/// Fixes a bug where <see cref="PawnRenderNodeProperties.Worker"/>
		/// cache was not being used, causing slow initialization.
		/// </summary>
		/// <seealso cref="Prepatch.PrepatcherMethods.PawnRenderNodeWorker"/>
		public OptimizationOption OptPRNRWorker { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PRNRWorker",
			Desc = "YaOpt.Setting.Option.PRNRWorker.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.PRNRWorker.Compatibility",
			RequiresRestart = true,
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics
		};

		/// <summary>
		/// Optimizes the initialization of <see cref="Graphic_Multi"/> and <see cref="Graphic_Single"/>
		/// by caching the textures they resolve.
		/// Vanilla constructs texture paths via string concatenation (e.g. "_north", "_south")
		/// and performs a content lookup for every new graphic instance; single graphics repeat the
		/// main-texture and mask lookups the same way.
		/// This optimization caches the resolved textures based on the base path,
		/// eliminating the overhead of string manipulation and repeated asset lookups.
		/// </summary>
		/// <seealso cref="Patches.Verse_Graphic_Multi_Init"/>
		/// <seealso cref="Patches.Verse_Graphic_Single_Init"/>
		/// <remarks>
		/// The cache is keyed by path, so <see cref="Helpers.PatchConflictDetector"/> lowers the default
		/// when any foreign patch touches <c>ContentFinder&lt;Texture2D&gt;.Get</c>, or when an unknown
		/// transpiler touches either initializer. GPP's fast-get transpilers are whitelisted: this
		/// cache's rewrite runs first and GPP then finds no anchor.
		/// </remarks>
		public OptimizationOption OptGraphicTextureCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.GraphicTextureCache",
			Desc = "YaOpt.Setting.Option.GraphicTextureCache.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics
		};

		/// <summary>
		/// Skips baking the minified (item-form) copy of a building's graphics into the Item atlas group.
		/// </summary>
		/// <remarks>
		/// <para>
		/// <c>ThingDef.PostLoad</c> inserts a minifiable building's graphic into the Item group in
		/// addition to the Building group. Buildings appear on maps mostly as distinct types, and the
		/// minified form is drawn from the Building group anyway (<c>MinifiedThing.Print</c> asks for
		/// <c>InnerThing.def.category.ToAtlasGroup()</c>), so the extra Item tile is rarely shared by
		/// anything while still costing page space, compression work and bake time.
		/// </para>
		/// <para>
		/// The building's own Building-group insertion is untouched. If something still looks the
		/// texture up in the Item group, the existing cross-group fallback finds the Building tile
		/// without the warning it normally logs for a texture this option kept out. Off by default and
		/// requires a restart: static atlases are baked once during play data load, before the regular
		/// patch pass installs.
		/// </para>
		/// </remarks>
		/// <seealso cref="Patches.GlobalTextureAtlasManager_TryInsertStatic_SkipMinifiedBuildingAtlas"/>
		public OptimizationOption OptSkipMinifiedBuildingAtlas { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.SkipMinifiedBuildingAtlas",
			Desc = "YaOpt.Setting.Option.SkipMinifiedBuildingAtlas.Desc",
			SubCategory = OptimizationSubCategory.Startup,
			Category = OptimizationCategory.Misc,
			RequiresRestart = true,
			Default = false
		};

		/// <summary>
		/// Skips baking building blueprint graphics (<see cref="ThingDef.IsBlueprint"/> with a
		/// <see cref="ThingDef.entityDefToBuild"/> that is a <see cref="ThingDef"/>) into the Misc atlas group.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The building blueprint and install-blueprint defs generated by <c>ThingDefGenerator_Buildings</c>
		/// copy the building's <c>graphicData</c> and have <c>ThingCategory.Ethereal</c>, which maps to the
		/// Misc group. Most blueprints therefore insert the same textures the building itself already
		/// baked into the Building group: a duplicate tile in another page that costs bake time and
		/// atlas memory without making the map batch better, since blueprints are few and rarely
		/// identical next to each other.
		/// </para>
		/// <para>
		/// Terrain blueprints and frames build on a TerrainDef and keep their vanilla insertion. Drawing a
		/// blueprint asks for the Misc group, so the existing cross-group fallback serves the Building
		/// tile without the warning it normally logs for a texture this option kept out. A blueprint-only
		/// texture (custom <c>blueprintGraphicData</c>) is simply drawn from its own texture. Off by
		/// default and requires a restart.
		/// </para>
		/// </remarks>
		/// <seealso cref="Patches.GlobalTextureAtlasManager_TryInsertStatic_SkipBlueprintAtlas"/>
		public OptimizationOption OptSkipBlueprintAtlas { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.SkipBlueprintAtlas",
			Desc = "YaOpt.Setting.Option.SkipBlueprintAtlas.Desc",
			SubCategory = OptimizationSubCategory.Startup,
			Category = OptimizationCategory.Misc,
			RequiresRestart = true,
			Default = false
		};

		/// <summary>
		/// Skips baking non-stackable weapons (<see cref="ThingDef.IsWeapon"/> with <c>stackLimit &lt;= 1</c>)
		/// into the Item atlas group.
		/// </summary>
		/// <remarks>
		/// Non-stackable weapons rarely appear on a map as several identical things, so their tiles are
		/// rarely shared and the atlas page space and bake work they consume buys little batching.
		/// Skipped textures draw from their own textures instead; a texture also used by another def that
		/// is still baked keeps its tile. Off by default and requires a restart.
		/// </remarks>
		/// <seealso cref="Patches.GlobalTextureAtlasManager_TryInsertStatic_SkipNonStackableWeaponAtlas"/>
		public OptimizationOption OptSkipNonStackableWeaponAtlas { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.SkipNonStackableWeaponAtlas",
			Desc = "YaOpt.Setting.Option.SkipNonStackableWeaponAtlas.Desc",
			SubCategory = OptimizationSubCategory.Startup,
			Category = OptimizationCategory.Misc,
			RequiresRestart = true,
			Default = false
		};

		/// <summary>
		/// Skips baking non-stackable apparel (<see cref="ThingDef.IsApparel"/> with <c>stackLimit &lt;= 1</c>)
		/// into the Item atlas group.
		/// </summary>
		/// <remarks>
		/// Apparel has <c>ThingCategory.Item</c> and therefore maps to <c>TextureAtlasGroup.Item</c>.
		/// Non-stackable apparel lying on a map is mostly distinct types, so packing every apparel
		/// texture into the Item pages costs bake time and atlas memory with little batching to show
		/// for it. Skipped textures draw from their own textures instead; worn apparel is drawn by the
		/// pawn renderer and was never part of this atlas path. Off by default and requires a restart.
		/// </remarks>
		/// <seealso cref="Patches.GlobalTextureAtlasManager_TryInsertStatic_SkipNonStackableApparelAtlas"/>
		public OptimizationOption OptSkipNonStackableApparelAtlas { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.SkipNonStackableApparelAtlas",
			Desc = "YaOpt.Setting.Option.SkipNonStackableApparelAtlas.Desc",
			SubCategory = OptimizationSubCategory.Startup,
			Category = OptimizationCategory.Misc,
			RequiresRestart = true,
			Default = false
		};

		/// <summary>
		/// Caches texture resolution for world-map layers that repeatedly query the same paths.
		/// </summary>
		/// <seealso cref="Patches.Verse_ContentFinder_TextureGet"/>
		public OptimizationOption OptWorldMapTextureCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.WorldMapTextureCache",
			Desc = "YaOpt.Setting.Option.WorldMapTextureCache.Desc",
			SubCategory = OptimizationSubCategory.WorldMap,
			Category = OptimizationCategory.Fps,
		};

		/// <summary>
		/// Indexes world-layer submeshes by material to avoid a linear scan for every world tile.
		/// </summary>
		/// <seealso cref="Patches.Verse_WorldDrawLayerBase_GetSubMesh"/>
		public OptimizationOption OptWorldMapSubMeshCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.WorldMapSubMeshCache",
			Desc = "YaOpt.Setting.Option.WorldMapSubMeshCache.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.WorldMapSubMeshCache.Compatibility",
			SubCategory = OptimizationSubCategory.WorldMap,
			Category = OptimizationCategory.Fps,
		};

		/// <summary>
		/// Short-circuits VFE Insectoids' world-layer territory lookup outside insect settlements.
		/// </summary>
		/// <seealso cref="Patches.VFEInsectoids_WorldDrawLayer_Insects_TryAddMeshForTile"/>
		public OptimizationOption OptWorldMapInsectLayer { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.WorldMapInsectLayer",
			Desc = "YaOpt.Setting.Option.WorldMapInsectLayer.Desc",
			SubCategory = OptimizationSubCategory.WorldMap,
			Category = OptimizationCategory.Fps,
			RequiredMod = "oskarpotocki.vfe.insectoid2",
		};

		/// <summary>
		/// Bakes ReGrowth's world beautification paths and materials once per biome.
		/// </summary>
		/// <seealso cref="Patches.ReGrowthCore_WorldDrawLayer_Beautification_Regenerate"/>
		public OptimizationOption OptWorldMapRegrowth { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.WorldMapRegrowth",
			Desc = "YaOpt.Setting.Option.WorldMapRegrowth.Desc",
			NoteStability = "YaOpt.Setting.Option.WorldMapRegrowth.Stability",
			SubCategory = OptimizationSubCategory.WorldMap,
			Category = OptimizationCategory.Fps,
			RequiredMod = "regrowth.botr.core",
		};

		/// <summary>
		/// Prefills Geological Landforms' world-tile cache in parallel before the layer draws.
		/// </summary>
		/// <remarks>
		/// This is a loading-only exception to the branch's single-threaded tick model. Versions that
		/// already provide <c>WorldTileInfo.WarmCache</c> are left untouched.
		/// </remarks>
		/// <seealso cref="Patches.GeologicalLandforms_WorldLayer_Landforms_Regenerate"/>
		public OptimizationOption OptWorldMapLandformsParallel { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.WorldMapLandformsParallel",
			Desc = "YaOpt.Setting.Option.WorldMapLandformsParallel.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.WorldMapLandformsParallel.Compatibility",
			NoteMultithread = "YaOpt.Setting.Option.WorldMapLandformsParallel.Multithread",
			SubCategory = OptimizationSubCategory.Startup,
			Category = OptimizationCategory.Misc,
			Flags = OptimizationFlags.MultiplayerIncompatible,
			RequiredMod = "m00nl1ght.GeologicalLandforms",
		};

		/// <summary>
		/// Optimizes <see cref="SilhouetteUtility.GetCachedSilhouetteData"/>.
		/// Vanilla builds a struct key on every call, but the struct implements no <see cref="IEquatable{T}"/>,
		/// so each lookup boxes both keys and compares five fields through <see cref="ValueType.Equals(object)"/>'s
		/// reflection path. That key is also def-level, so two things that share a def but draw different
		/// graphics resolve to the same entry and borrow each other's silhouette.
		/// This optimization keys the cache by the source graphic instead: no key is constructed, the lookup
		/// is an identity check, and an entry is per graphic rather than per def.
		/// </summary>
		/// <remarks>
		/// No invalidation patch is needed. <c>GraphicDatabase</c> resolves a silhouette as a pure function of
		/// the source graphic, so a graphic change produces a different key rather than leaving the old entry
		/// to be served. Vanilla's table-wide clear above 512 entries is kept, but checked only when an entry
		/// is added, because a refill is a graphic lookup and not a material creation.
		/// </remarks>
		/// <seealso cref="Patches.Verse_SilhouetteUtility_GetCachedSilhouetteData"/>
		/// <seealso cref="Helpers.SilhouetteHelper"/>
		public OptimizationOption OptSilhouette { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.Silhouette",
			Desc = "YaOpt.Setting.Option.Silhouette.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics
		};

		/// <summary>
		/// Reuses the visibility check of toggleable tabs within one frame.
		/// The UI reads <see cref="MainButtonWorker.Disabled"/> four to five times per event (the <c>Visible</c>
		/// reads included, since a tab that hides itself reports <c>!Disabled</c>) and runs several events per frame.
		/// While vanilla tabs cache this check, some modded tabs scan the map every time without caching.
		/// This optimization answers the later reads of the same frame from the first one, so nothing is
		/// delayed beyond that frame.
		/// </summary>
		/// <seealso cref="Patches.MultiTargets_ToggleTab"/>
		public OptimizationOption OptToggleTabCheck { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ToggleTabCheck",
			Desc = "YaOpt.Setting.Option.ToggleTabCheck.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Interface
		};

		/// <summary>
		/// Stretches the rebuild interval of <see cref="FloatMenuMap.DoWindowContents"/> with the number of
		/// options the menu shows, 15 frames up to eight options and one more frame per option above that,
		/// capped at 30.
		/// </summary>
		/// <remarks>
		/// The rebuild is what the right-click menu pays for while it stays open: a fresh
		/// <see cref="FloatMenuContext"/> (two <c>GenUI.ThingsUnderMouse</c> scans), every
		/// <see cref="FloatMenuOptionProvider"/> run over every thing under the cursor, and an option
		/// object plus its label measurement for every entry created. A menu that spans several click
		/// targets repeats the whole rebuild once per target through <c>FloatMenuMap.StillValid</c>, and
		/// every provider a mod adds scales the sweep again.
		///
		/// The flat part of that cost is the cursor scans; the growing part is the options themselves, so
		/// a fixed interval would make a stockpile cell with a dozen stacks - each with a few
		/// interactions - cost several times what a small menu costs per second. Scaling the interval with
		/// the option count keeps that almost flat up to the cap.
		///
		/// Only the revalidation of options that are already on screen is delayed: a refresh never adds or
		/// removes entries, it only updates whether they are greyed out. Choosing an option rebuilds the
		/// list first (<c>PreOptionChosen</c>), so a stale entry stays clickable a moment longer but never
		/// runs an order vanilla would have rejected.
		/// </remarks>
		/// <seealso cref="Helpers.FloatMenuThrottle"/>
		/// <seealso cref="Patches.Verse_FloatMenuMap_DoWindowContents"/>
		public OptimizationOption OptFloatMenuThrottle { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FloatMenuThrottle",
			Desc = "YaOpt.Setting.Option.FloatMenuThrottle.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.FloatMenuThrottle.Compatibility",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Interface
		};

		/// <summary>
		/// Replaces the per-ancestor matrix chain in render preparation with a fused affine multiply.
		/// </summary>
		/// <remarks>
		/// Vanilla still carries <c>[BurstCompile]</c> on <c>PawnRenderTree.ComputeMatrix</c>, but 1.7
		/// ships Burst as a no-op stub, so that method runs as ordinary managed code: up to five
		/// separately built 4x4 multiplies plus a full inversion of a pure translation. The whole chain
		/// is one affine transform, so the replacement removes the inversion and the intermediate
		/// matrices and runs the rotation path on SIMD lanes.
		/// </remarks>
		/// <seealso cref="Patches.Verse_PawnRenderTree_TryGetMatrix"/>
		public OptimizationOption OptComputeMatrixBurst { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ComputeMatrixBurst",
			Desc = "YaOpt.Setting.Option.ComputeMatrixBurst.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics
		};

		/// <summary>
		/// Caches each render node's <see cref="Verse.PawnRenderNode.GetTransform"/> result for the duration of
		/// one <see cref="Verse.PawnRenderTree.ParallelPreDraw"/> pass.
		/// </summary>
		/// <remarks>
		/// Every draw request in a pass runs with the same <see cref="Verse.PawnDrawParms"/>, so an ancestor
		/// node's transform is identical for every request that walks through it; vanilla recomputes it once
		/// per request per ancestor. The cache is stored on the node with the pass stamp and only used for
		/// vanilla workers and sub-workers; modded workers always run vanilla.
		/// </remarks>
		/// <seealso cref="Patches.Verse_PawnRenderTree_TryGetMatrix_RenderTransformCache"/>
		/// <seealso cref="Patches.Verse_PawnRenderTree_ParallelPreDraw_RenderTransformCache"/>
		/// <seealso cref="Helpers.PawnTransformCache"/>
		public OptimizationOption OptRenderNodeTransformCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.RenderNodeTransformCache",
			Desc = "YaOpt.Setting.Option.RenderNodeTransformCache.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics
		};

		/// <summary>
		/// Legacy setting retained for save compatibility; its 1.6 implementation has been removed.
		/// </summary>
		public OptimizationOption OptThingGetComp { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ThingGetComp",
			Desc = "YaOpt.Setting.Option.ThingGetComp.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms
		};

		/// <summary>
		/// Keeps a per-(tale def, pawn) single-slot index for <c>GetLatestTale</c>, replacing the
		/// full tale-list scan the social panel runs every frame.
		/// </summary>
		/// <remarks>
		/// The index reproduces the vanilla comparison exactly: matching def and dominant pawn,
		/// smallest AgeTicks (largest creation date), ties keep the list-earlier tale. Add,
		/// RemoveTale and PostLoadInit keep the index in sync; an O(1) fingerprint rebuilds it when a
		/// mod touches the tale list directly.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_TaleManager_GetLatestTale"/>
		/// <seealso cref="Helpers.TaleLatestIndex"/>
		public OptimizationOption OptTaleIndex { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.TaleIndex",
			Desc = "YaOpt.Setting.Option.TaleIndex.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.NeedsAndMood
		};

		/// <summary>
		/// Skips the per-tick expired-tale scan until the first eligible tale reaches its expiry tick.
		/// </summary>
		/// <remarks>
		/// <c>TaleManagerTick</c> runs <c>RemoveExpiredTales</c> every tick, scanning the whole list for
		/// tales whose age passed <c>expireDays</c>. The gate remembers the earliest expiry tick of every
		/// still-eligible unused expirable tale; rounds before that tick cannot remove anything, so the
		/// scan is held back. Passed rounds still run the unmodified vanilla body, and the due tick is
		/// rebuilt after each pass, on add/remove, after a load, and on a 6000-tick fallback.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_TaleManager_TaleManagerTick"/>
		/// <seealso cref="Helpers.TaleExpiryGate"/>
		public OptimizationOption OptTaleExpiryGate { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.TaleExpiryGate",
			Desc = "YaOpt.Setting.Option.TaleExpiryGate.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.NeedsAndMood
		};

		/// <summary>
		/// Replaces the per-Add unused-volatile tale cull with a watermark batch cull.
		/// </summary>
		/// <remarks>
		/// Vanilla <c>CheckCullUnusedVolatileTales</c> scans the whole tale list on every Add and then
		/// searches for the lowest InterestLevel tales one batch at a time. This gate arms a total-count
		/// watermark: an Add only compares the list size against the threshold, and a single collect
		/// pass removes the excess from the front of list order. The victim choice matches the vanilla
		/// tie-break (the 0.01 InterestLevel floor leaves ties that go to the list-earlier entry), and
		/// the list may sit up to <see cref="OptTaleCullWatermarkBatch"/> entries above the vanilla cap
		/// between two culls.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_TaleManager_CheckCullUnusedVolatileTales"/>
		/// <seealso cref="Helpers.TaleCullWatermark"/>
		public OptimizationOption OptTaleCullWatermark { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.TaleCullWatermark",
			Desc = "YaOpt.Setting.Option.TaleCullWatermark.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.NeedsAndMood,
			FuncPostDraw = SettingsPanel.TaleCullWatermarkPostDraw,
			FuncReset = SettingDefaults.TaleCullWatermark.Reset,
			FuncExposeData = (settings) =>
			{
				var batch = settings.OptTaleCullWatermarkBatch;
				Scribe_Values.Look(ref batch, "OptTaleCullWatermark_Batch",
					SettingDefaults.TaleCullWatermark.Batch);
				settings.OptTaleCullWatermarkBatch = batch;
			}
		};

		/// <summary>
		/// How many extra unused-volatile tales may sit above the vanilla cap before the next batch
		/// cull runs. Larger batches scan less often; the allowed overshoot grows with the value.
		/// </summary>
		public int OptTaleCullWatermarkBatch
		{
			get => _optTaleCullWatermarkBatch;
			set => _optTaleCullWatermarkBatch = math.clamp(value,
				SettingDefaults.TaleCullWatermark.MinBatch, SettingDefaults.TaleCullWatermark.MaxBatch);
		}

		/// <summary>
		/// Throttles pawn meditation ticks from every tick to once every 100 ticks.
		/// Each throttled tick provides 100x the effect.
		/// Meditation can be performance-intensive,
		/// especially for tribal psycasters scanning for Anima grass every frame.
		/// Note: This has a minor gameplay impact. When a pawn stops meditating,
		/// any accrued progress between the 100-tick intervals is lost.
		/// </summary>
		/// <seealso cref="Patches.RimWorld_JobDriver_Meditate_MeditationTick"/>
		public OptimizationOption OptMeditationTick { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.MeditationTick",
			Desc = "YaOpt.Setting.Option.MeditationTick.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.MeditationTick.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.NeedsAndMood,
			// E1: the other mod strips this patch at load and every 250 ticks, so the checkbox would claim
			// something that is not running. Off is the honest shipped default; a player who wants ours
			// gets it from the duplicate dialog, which turns their switch off first.
			Default = false
		};

		/// <summary>
		/// Throttles bed usability check when pawns are lying down in their beds.
		/// This overlaps with the very same optimization from Performance Fish.
		/// Performance Fish throttles the check frequency to once every 64 ticks,
		/// and performs no check on unchecked ticks.
		/// YaOpt throttles the check frequency to once every 15 ticks,
		/// and performs a simple, quick check on unchecked ticks.
		/// </summary>
		/// <seealso cref="Patches.RimWorld_Toils_Bed_BedNoLongerUsable"/>
		public OptimizationOption OptBedThrottle { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.BedThrottle",
			Desc = "YaOpt.Setting.Option.BedThrottle.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.BedThrottle.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnJobs,
			// E1: same reason as the meditation row - the counterpart strips this patch at load and on its
			// 250-tick recheck, and its 60-tick answer is invalidated by every state setter ours only
			// approximates. Shipped off so the row cannot claim a patch that is not installed.
			Default = false
		};

		/// <summary>
		/// Skips <c>Pawn_PathFollower.PatherTick</c> for pawns that are lying down and not moving.
		/// </summary>
		/// <remarks>
		/// A pawn that is not moving cannot advance a path or arrive, so the whole tick reduces to
		/// the own-cell collision sweep, the cached next-cell flag and clearing <c>lastBlocker</c>.
		/// The sweep only reports a hit for a hostile pawn or for a pawn whose job asks for space,
		/// and overlap prevention is the moving pawn's job, so sleeping colonists and animals stop
		/// paying for a check that the probe measures at a 0.0% hit rate. The cached flag is only
		/// read behind a <c>Moving</c> test, so leaving it untouched cannot be observed.
		/// </remarks>
		/// <seealso cref="Patches.Verse_AI_Pawn_PathFollower_PatherTick"/>
		/// <seealso cref="Helpers.LyingPatherSkip"/>
		public OptimizationOption OptLyingPatherSkip { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.LyingPatherSkip",
			Desc = "YaOpt.Setting.Option.LyingPatherSkip.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Pathfinding
		};

		/// <summary>
		/// Skips <c>Pawn_PathFollower.PatherTick</c> for standing pawns that are not moving, hold no
		/// path, and owe no pawn-collision sweep.
		/// </summary>
		/// <remarks>
		/// The standing counterpart of <see cref="OptLyingPatherSkip"/>. A pawn that is not moving
		/// and holds no path cannot advance a path, arrive, or spend movement cost, so the tick
		/// reduces to the own-cell collision sweep and the cached next-cell flag. The sweep collapses
		/// to a single <c>PawnUtility.ShouldCollideWithPawns</c> test, which the probe measures as
		/// false for 98.7% of collision calls, so this option evaluates that gate itself and skips
		/// the rest of the tick when it cannot report a hit. Unlike the lying skip it never drops the
		/// sweep: a hostile in range turns the gate true and the unstuck search runs on that tick.
		/// </remarks>
		/// <seealso cref="Patches.Verse_AI_Pawn_PathFollower_PatherTick_Idle"/>
		/// <seealso cref="Helpers.IdlePatherSkip"/>
		public OptimizationOption OptIdlePatherSkip { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.IdlePatherSkip",
			Desc = "YaOpt.Setting.Option.IdlePatherSkip.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Pathfinding
		};

		/// <summary>
		/// Caches <see cref="StatDefOf.BedRestEffectiveness"/> per bed instead of re-probing the
		/// temporary stat cache on every sleeping pawn's every tick.
		/// </summary>
		/// <remarks>
		/// The value is a function of the bed's <c>statBases</c> entry and its quality factor, both
		/// fixed once it spawns. Vanilla adds only <c>StatPart_Quality</c>. The window is roughly
		/// four seconds, so a mod that appends a time-varying <c>StatPart</c> still refreshes.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_Toils_LayDown_ApplyBedRelatedEffects"/>
		/// <seealso cref="Helpers.BedRestStatCache"/>
		public OptimizationOption OptBedRestStatCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.BedRestStatCache",
			Desc = "YaOpt.Setting.Option.BedRestStatCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches
		};

		/// <summary>
		/// Skips the 9-cell auto-attack scan in <see cref="Verse.AI.JobDriver_Wait"/> when
		/// <c>Pawn_MindState.anyCloseHostilesRecently</c> is false, the map has no fire, and the pawn
		/// is neither drafted nor in a mental state.
		/// </summary>

		/// <remarks>
		/// <c>CheckForAutoAttack</c> looks for exactly two things: an adjacent hostile pawn and a
		/// fire. The adjacent cells are a subset of the region scan that sets
		/// <c>anyCloseHostilesRecently</c>, so a false value rules out the pawn branch. Fire is only
		/// checked for player-faction tool users, because that is the only case where vanilla's fire
		/// branch can run. The flag refreshes every 100 ticks, so a newly arrived enemy could be
		/// missed for up to one refresh; a hostile melee hit forces the flag so the next wait tick
		/// counterattacks instead of waiting for it. Any close hostile (or fire) makes this option fall
		/// back to the vanilla path, so drafted combat and firefighting are never affected.
		/// </remarks>
		/// <seealso cref="Patches.Verse_AI_JobDriver_Wait_CheckForAutoAttack"/>
		/// <seealso cref="Patches.Verse_AI_Pawn_MindState_Notify_DamageTaken"/>
		/// <seealso cref="Helpers.HostileTargetPresence"/>
		public OptimizationOption OptWaitAutoAttackShortCircuit { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.WaitAutoAttackShortCircuit",
			Desc = "YaOpt.Setting.Option.WaitAutoAttackShortCircuit.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Combat
		};

		/// <summary>
		/// Replaces every vanilla <c>PawnUtility.EnemiesAreNearby</c> call site with a radius check
		/// over the attack-target cache.
		/// </summary>
		/// <remarks>
		/// The region traversal is spent by four vanilla callers: the 18/24-region MindState refresh
		/// every 100 ticks per spawned pawn, the 25-region job-expiry check, the two-cell combat
		/// pressure node and the hunter drone's 1.5-cell check. The same question is answered by
		/// testing the attack-target cache's per-faction hostile set against a horizontal radius:
		/// the MindState scan keeps its 45/50-cell hysteresis and the other region budgets are
		/// interpolated between those two points. The set is empty in peacetime, so the common call
		/// is a dictionary lookup; factionless pawns and aggro/prison-breaking/rebelling searchers
		/// test the full target set with vanilla's <c>HostileTo</c> predicate instead. Maps without
		/// an attack-target cache and mods that call <c>PawnUtility.EnemiesAreNearby</c> directly
		/// keep the vanilla path. Walls and doors no longer block the check, which makes it slightly
		/// more alert.
		/// </remarks>
		/// <seealso cref="Patches.MultiTargets_PawnUtility_EnemiesAreNearby"/>
		/// <seealso cref="Helpers.HostileTargetPresence"/>
		public OptimizationOption OptEnemyPresenceShortCircuit { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.EnemyPresenceShortCircuit",
			Desc = "YaOpt.Setting.Option.EnemyPresenceShortCircuit.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Combat
		};

		/// <summary>
		/// Skips the one-tick <c>Wait_MaintainPosture</c> job vanilla inserts after every successful
		/// job when the pawn is idle and peaceful.
		/// </summary>
		/// <remarks>
		/// Vanilla only uses the job to defer the next think and to keep the posture; when the pawn is
		/// not drafted, not in a mental state, has no close hostile and the map has no fire, the job's
		/// reservation, stop and auto-attack check are all no-ops. Falling through to the normal job
		/// search instead of building the job removes <c>JobMaker.MakeJob</c>,
		/// <c>Job.MakeDriver</c> and the toil setup. Combat and fire keep the vanilla job.
		/// </remarks>
		/// <seealso cref="Patches.Verse_AI_Pawn_JobTracker_EndCurrentJob"/>
		/// <seealso cref="Helpers.MaintainPostureSkip"/>
		public OptimizationOption OptSkipMaintainPosture { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.SkipMaintainPosture",
			Desc = "YaOpt.Setting.Option.SkipMaintainPosture.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnJobs,
			Default = false
		};

		/// <summary>
		/// Applies <see cref="OptSkipMaintainPosture"/> to every faction instead of the player faction
		/// only.
		/// </summary>
		/// <remarks>
		/// The skip's five guards are identical either way: a drafted pawn, a mental state, a close
		/// hostile and fire on the map all keep the vanilla job. Only the faction test is dropped, so
		/// animals, visitors and enemies that satisfy the other guards also think immediately instead of
		/// spending a tick in <c>Wait_MaintainPosture</c>. Wild and colony animals tuned their job
		/// cadence with this job in place, and a mod may use it as an animation anchor, which is why
		/// this stays off by default and is only shown while the parent option is enabled.
		/// </remarks>
		/// <seealso cref="Patches.Verse_AI_Pawn_JobTracker_EndCurrentJob"/>
		/// <seealso cref="Helpers.MaintainPostureSkip"/>
		public OptimizationOption OptMaintainPostureAnyFaction { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.MaintainPostureAnyFaction",
			Desc = "YaOpt.Setting.Option.MaintainPostureAnyFaction.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnJobs,
			FuncShow = (s) => s.OptSkipMaintainPosture.Enabled,
			Default = false
		};

		/// <summary>
		/// Caches the hediff results used by <see cref="RimWorld.RestUtility.ShouldWakeUp"/> until the
		/// next <c>HediffSet.DirtyCache</c>.
		/// </summary>
		/// <remarks>
		/// <c>Pawn.Deathresting</c> and <c>HediffSet.HasHediffBlocksSleeping</c> are both linear scans
		/// over the hediff list and are queried every tick by every sleeping pawn. Hediff add/remove
		/// and severity stage changes all funnel through <c>Notify_HediffChanged</c> into
		/// <c>HediffSet.DirtyCache</c>, so the cached booleans are dropped exactly when the underlying
		/// list or a stage can change. The value itself is unchanged.
		/// </remarks>
		/// <seealso cref="Patches.Verse_HediffSet_HasHediffBlocksSleeping"/>
		/// <seealso cref="Patches.Verse_Pawn_Deathresting"/>
		/// <seealso cref="Patches.Verse_HediffSet_DirtyCache"/>
		/// <seealso cref="Helpers.SleepWakeCache"/>
		public OptimizationOption OptSleepHediffCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.SleepHediffCache",
			Desc = "YaOpt.Setting.Option.SleepHediffCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches
		};

		/// <summary>
		/// Builds a per-pawn index of missing, injured and added parts so the body-part queries stop
		/// scanning the hediff list.
		/// </summary>
		/// <remarks>
		/// <para>
		/// <c>GetNotMissingParts</c> walks all 64 body parts and <c>PartIsMissing</c> scans the whole hediff
		/// list for each of them. The same scan backs the directly-added-part queries, <c>GetPartHealth</c>,
		/// <c>Hediff_MissingPart.ParentIsMissing</c> and <c>BodyPartRecord.Index</c>. All of those become
		/// one bitmap or array read.
		/// </para>
		/// <para>
		/// Every entry is a structural fact that only changes when a hediff is added or removed, so the
		/// index is rebuilt from <c>DirtyCache</c>. Readers never write; a stale entry, an unnumbered part
		/// or a part from another body falls back to the vanilla scan.
		/// </para>
		/// <para>
		/// The unfiltered result of <c>GetNotMissingParts</c> becomes <c>BodyDef.AllParts</c> itself instead
		/// of an iterator, so a mod that mutated the sequence would now touch the shared list. Nothing in
		/// vanilla does.
		/// </para>
		/// </remarks>
		/// <seealso cref="Patches.Verse_HediffSet_GetNotMissingParts"/>
		/// <seealso cref="Patches.Verse_HediffSet_PartIsMissing"/>
		/// <seealso cref="Patches.Verse_HediffSet_GetPartHealth"/>
		/// <seealso cref="Patches.Verse_HediffSet_DirtyCache"/>
		/// <seealso cref="Helpers.MissingPartsIndex"/>
		public OptimizationOption OptMissingPartsIndex { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.MissingPartsIndex",
			Desc = "YaOpt.Setting.Option.MissingPartsIndex.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Combat,
			RequiresRestart = true
		};

		/// <summary>
		/// Checks the tended and permanent flags before the solid-part scan in
		/// <c>Hediff_Injury.BleedRate</c>.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Vanilla evaluates <c>Part.def.IsSolid(...)</c> first, which walks the part's ancestor chain and
		/// rescans the hediff list for each ancestor. Most injuries in a colony are tended, so the answer
		/// is already zero before that scan is needed.
		/// </para>
		/// <para>
		/// The value cannot change: every branch that a tended or permanent injury would otherwise reach
		/// also returns zero. Dead and non-bleeding pawns keep the vanilla path.
		/// </para>
		/// </remarks>
		/// <seealso cref="Patches.Verse_Hediff_Injury_BleedRate"/>
		public OptimizationOption OptBleedRateTendedFirst { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.BleedRateTendedFirst",
			Desc = "YaOpt.Setting.Option.BleedRateTendedFirst.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Combat
		};

		/// <summary>
		/// Answers <c>BodyPartDef.IsSolid</c> from the def when the hediff list contains no added part.
		/// </summary>
		/// <remarks>
		/// Vanilla rescans the whole hediff list once per ancestor looking for a <c>Hediff_AddedPart</c>
		/// and falls back to the def's <c>solid</c> field when the chain has none. One pass over the list
		/// proves that case; a set with any added part still runs the vanilla body.
		/// </remarks>
		/// <seealso cref="Patches.Verse_BodyPartDef_IsSolid"/>
		public OptimizationOption OptIsSolidFastPath { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.IsSolidFastPath",
			Desc = "YaOpt.Setting.Option.IsSolidFastPath.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Combat
		};

		/// <summary>
		/// Skips the per-hediff stage scan in <c>PawnCapacityUtility.CalculatePartEfficiency</c> when no
		/// hediff on the part carries a stage efficiency effect.
		/// </summary>
		/// <remarks>
		/// <para>
		/// After the part index, the remaining n-sized work in that method is a scan that sums
		/// <c>partEfficiencyOffset</c> and ORs <c>partIgnoreMissingHP</c> over every hediff on the part.
		/// Both are stage-level facts, so the sum is maintained per part from <c>DirtyCache</c>.
		/// </para>
		/// <para>
		/// The shortcut needs a null impactor list, no part with two added parts, and no part hediff that
		/// overrides <c>CurStage</c> at runtime. A part whose aggregate is non-zero keeps the vanilla loop,
		/// which is common on veterans with cataracts, deafness or asthma.
		/// </para>
		/// </remarks>
		/// <seealso cref="Patches.Verse_PawnCapacityUtility_CalculatePartEfficiency"/>
		/// <seealso cref="Helpers.MissingPartsIndex"/>
		public OptimizationOption OptPartEfficiencyFastPath { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PartEfficiencyFastPath",
			Desc = "YaOpt.Setting.Option.PartEfficiencyFastPath.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Combat,
			RequiresRestart = true
		};

		/// <summary>
		/// Answers <c>HediffDef.StageAtSeverity</c> with a binary search over precomputed thresholds.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Vanilla scans the stage list backwards from the last stage. The thresholds are a def-level
		/// constant, so they are turned into a strictly increasing array once after defs load and answered
		/// with a binary search.
		/// </para>
		/// <para>
		/// A def whose thresholds are not strictly increasing (Core's <c>AlcoholAddiction</c>, for example)
		/// keeps a null table and runs the vanilla loop. Defs without stages keep the original
		/// <c>stages == null</c> early return untouched.
		/// </para>
		/// </remarks>
		/// <seealso cref="Patches.Verse_HediffDef_StageAtSeverity"/>
		/// <seealso cref="Helpers.StageSeverity"/>
		public OptimizationOption OptStageAtSeverityBinary { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.StageAtSeverityBinary",
			Desc = "YaOpt.Setting.Option.StageAtSeverityBinary.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Combat,
			RequiresRestart = true
		};

		/// <summary>
		/// Skips the terror-source stat lookup for observed things that can only answer zero.
		/// </summary>
		/// <remarks>
		/// Vanilla's stat has two def-restricted parts and a zero base, so only sculptures, gibbet
		/// cages and skullspikes can be positive. Everything else is answered from a def whitelist
		/// built at load, so the value and the resulting thought are unchanged. Pawns keep their own
		/// answer on a 600-tick timer, four times the interval at which their mood thoughts are
		/// revisited, and minified things always take the vanilla path.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_TerrorUtility_TryCreateTerrorThought"/>
		/// <seealso cref="Helpers.TerrorSourcePrefilter"/>
		public OptimizationOption OptTerrorSourcePrefilter { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.TerrorSourcePrefilter",
			Desc = "YaOpt.Setting.Option.TerrorSourcePrefilter.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.NeedsAndMood
		};

		/// <summary>
		/// Replaces the reflective <c>Activator.CreateInstance</c> in <see cref="Verse.AI.Job.MakeDriver"/>
		/// with a compiled parameterless constructor.
		/// </summary>
		/// <remarks>
		/// The created object and the three fields assigned afterwards are identical; only the
		/// reflection call is removed. Types without a public parameterless constructor keep the
		/// vanilla call, so a mod driver cannot change behaviour because of this option.
		/// </remarks>
		/// <seealso cref="Patches.Verse_AI_Job_MakeDriver"/>
		/// <seealso cref="Helpers.JobDriverFactory"/>
		public OptimizationOption OptMakeDriverFactory { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.MakeDriverFactory",
			Desc = "YaOpt.Setting.Option.MakeDriverFactory.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnJobs
		};

		/// <summary>
		/// Puts every work-speed stat on the interval stat cache: the whole
		/// <see cref="RimWorld.StatCategoryDefOf.PawnWork"/> category, every stat that factors in
		/// <see cref="RimWorld.StatDefOf.WorkSpeedGlobal"/>, and
		/// <see cref="RimWorld.StatDefOf.ResearchSpeed"/>.
		/// </summary>
		/// <remarks>
		/// Work actions evaluate their work-speed stat as a per-tick increment
		/// (<c>workLeft -= speed * delta</c>), so a job that runs for a whole day pays a full
		/// <c>StatWorker</c> evaluation every tick. Those stats change only with skills, capacities,
		/// traits, genes, equipment and ideology state, so a 60-tick window is invisible in play. The
		/// same window also collapses the nested <c>WorkSpeedGlobal</c> evaluation that every
		/// recipe-specific speed stat performs.
		/// <para>
		/// The window is a ceiling, not a delay on the display: the stat sheet evaluates through the
		/// <c>StatRequest</c> overload, which this cache does not touch, so what a player reads there
		/// is always live while the work rate may trail it by up to one second. Ground glow is the
		/// only term of that size in vanilla; a modded work stat whose <c>StatPart</c> reads state
		/// that changes faster than that would trail by the same window.
		/// </para>
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_StatWorker_GetValue_IntervalCache"/>
		/// <seealso cref="Helpers.WorkSpeedStatClassifier"/>
		/// <seealso cref="Patches.Xml.PatchOperationSettingGate"/>
		public OptimizationOption OptWorkSpeedStatCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.WorkSpeedStatCache",
			Desc = "YaOpt.Setting.Option.WorkSpeedStatCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
			Flags = OptimizationFlags.MultiplayerIncompatible
		};

		/// <summary>
		/// Dynamically throttles idle job checks based on the number of colonists.
		/// Includes optimizations for:
		/// 1. Lay down job override check (Toils_LayDown.LayDown)
		/// 2. Wander idle job duration (JobGiver_Wander)
		/// These significantly reduce the overhead of high-frequency checks when there are many colonists.
		/// </summary>
		/// <seealso cref="Patches.RimWorld_Toils_LayDown_LayDown"/>
		/// <seealso cref="Patches.Verse_AI_JobGiver_Wander_TryGiveJob"/>
		public OptimizationOption OptIdleThrottle { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.IdleThrottle",
			Desc = "YaOpt.Setting.Option.IdleThrottle.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.IdleThrottle.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnJobs,
			FuncPostDraw = SettingsPanel.IdleThrottlePostDraw,
			FuncReset = SettingDefaults.IdleThrottle.Reset,
			FuncExposeData = (settings) =>
			{
				bool bValue = settings.IdleThrottleGetUpDynamic;
				Scribe_Values.Look(ref bValue, "OptIdleThrottle_GetUp_Dynamic",
					SettingDefaults.IdleThrottle.GetUpDynamic);
				settings.IdleThrottleGetUpDynamic = bValue;
				bValue = settings.IdleThrottleStopWanderDynamic;
				Scribe_Values.Look(ref bValue, "OptIdleThrottle_StopWander_Dynamic",
					SettingDefaults.IdleThrottle.StopWanderDynamic);
				settings.IdleThrottleStopWanderDynamic = bValue;

				int iValue = settings.IdleThrottleGetUpIntervalMin;
				Scribe_Values.Look(ref iValue, "OptIdleThrottle_GetUp_MinInterval",
					SettingDefaults.IdleThrottle.GetUpIntervalMin);
				settings.IdleThrottleGetUpIntervalMin = iValue;
				iValue = settings.IdleThrottleGetUpIntervalMax;
				Scribe_Values.Look(ref iValue, "OptIdleThrottle_GetUp_MaxInterval",
					SettingDefaults.IdleThrottle.GetUpIntervalMax);
				settings.IdleThrottleGetUpIntervalMax = iValue;
				iValue = settings.IdleThrottleGetUpPeopleMin;
				Scribe_Values.Look(ref iValue, "OptIdleThrottle_GetUp_MinPeople",
					SettingDefaults.IdleThrottle.GetUpPeopleMin);
				settings.IdleThrottleGetUpPeopleMin = iValue;
				iValue = settings._idleThrottleGetUpPeopleMax;
				Scribe_Values.Look(ref iValue, "OptIdleThrottle_GetUp_MaxPeople",
					SettingDefaults.IdleThrottle.GetUpPeopleMax);
				settings._idleThrottleGetUpPeopleMax = iValue;
				iValue = settings._idleThrottleStopWanderIntervalMin;
				Scribe_Values.Look(ref iValue, "OptIdleThrottle_StopWander_MinInterval",
					SettingDefaults.IdleThrottle.StopWanderIntervalMin);
				settings._idleThrottleStopWanderIntervalMin = iValue;
				iValue = settings.IdleThrottleStopWanderIntervalMax;
				Scribe_Values.Look(ref iValue, "OptIdleThrottle_StopWander_MaxInterval",
					SettingDefaults.IdleThrottle.StopWanderIntervalMax);
				settings.IdleThrottleStopWanderIntervalMax = iValue;
				iValue = settings.IdleThrottleStopWanderPeopleMin;
				Scribe_Values.Look(ref iValue, "OptIdleThrottle_StopWander_MinPeople",
					SettingDefaults.IdleThrottle.StopWanderPeopleMin);
				settings.IdleThrottleStopWanderPeopleMin = iValue;
				iValue = settings._idleThrottleStopWanderPeopleMax;
				Scribe_Values.Look(ref iValue, "OptIdleThrottle_StopWander_MaxPeople",
					SettingDefaults.IdleThrottle.StopWanderPeopleMax);
				settings._idleThrottleStopWanderPeopleMax = iValue;
			}
		};

		/// <summary>
		/// Throttles the per-tick <see cref="RestUtility"/> sleep/wake judgements in
		/// <c>Toils_LayDown.LayDown</c>'s tickAction to the pawn's 10-tick hash phase.
		/// </summary>
		/// <remarks>
		/// Vanilla calls <c>CanFallAsleep</c> and <c>ShouldWakeUp</c> on every tick of every lying
		/// pawn. The gate evaluates both only on the pawn's own <c>IsHashIntervalTick(10)</c> phase
		/// tick; the other nine ticks answer <c>false</c>, so a sleeping/lying pawn's sleep or wake
		/// judgement can trail by at most 10 ticks. The phase follows the pawn's ID hash, so lying
		/// pawns spread across the window. Forced sleep still bypasses both checks: the surrounding
		/// <c>forceSleep</c> branches in the toil are untouched.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_Toils_LayDown_LayDownSleepGate"/>
		/// <seealso cref="Helpers.LayDownSleepGate"/>
		public OptimizationOption OptLayDownSleepGate { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.LayDownSleepGate",
			Desc = "YaOpt.Setting.Option.LayDownSleepGate.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnJobs,
			Default = true
		};

		public OptimizationOption OptGravshipJobFastExit { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.GravshipJobFastExit",
			Desc = "YaOpt.Setting.Option.GravshipJobFastExit.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.GravshipJobFastExit.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnJobs,
			FuncShow = (_) => ModsConfig.OdysseyActive
		};

		public OptimizationOption OptOxygenJobFastExit { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.OxygenJobFastExit",
			Desc = "YaOpt.Setting.Option.OxygenJobFastExit.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnJobs,
			FuncShow = (_) => ModsConfig.OdysseyActive
		};

		public OptimizationOption OptShamblerStateCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ShamblerStateCache",
			Desc = "YaOpt.Setting.Option.ShamblerStateCache.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
			FuncShow = (_) => ModsConfig.AnomalyActive
		};

		[field: Unsaved]
		public bool IdleThrottleGetUpDynamic { get; set; } = SettingDefaults.IdleThrottle.GetUpDynamic;

		public int IdleThrottleGetUpIntervalMin
		{
			get => _idleThrottleGetUpIntervalMin;
			set => _idleThrottleGetUpIntervalMin = math.clamp(value, 211, 1000);
		}

		public int IdleThrottleGetUpIntervalMax
		{
			get => _idleThrottleGetUpIntervalMax;
			set => _idleThrottleGetUpIntervalMax = math.clamp(value, 211, 1000);
		}

		public int IdleThrottleGetUpPeopleMin
		{
			get => _idleThrottleGetUpPeopleMin;
			set => _idleThrottleGetUpPeopleMin = math.clamp(value, 1, 20);
		}

		public int IdleThrottleGetUpPeopleMax
		{
			get => _idleThrottleGetUpPeopleMax;
			set => _idleThrottleGetUpPeopleMax = math.clamp(value, 1, 50);
		}

		[field: Unsaved]
		public bool IdleThrottleStopWanderDynamic { get; set; } = SettingDefaults.IdleThrottle.StopWanderDynamic;

		public int IdleThrottleStopWanderIntervalMin
		{
			get => _idleThrottleStopWanderIntervalMin;
			set => _idleThrottleStopWanderIntervalMin = math.clamp(value, 125, 1000);
		}

		public int IdleThrottleStopWanderIntervalMax
		{
			get => _idleThrottleStopWanderIntervalMax;
			set => _idleThrottleStopWanderIntervalMax = math.clamp(value, 125, 1000);
		}

		public int IdleThrottleStopWanderPeopleMin
		{
			get => _idleThrottleStopWanderPeopleMin;
			set => _idleThrottleStopWanderPeopleMin = math.clamp(value, 1, 20);
		}

		public int IdleThrottleStopWanderPeopleMax
		{
			get => _idleThrottleStopWanderPeopleMax;
			set => _idleThrottleStopWanderPeopleMax = math.clamp(value, 1, 50);
		}

		[Unsaved]
		private int _idleThrottleGetUpIntervalMin = SettingDefaults.IdleThrottle.GetUpIntervalMin;

		[Unsaved]
		private int _idleThrottleGetUpIntervalMax = SettingDefaults.IdleThrottle.GetUpIntervalMax;

		[Unsaved]
		private int _idleThrottleGetUpPeopleMin = SettingDefaults.IdleThrottle.GetUpPeopleMin;

		[Unsaved]
		private int _idleThrottleGetUpPeopleMax = SettingDefaults.IdleThrottle.GetUpPeopleMax;

		[Unsaved]
		private int _idleThrottleStopWanderIntervalMin = SettingDefaults.IdleThrottle.StopWanderIntervalMin;

		[Unsaved]
		private int _idleThrottleStopWanderIntervalMax = SettingDefaults.IdleThrottle.StopWanderIntervalMax;

		[Unsaved]
		private int _idleThrottleStopWanderPeopleMin = SettingDefaults.IdleThrottle.StopWanderPeopleMin;

		[Unsaved]
		private int _idleThrottleStopWanderPeopleMax = SettingDefaults.IdleThrottle.StopWanderPeopleMax;

		/// <summary>
		/// Extends the vanilla stat caching system to include <see cref="StatDefOf.ComfyTemperatureMin"/>,
		/// <see cref="StatDefOf.ComfyTemperatureMax"/>, and <see cref="StatDefOf.FilthRate"/>.
		/// Comfortable Temperature is updated every 120 ticks (and invalidated on apparel and hediff
		/// changes). Filth Rate is updated every 180 ticks.
		/// </summary>
		/// <remarks>
		/// This option also supplies the interval for <see cref="StatDefOf.MaxNutrition"/>,
		/// <see cref="StatDefOf.EnergyShieldEnergyMax"/> and <see cref="StatDefOf.EnergyShieldRechargeRate"/>
		/// through <see cref="Helpers.StatIntervalTable"/>, and for
		/// <see cref="StatDefOf.PainShockThreshold"/> at its single call site. The shield pair is read
		/// once per active shield per tick from <c>CompShield.CompTick</c> and neither is cacheable in
		/// vanilla, so that entry is what pays for the window. It is multiplayer-incompatible because the
		/// temporary cache is filled by whichever caller reads the stat first, and a UI read on one
		/// client would then hand that client a different value for the rest of the window.
		/// </remarks>
		/// <seealso cref="Patches.MultiTargets_ComfortableTemperature"/>
		/// <seealso cref="Patches.MultiTargets_FilthRate"/>
		/// <seealso cref="Patches.RimWorld_Pawn_ApparelTracker_Notify_ApparelChanged"/>
		/// <seealso cref="Patches.RimWorld_StatWorker_GetValue_IntervalCache"/>
		/// <seealso cref="Patches.Verse_HediffSet_DirtyCache"/>
		/// <seealso cref="Patches.Verse_Pawn_HealthTracker_InPainShock"/>
		public OptimizationOption OptStatCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.StatCache",
			Desc = "YaOpt.Setting.Option.StatCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
			Flags = OptimizationFlags.MultiplayerIncompatible
		};

		/// <summary>
		/// Reuses the food need's <see cref="Need_Food.MaxLevel"/>, frozen state and post-deduction
		/// category within one interval update.
		/// </summary>
		/// <remarks>
		/// <see cref="Need_Food.NeedInterval"/> reads the same stat and category values several times
		/// in one synchronous update. The transpiler caches them in locals for that update only,
		/// keeps the post-deduction <c>CurCategory</c> shared by both starving checks, and leaves the
		/// <see cref="Need.CurLevel"/> setter and its mod hooks intact.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_Need_Food_NeedInterval_LocalHoist"/>
		public OptimizationOption OptFoodNeedLocalHoist { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FoodNeedLocalHoist",
			Desc = "YaOpt.Setting.Option.FoodNeedLocalHoist.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.NeedsAndMood
		};

		/// <summary>
		/// Caches <see cref="StatDefOf.GlobalLearningFactor"/> through the vanilla temporary stat cache
		/// for 120 ticks.
		/// </summary>
		/// <remarks>
		/// Every <see cref="SkillRecord.LearnRateFactor"/> call evaluates the full stat pipeline, even
		/// though the value changes only with genes, hediffs, traits, apparel, equipment or ideo state.
		/// An XML patch marks the stat cacheable and the patch supplies the 120-tick interval. Recent
		/// changes may take up to 120 ticks (about two seconds) to affect learning speed.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_StatWorker_GetValue_IntervalCache"/>
		/// <seealso cref="Patches.Xml.PatchOperationSettingGate"/>
		public OptimizationOption OptLearningStatCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.LearningStatCache",
			Desc = "YaOpt.Setting.Option.LearningStatCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
			Flags = OptimizationFlags.MultiplayerIncompatible,
		};

		/// <summary>
		/// Caches <see cref="StatDefOf.ImmunityGainSpeed"/> through the vanilla temporary stat cache
		/// for 60 ticks.
		/// </summary>
		/// <remarks>
		/// <see cref="ImmunityRecord.ImmunityChangePerTick"/> evaluates the full stat pipeline for
		/// every immunity record on every health interval. Food, rest, bed, resting and age changes
		/// may take up to 60 ticks to affect immunity gain. An XML patch marks the stat cacheable.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_StatWorker_GetValue_IntervalCache"/>
		/// <seealso cref="Patches.Xml.PatchOperationSettingGate"/>
		public OptimizationOption OptImmunityStatCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ImmunityStatCache",
			Desc = "YaOpt.Setting.Option.ImmunityStatCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
			Flags = OptimizationFlags.MultiplayerIncompatible,
		};

		/// <summary>
		/// Extends the vanilla <see cref="StatDefOf.MentalBreakThreshold"/> temporary cache from
		/// 5 ticks to 120 ticks at the mental-breaker threshold getters.
		/// </summary>
		/// <remarks>
		/// The colonist bar reads these thresholds every frame even though the stat rarely changes.
		/// Trait, gene or hediff changes can take up to 120 ticks (about two seconds) to appear.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_StatWorker_GetValue_IntervalCache"/>
		public OptimizationOption OptMentalBreakThresholdStatCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.MentalBreakThresholdStatCache",
			Desc = "YaOpt.Setting.Option.MentalBreakThresholdStatCache.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
			Flags = OptimizationFlags.MultiplayerIncompatible,
		};

		/// <summary>
		/// Caches <see cref="StatDefOf.Nutrition"/> for 20 ticks inside
		/// <see cref="FoodUtility.NutritionForEater"/>.
		/// </summary>
		/// <remarks>
		/// Every AI food search evaluates each candidate food's Nutrition through
		/// <see cref="FoodUtility.NutritionForEater"/>, and vanilla re-runs the full stat pipeline
		/// every time. Nutrition is already cacheable in vanilla, so this only supplies the interval.
		/// The eater's <see cref="StatDefOf.RawNutritionFactor"/> lookup is left uncached. A dynamic
		/// nutrition change may take up to 20 ticks to affect food choice.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_FoodUtility_NutritionForEater"/>
		public OptimizationOption OptNutritionStatCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.NutritionStatCache",
			Desc = "YaOpt.Setting.Option.NutritionStatCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
		};

		/// <summary>
		/// Replaces <c>Enum.HasFlag</c> on <see cref="RimWorld.FoodTypeFlags"/> with a bit test.
		/// </summary>
		/// <remarks>
		/// <c>HasFlag</c> takes an <see cref="System.Enum"/>, so both the receiver and the argument
		/// are boxed - two 24-byte allocations per call. An optimized JIT folds the pattern into
		/// <c>(x &amp; flag) == flag</c> and drops the boxes, but code that stays in tier 0 (including
		/// method bodies rewritten by another mod's transpiler) keeps allocating. The rewrite is the
		/// exact definition of <c>HasFlag</c> and applies to the three <see cref="Verse.ThingDef"/>
		/// food-type getters and to <see cref="FoodUtility.GetFoodKind(ThingDef)"/>.
		/// </remarks>
		/// <seealso cref="Patches.MultiTargets_EnumHasFlag"/>
		public OptimizationOption OptEnumHasFlagBitTest { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.EnumHasFlagBitTest",
			Desc = "YaOpt.Setting.Option.EnumHasFlagBitTest.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
		};

		/// <summary>
		/// Searches plant food by region expansion instead of scoring every plant on the map.
		/// </summary>
		/// <remarks>
		/// When the eater's <see cref="RimWorld.FoodTypeFlags"/> includes <c>Plant</c> or <c>Tree</c>,
		/// vanilla scans the whole map as one flat list and calls
		/// <see cref="FoodUtility.FoodOptimality"/> on every candidate before the validator can
		/// reject it, so a grass-covered map costs thousands of thought evaluations per food search
		/// and per hungry pawn. Plants carry no rot or ingredient comps and vanilla's optimality
		/// ignores nutrition, so the nearest reachable plant scores the same as the flat scan's
		/// answer. Only modded plant defs with per-def optimality offsets, trait ingestible
		/// modifiers or ideo thoughts can differ, plus the tie-break between equal scores.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_FoodUtility_BestFoodSourceOnMap_PlantBfs"/>
		/// <seealso cref="Helpers.FoodPlantSearchHelper"/>
		public OptimizationOption OptFoodPlantSearchBfs { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FoodPlantSearchBfs",
			Desc = "YaOpt.Setting.Option.FoodPlantSearchBfs.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
		};

		/// <summary>
		/// Evaluates a job driver's fail and end conditions periodically instead of every tick.
		/// </summary>
		/// <remarks>
		/// <c>JobDriver.CheckCurrentToilEndOrFail</c> is the largest execution-side cost: almost every
		/// evaluation confirms that the job may continue, and the conditions read configuration state
		/// that does not change between ticks. Sampling them at a bounded interval removes most of that
		/// work without touching the driver body, toil counters, tick actions or interval actions. The
		/// delay is at most 8 ticks, is 1 for drafted, mental-state, combat and ingestion jobs, and is
		/// a fixed function of the job def and toil shape, so a failing condition can end a job a few
		/// ticks late but never hangs it and never depends on where the camera is.
		/// </remarks>
		/// <seealso cref="Patches.Verse_AI_JobDriver_CheckCurrentToilEndOrFail"/>
		/// <seealso cref="Patches.Verse_AI_JobDriver_TryActuallyStartNextToil_ConditionCadence"/>
		/// <seealso cref="Helpers.DriverConditionCadence"/>
		public OptimizationOption OptDriverConditionCadence { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.DriverConditionCadence",
			Desc = "YaOpt.Setting.Option.DriverConditionCadence.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnJobs,
			Flags = OptimizationFlags.MultiplayerIncompatible
		};

		/// <summary>
		/// Reuses one local <see cref="Verse.AI.Toil"/> across the repeated <c>CurToil</c> getter
		/// calls in <see cref="Verse.AI.JobDriver.DriverTick"/>.
		/// </summary>
		/// <remarks>
		/// Vanilla reads the current toil through <c>get_CurToil()</c> eleven times per tick: the
		/// null check, the refresh after the end/fail check, the three complete-mode branches, the
		/// pre-tick action list, the loop, and the tick action. The rewrite keeps the existing local
		/// toil slot and only reloads the real getter where a callback could have switched toil or job:
		/// right after <c>CheckCurrentToilEndOrFail</c>, and again after every pre-tick action. Job
		/// change detection, branch order and all callbacks run exactly as vanilla. If the method body
		/// does not match the expected shape, the vanilla body is kept for this session.
		/// </remarks>
		/// <seealso cref="Patches.Verse_AI_JobDriver_DriverTick_ReuseCurToil"/>
		public OptimizationOption OptDriverTickToilReuse { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.DriverTickToilReuse",
			Desc = "YaOpt.Setting.Option.DriverTickToilReuse.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnJobs
		};

		/// <summary>
		/// Skips re-scanning a growing settable (grow zone or plant-grower building) for a short window
		/// after a full scan found no work.
		/// </summary>
		/// <remarks>
		/// Vanilla enumerates every planted cell on every grower's work scan and runs the full per-cell
		/// job check, which queries room and temperature even for cells that are simply occupied by the
		/// wanted crop. When a scan of a settable finds nothing, the settable is skipped for a window:
		/// the harvest window is derived from the plants' growth so it never outlasts the first
		/// maturity, while the sow window is a fixed delay that also batches replanting. All windows
		/// are capped at one game minute, only pawns able to do the work may extend them, and
		/// player-forced work clears them immediately.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_WorkGiver_Grower_ExtraRequirements"/>
		/// <seealso cref="Patches.RimWorld_WorkGiver_GrowerSow_ExtraRequirements"/>
		/// <seealso cref="Helpers.GrowerScanThrottle"/>
		public OptimizationOption OptGrowerScanThrottle { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.GrowerScanThrottle",
			Desc = "YaOpt.Setting.Option.GrowerScanThrottle.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnJobs,
			FuncPostDraw = SettingsPanel.GrowerScanThrottlePostDraw,
			FuncReset = SettingDefaults.GrowerScanThrottle.Reset,
			FuncExposeData = (settings) =>
			{
				var ticks = settings.GrowerSowThrottleTicks;
				Scribe_Values.Look(ref ticks, "OptGrowerScanThrottle_SowTicks",
					SettingDefaults.GrowerScanThrottle.SowTicks);
				settings.GrowerSowThrottleTicks = ticks;
			}
		};

		/// <summary>
		/// Sow throttle window in ticks, which also sets how long empty cells wait before replanting.
		/// <c>0</c> disables the sow throttle. Larger values batch replanting and re-align the next
		/// batch's maturity at the cost of slower filling.
		/// </summary>
		public int GrowerSowThrottleTicks
		{
			get => _growerSowThrottleTicks;
			set => _growerSowThrottleTicks = Mathf.Clamp(value, 0, 3600);
		}

		[Unsaved]
		private int _growerSowThrottleTicks = SettingDefaults.GrowerScanThrottle.SowTicks;

		/// <summary>
		/// Makes VQE's drone-reactivation giver use its own global standby-building list in the
		/// automatic work scan instead of first searching every artificial building in nearby regions.
		/// </summary>
		/// <remarks>
		/// Only <c>WorkGiver_Scanner.Prioritized</c> is changed for the exact mod giver type. Vanilla
		/// still performs the reachability, reservation, forbidden, faction and designation checks.
		/// Forced and emergency targeted work does not read this property.
		/// </remarks>
		/// <seealso cref="Patches.Compatibility.DroneFactory.DroneFactory_ReactivateDrone_GlobalSearch"/>
		public OptimizationOption OptVqeReactivateDroneGlobalSearch { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.VqeReactivateDroneGlobalSearch",
			Desc = "YaOpt.Setting.Option.VqeReactivateDroneGlobalSearch.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ModIntegration,
			FuncShow = (_) => YaOptGlobal.HasType(
				"VanillaQuestsExpandedDroneFactory.WorkGiver_ReactivateDrone")
		};

		/// <summary>
		/// Makes Exosuit's module and repair-at-gantry givers use their own global maintenance-bay
		/// list in the automatic work scan instead of first searching every artificial building in
		/// nearby regions.
		/// </summary>
		/// <remarks>
		/// The exact two mod giver types are gated in the postfix because they currently inherit the
		/// patched getter from <c>WorkGiver_Scanner</c>. All original bay-state, ammunition,
		/// reachability and reservation checks remain intact.
		/// </remarks>
		/// <seealso cref="Patches.Compatibility.Exosuit.Exosuit_GantryWork_GlobalSearch"/>
		public OptimizationOption OptExosuitGantryGlobalSearch { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ExosuitGantryGlobalSearch",
			Desc = "YaOpt.Setting.Option.ExosuitGantryGlobalSearch.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ModIntegration,
			FuncShow = (_) => YaOptGlobal.HasType("Exosuit.WorkGiver_ModuleAtGantry") ||
				YaOptGlobal.HasType("Exosuit.WorkGiver_RepairAtGantry")
		};

		/// <summary>
		/// Makes Automatic Subcore Scanning's work givers iterate a maintained per-map index of
		/// scanners instead of every player building on each work scan.
		/// </summary>
		/// <remarks>
		/// <c>FindScannerUtils.FindValidAndReadyEnterables</c> walks
		/// <c>ListerBuildings.allBuildingsColonist</c> and calls
		/// <c>TryGetComp&lt;CompBuildingEnterableAutoload&gt;</c> for every building. Every idle colonist
		/// with Basic work runs the enter-scanner work giver, so the cost grows with the colony's
		/// building count even when there is no scanner at all. The index is built from the same list
		/// in the same order and kept current through <c>ListerBuildings.Add/Remove</c>; the mod's own
		/// readiness and acceptance predicates and the returned candidate order are preserved.
		/// </remarks>
		/// <seealso cref="Patches.Compatibility.AutomaticSubcoreScanning.AutomaticSubcoreScanning_FindScannerUtils_FindValidAndReadyEnterables"/>
		/// <seealso cref="Helpers.AutoSubcoreScannerIndex"/>
		public OptimizationOption OptAutoSubcoreScannerIndex { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.AutoSubcoreScannerIndex",
			Desc = "YaOpt.Setting.Option.AutoSubcoreScannerIndex.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.AutoSubcoreScannerIndex.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ModIntegration,
			FuncShow = (_) => YaOptGlobal.HasType(
				"Lomzie.AutomaticSubcoreScanning.AI.FindScannerUtils")
		};

		/// <summary>
		/// Indexes <see cref="DrugPolicy"/> entry lookups and reuses the scheduled-drug job givers'
		/// priorities within one tick.
		/// </summary>
		/// <remarks>
		/// <see cref="DrugPolicy"/>'s <see cref="ThingDef"/> indexer is a linear scan. The two
		/// scheduled-drug job givers ask it for every policy entry, and
		/// <c>ShouldTryToTakeScheduledNow</c> asks again inside <c>AllowedToTakeScheduledEver</c>, so
		/// a policy with many drug defs is quadratic in its entry count. The index is validated
		/// against the policy on every hit, so policy edits take effect immediately; only the
		/// priority result is held for a tick.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_DrugPolicy_Item"/>
		/// <seealso cref="Patches.RimWorld_JobGiver_TakeDrugsForDrugPolicy_GetPriority"/>
		/// <seealso cref="Patches.RimWorld_JobGiver_MoveDrugsToInventory_GetPriority"/>
		/// <seealso cref="Helpers.DrugPolicyIndexCache"/>
		/// <seealso cref="Helpers.DrugJobGiverPriorityCache"/>
		public OptimizationOption OptDrugPolicyCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.DrugPolicyCache",
			Desc = "YaOpt.Setting.Option.DrugPolicyCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
		};

		/// <summary>
		/// Reuses <c>Pawn_DrugPolicyTracker.ShouldTryToTakeScheduledNow</c> within one tick.
		/// </summary>
		/// <remarks>
		/// The scheduled-drug job giver evaluates every policy entry once for its priority and again
		/// when it builds the job, and each evaluation allocates a closure for <c>List.Find</c>. The
		/// cached result is dropped when a drug is ingested or a suspension ends, and is not cached
		/// while paused so a drug policy edit cannot be outlived.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_Pawn_DrugPolicyTracker_ShouldTryToTakeScheduledNow"/>
		/// <seealso cref="Patches.MultiTargets_DrugTakeRecordNotifications"/>
		/// <seealso cref="Helpers.DrugScheduledEvalCache"/>
		public OptimizationOption OptDrugScheduleCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.DrugScheduleCache",
			Desc = "YaOpt.Setting.Option.DrugScheduleCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
		};

		/// <summary>
		/// Reuses a whitelisted <see cref="Verse.AI.ThinkNode_PrioritySorter"/> child's priority within one
		/// selection pass instead of recomputing the remaining children after every failure.
		/// </summary>
		/// <remarks>
		/// An idle pawn with fourteen children performs about a hundred <c>GetPriority</c> calls per
		/// job search in vanilla. Only the base <see cref="ThinkNode.GetPriority"/> implementation and
		/// unpatched getters of exact vanilla whitelist types are cached; modded, subclassed, overridden
		/// and foreign-patched getters are recomputed every round as in vanilla. The snapshot preserves
		/// the randomised insertion order, the first-strict-maximum tie break and the per-child exception
		/// handling. A foreign transpiler on the method is detected as a conflict, because a replacement
		/// prefix bypasses it.
		/// </remarks>
		/// <seealso cref="Patches.Verse_AI_ThinkNode_PrioritySorter_TryIssueJobPackage"/>
		public OptimizationOption OptPrioritySorterSnapshot { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PrioritySorterSnapshot",
			Desc = "YaOpt.Setting.Option.PrioritySorterSnapshot.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnJobs,
		};

		/// <summary>
		/// Answers <c>Pawn.WorkTagIsDisabled(WorkTags.None)</c> as false without rebuilding
		/// <c>CombinedDisabledWorkTags</c>.
		/// </summary>
		/// <remarks>
		/// The tag getter is not cached: it walks the hediffs and their stages, the ideoligion role, the
		/// royal titles and every part of every ongoing quest. The answer for an empty tag set is false for
		/// any input, and <c>WorkGiverDef.workTags</c> defaults to empty, so one work scan pays that walk
		/// twice per work giver for nothing. Every call that does carry a tag is unaffected.
		/// </remarks>
		/// <seealso cref="Patches.Verse_Pawn_WorkTagIsDisabled"/>
		public OptimizationOption OptWorkTagNoneShortcut { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.WorkTagNoneShortcut",
			Desc = "YaOpt.Setting.Option.WorkTagNoneShortcut.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnJobs,
		};

		/// <summary>
		/// Skips a second situational thought rebuild in the same tick.
		/// </summary>
		/// <remarks>
		/// <see cref="Need_Mood.NeedInterval"/> can rebuild thoughts once through
		/// <c>CurInstantLevel</c> and immediately again through <c>SituationalThoughtInterval</c>.
		/// The second rebuild sees the same data unless something set <c>thoughtsDirty</c> in between,
		/// so it is skipped. Sleeping pawns and pawns whose instant mood was already evaluated this
		/// tick only take the second path and are unaffected.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_SituationalThoughtHandler_UpdateAllMoodThoughts"/>
		/// <seealso cref="Helpers.ThoughtUpdateCache"/>
		public OptimizationOption OptMoodThoughtDedup { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.MoodThoughtDedup",
			Desc = "YaOpt.Setting.Option.MoodThoughtDedup.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.NeedsAndMood,
		};

		/// <summary>
		/// Evaluates the total mood offset from one thought pass instead of rescanning the whole
		/// thought list once per distinct group.
		/// </summary>
		/// <remarks>
		/// <c>ThoughtHandler.TotalMoodOffset</c> builds the mood thought list, groups it, then rebuilds
		/// the whole list and re-evaluates every thought's offset for each group. The replacement keeps
		/// one list and one offset per thought, preserves the pairwise <c>GroupsWith</c> direction,
		/// first-occurrence group order and vanilla weighted formula, and falls back to the original
		/// implementation when the method shape or a modded thought hook makes the shortcut unsafe.
		/// </remarks>
		/// <seealso cref="Prepatch.PrepatcherFreePatches"/>
		/// <seealso cref="Helpers.MoodTotalOffsetHelper"/>
		public OptimizationOption OptMoodTotalOffsetFastPath { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.MoodTotalOffsetFastPath",
			Desc = "YaOpt.Setting.Option.MoodTotalOffsetFastPath.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.NeedsAndMood,
		};

		/// <summary>
		/// Reuses the opinion evaluated while picking the pawn's most-liked love partner, instead of
		/// recomputing the winner's opinion a second time in the lover thought.
		/// </summary>
		/// <remarks>
		/// <c>Thought_OpinionOfMyLover.BaseMoodOffset</c> asks the utility to select the partner, which
		/// scores every candidate with <c>OpinionOf</c>, then calls <c>OpinionOf</c> on the winner again;
		/// the worker's <c>CurrentStateInternal</c> repeats the same redundant recomputation. The reuse
		/// path keeps the winner's opinion from the selection loop and applies the same mood formula and
		/// visibility checks. The selected partner and its opinion live in local variables for one method
		/// body, so nothing crosses ticks, calls or threads; a foreign patch on the entry methods or the
		/// bypassed selection utility closes the fast path back to the vanilla chain.
		/// </remarks>
		/// <seealso cref="Prepatch.PrepatcherFreePatches"/>
		/// <seealso cref="Helpers.LoverOpinionReuseHelper"/>
		public OptimizationOption OptLoverOpinionReuse { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.LoverOpinionReuse",
			Desc = "YaOpt.Setting.Option.LoverOpinionReuse.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.NeedsAndMood,
		};

		/// <summary>
		/// Caches <see cref="GenLocalDate"/> lookups for the remainder of the current tick, per map.
		/// </summary>
		/// <remarks>
		/// Each lookup ends in <c>Find.WorldGrid.LongLatOf</c>, which rebuilds the tile centre from the
		/// planet mesh on every call and is not cached in 1.7. <c>SkyManager</c>, <c>WeatherWorker</c> and
		/// <c>GenCelestial</c> ask for the same map's date a dozen times per tick.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_GenLocalDate_DayPercent_Map"/>
		/// <seealso cref="Patches.RimWorld_GenLocalDate_DayTick_Map"/>
		public OptimizationOption OptLocalDateCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.LocalDateCache",
			Desc = "YaOpt.Setting.Option.LocalDateCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.MapAndWorld
		};

		/// <summary>
		/// Caches <see cref="RecipeDef.AllRecipeUsers"/> until the def list or the recipe's own user list
		/// changes.
		/// </summary>
		/// <seealso cref="Patches.Verse_RecipeDef_AllRecipeUsers"/>
		public OptimizationOption OptRecipeUsersCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.RecipeUsersCache",
			Desc = "YaOpt.Setting.Option.RecipeUsersCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches
		};

		/// <summary>
		/// Builds one reverse index for the def-wide recipe and research lookups once defs are
		/// loaded, so <see cref="ThingDef.AllRecipes"/>, <see cref="RecipeDef.AllRecipeUsers"/>,
		/// <see cref="ResearchProjectDef.UnlockedDefs"/> and the research prerequisite helpers stop
		/// rescanning the whole def database.
		/// </summary>
		/// <remarks>
		/// The index is built before the first <c>[StaticConstructorOnStartup]</c> constructor, so
		/// mods that query these lists during startup also benefit. Vanilla's own per-def recipe caches
		/// are filled from the index on first access during that pass (a short-lived prefix), then the
		/// prefix is removed and the remaining caches are filled once the pass is over; the index is
		/// dropped when play data is torn down.
		/// </remarks>
		/// <seealso cref="Helpers.DefLookupIndex"/>
		/// <seealso cref="Patches.Early.Verse_ThingDef_AllRecipes_Index"/>
		/// <seealso cref="Patches.Early.Verse_RecipeDef_AllRecipeUsers_Index"/>
		/// <seealso cref="Patches.Early.Verse_ResearchPrerequisitesUtility_ComputeResearchPrerequisites"/>
		public OptimizationOption OptDefLookupCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.DefLookupCache",
			Desc = "YaOpt.Setting.Option.DefLookupCache.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.DefLookupCache.Compatibility",
			SubCategory = OptimizationSubCategory.Startup,
			Category = OptimizationCategory.Misc,
		};

		/// <summary>
		/// Builds each biome's wild animal list and commonality tables in one pass after defs load.
		/// </summary>
		/// <remarks>
		/// Vanilla scans every <see cref="PawnKindDef"/> on each <see cref="BiomeDef.AllWildAnimals"/>
		/// access and lazily builds the commonality dictionaries with <c>Dictionary.Add</c>, which
		/// throws and leaves the table half filled when a kind is listed twice.
		/// </remarks>
		/// <seealso cref="Helpers.BiomeAnimalIndex"/>
		/// <seealso cref="Patches.Early.Verse_BiomeDef_AllWildAnimals"/>
		public OptimizationOption OptBiomeAnimalIndex { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.BiomeAnimalIndex",
			Desc = "YaOpt.Setting.Option.BiomeAnimalIndex.Desc",
			SubCategory = OptimizationSubCategory.Startup,
			Category = OptimizationCategory.Misc,
		};

		/// <summary>
		/// Persists GiddyUp's session-only draw-offset cache across launches.
		/// </summary>
		/// <seealso cref="Helpers.GiddyUpOffsetCache"/>
		/// <seealso cref="Patches.Early.GiddyUp_Setup_ProcessPawnKinds"/>
		public OptimizationOption OptGiddyUpOffsetCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.GiddyUpOffsetCache",
			Desc = "YaOpt.Setting.Option.GiddyUpOffsetCache.Desc",
			SubCategory = OptimizationSubCategory.Startup,
			Category = OptimizationCategory.Misc,
			FuncShow = (_) => YaOptGlobal.HasType("GiddyUp.Setup"),
		};

		/// <summary>
		/// Replaces Exosuit's full-document XML class rename with a value-only walk.
		/// </summary>
		/// <seealso cref="Helpers.ExosuitXmlBackCompatFast"/>
		/// <seealso cref="Patches.Early.Exosuit_XmlBackCompat_ApplyWorker"/>
		public OptimizationOption OptExosuitXmlFast { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ExosuitXmlFast",
			Desc = "YaOpt.Setting.Option.ExosuitXmlFast.Desc",
			SubCategory = OptimizationSubCategory.Startup,
			Category = OptimizationCategory.Misc,
			FuncShow = (_) => YaOptGlobal.HasType("Exosuit.XmlBackCompat"),
		};

		/// <summary>
		/// Rebuilds the unified document's top-level def list once instead of swapping each inherited
		/// def in place.
		/// </summary>
		/// <remarks>
		/// PostInheritanceOperation's pass calls <c>InsertAfter</c> and <c>RemoveChild</c> per
		/// inherited def. Both walk the parent's singly linked child list through
		/// <c>PreviousSibling</c>, so the pass is O(n²); this option produces the same list in one
		/// remove-all/append-all pass instead.
		/// </remarks>
		/// <seealso cref="Helpers.PostInheritanceFastMerge"/>
		/// <seealso cref="Patches.Early.PostInheritanceOperation_PatchQueue_ApplyXmlInheritanceOnDocument"/>
		public OptimizationOption OptFastPostInheritanceMerge { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FastPostInheritanceMerge",
			Desc = "YaOpt.Setting.Option.FastPostInheritanceMerge.Desc",
			SubCategory = OptimizationSubCategory.Startup,
			Category = OptimizationCategory.Misc,
			FuncShow = (_) => YaOptGlobal.HasType("PostInheritanceOperation.PatchQueue"),
		};

		/// <summary>
		/// Removes the quadratic collision retry when <c>ThinkTreeDef.ResolveReferences</c> assigns save
		/// keys to the think node copies. Keys stay identical to vanilla.
		/// </summary>
		/// <seealso cref="Helpers.ThinkKeyAssignFastPath"/>
		/// <seealso cref="Patches.Early.Verse_ThinkTreeKeyAssigner_AssignSingleKey"/>
		public OptimizationOption OptFastThinkKeyAssign { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FastThinkKeyAssign",
			Desc = "YaOpt.Setting.Option.FastThinkKeyAssign.Desc",
			SubCategory = OptimizationSubCategory.Startup,
			Category = OptimizationCategory.Misc,
		};

		/// <summary>
		/// Memoises <see cref="ThingDef.BaseMass"/>, <see cref="ThingDef.BaseFlammability"/> and
		/// <see cref="ThingDef.BaseMaxHitPoints"/>.
		/// </summary>
		/// <seealso cref="Patches.Verse_ThingDef_BaseMass"/>
		/// <seealso cref="Patches.Verse_ThingDef_BaseFlammability"/>
		/// <seealso cref="Patches.Verse_ThingDef_BaseMaxHitPoints"/>
		public OptimizationOption OptThingDefBaseStatCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ThingDefBaseStatCache",
			Desc = "YaOpt.Setting.Option.ThingDefBaseStatCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches
		};

		/// <summary>
		/// Memoises terrain <see cref="StatDefOf.Beauty"/> and <see cref="StatDefOf.BeautyOutdoors"/>.
		/// </summary>
		/// <remarks>
		/// <see cref="BeautyUtility.CellBeauty"/> evaluates the terrain's abstract Beauty value for
		/// every sampled cell, and abstract requests have no <see cref="Thing"/> for the vanilla
		/// <c>StatWorker</c> caches to key on. Terrain defs are immutable during play, so the values
		/// are cached per <see cref="TerrainDef"/>. A mod that rewrites terrain stat bases at runtime
		/// needs a reload or this option disabled.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_StatWorker_GetValueAbstract_TerrainBeautyCache"/>
		/// <seealso cref="Helpers.TerrainBeautyCache"/>
		public OptimizationOption OptTerrainBeautyCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.TerrainBeautyCache",
			Desc = "YaOpt.Setting.Option.TerrainBeautyCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches
		};

		/// <summary>
		/// Replaces <see cref="BeautyUtility.AverageBeautyPerceptible"/> with a single pass over
		/// precomputed def-level tables.
		/// </summary>
		/// <remarks>
		/// Every call samples 241 cells, resolves a room twice per cell and evaluates the full
		/// <c>StatWorker</c> pipeline for every beauty-relevant thing, because neither <c>Beauty</c>
		/// stat is immutable or cacheable and the default <c>GetStatValue</c> call passes
		/// <c>cacheStaleAfterTicks = -1</c>. The rewrite keeps the sampling and the arithmetic and
		/// removes the repeated work, so results are unchanged.
		/// <para/>
		/// Off by default because it replaces the method body: another mod's patch on
		/// <c>AverageBeautyPerceptible</c> would be bypassed. <see cref="Helpers.PatchConflictDetector"/>
		/// lowers the default automatically when such a patch is present.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_BeautyUtility_AverageBeautyPerceptible"/>
		/// <seealso cref="Helpers.BeautyFastPath"/>
		public OptimizationOption OptBeautyFastPath { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.BeautyFastPath",
			Desc = "YaOpt.Setting.Option.BeautyFastPath.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.BeautyFastPath.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
			Default = false,
			FuncPostDraw = SettingsPanel.BeautyFastPathPostDraw
		};

		/// <summary>
		/// Replaces the <see cref="StatDefOf.DeteriorationRate"/> lookup inside
		/// <see cref="SteadyEnvironmentEffects.TryDoDeteriorate"/> with a table-driven calculation.
		/// </summary>
		/// <remarks>
		/// Steady effects visit each cell about 36 times per game day and run the full stat pipeline for
		/// every non-filth thing in every cell with a room, because the stat is neither immutable nor
		/// cacheable. The rewrite reproduces the same rate, keeps the vanilla chance and damage, and
		/// only replaces the repeated stat computation. The corpse's worn apparel recursion is kept,
		/// and multi-cell defs fall back to the vanilla stat lookup for exact position semantics.
		/// <para/>
		/// Off by default because it replaces the method body: another mod's patch on
		/// <c>TryDoDeteriorate</c> would be bypassed. <see cref="Helpers.PatchConflictDetector"/>
		/// lowers the default automatically when such a patch is present.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_SteadyEnvironmentEffects_TryDoDeteriorate"/>
		/// <seealso cref="Helpers.DeteriorationFastPath"/>
		public OptimizationOption OptDeteriorationFastPath { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.DeteriorationFastPath",
			Desc = "YaOpt.Setting.Option.DeteriorationFastPath.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.DeteriorationFastPath.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
			Default = false,
			FuncPostDraw = SettingsPanel.DeteriorationFastPathPostDraw
		};

		/// <summary>
		/// Skips the rebuild of <c>WorldPawns.AllPawnsAlive</c> and <c>WorldPawns.AllPawnsAliveOrDead</c>
		/// while the backing pawn sets are unchanged.
		/// </summary>
		/// <remarks>
		/// Vanilla clears the result list and bulk-copies both backing <see cref="HashSet{T}"/>s into it
		/// on every access. The patch returns vanilla's own result field, so callers see the same list
		/// identity and no extra memory is retained.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_Planet_WorldPawns_AllPawnsAlive"/>
		public OptimizationOption OptWorldPawnsListCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.WorldPawnsListCache",
			Desc = "YaOpt.Setting.Option.WorldPawnsListCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms
		};

		/// <summary>
		/// Caches <c>ThingFilter.AllStorableThingDefs</c>, a LINQ scan over the whole thing def database
		/// that <c>SetAllowAll</c> enumerates whenever a storage filter is reset.
		/// </summary>
		/// <seealso cref="Patches.Verse_ThingFilter_AllStorableThingDefs"/>
		public OptimizationOption OptStorableDefsCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.StorableDefsCache",
			Desc = "YaOpt.Setting.Option.StorableDefsCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches
		};

		/// <summary>
		/// Caches <see cref="Room.ContainedAndAdjacentThings"/> until a region of the room or one of
		/// its thing lists changes.
		/// </summary>
		/// <remarks>
		/// Vanilla rebuilds the list, and de-duplicates it through a <see cref="HashSet{T}"/>, on every
		/// access. One room stats recompute reads it a dozen times through the stat and role workers.
		/// The cached contents are copied back into vanilla's own list, so callers see the same object
		/// and the same ordering.
		/// </remarks>
		/// <seealso cref="Patches.Verse_Room_ContainedAndAdjacentThings_Cache"/>
		public OptimizationOption OptRoomThingsCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.RoomThingsCache",
			Desc = "YaOpt.Setting.Option.RoomThingsCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms,
		};

		/// <summary>
		/// Schedules alert recalculations by their measured cost instead of the fixed 24-frame stride.
		/// </summary>
		/// <remarks>
		/// Vanilla recalculates every alert on a 24-frame stride, so an alert whose <c>GetReport()</c>
		/// walks the whole map pays that cost 2.5 times per second. This option measures each alert and
		/// stretches only the expensive ones: cheap alerts keep the vanilla cadence, expensive ones are
		/// retried every few seconds up to once per 5 seconds, and <c>AlertPriority.Critical</c> alerts
		/// are never delayed. The first few seconds after a game loads are an exploration window per
		/// alert. The quest, precept, scenario and action-delay alert blocks are not throttled.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_AlertsReadout_AlertsReadoutUpdate"/>
		/// <seealso cref="Helpers.AlertThrottleHelper"/>
		public OptimizationOption OptAlertThrottle { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.AlertThrottle",
			Desc = "YaOpt.Setting.Option.AlertThrottle.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.AlertThrottle.Compatibility",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Interface,
		};

		/// <summary>Limits every alert, including Critical alerts, to one recalculation every 60 frames.</summary>
		public OptimizationOption OptAlertGlobalThrottle { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.AlertGlobalThrottle",
			Desc = "YaOpt.Setting.Option.AlertGlobalThrottle.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.AlertGlobalThrottle.Compatibility",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Interface,
			Default = false
		};

		/// <summary>
		/// Limits how often a room recomputes its stats and role after something inside it changed.
		/// </summary>
		/// <remarks>
		/// Vanilla recomputes whenever the room is read while <c>statsAndRoleDirty</c> is set, and that
		/// flag is raised by every non-pawn thing spawned or despawned in the room. Each recompute runs
		/// every room stat and room role worker, several of which walk all cells of the room. Reads
		/// return the previous values for up to <see cref="Helpers.RoomContentCache.StatsUpdateInterval"/>
		/// ticks instead.
		/// </remarks>
		/// <seealso cref="Patches.Verse_Room_Role_Throttle"/>
		/// <seealso cref="Patches.Verse_Room_GetStat_Throttle"/>
		public OptimizationOption OptRoomStatsThrottle { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.RoomStatsThrottle",
			Desc = "YaOpt.Setting.Option.RoomStatsThrottle.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.RoomStatsThrottle.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms,
		};

		/// <summary>
		/// Caches the pawn-state half of <see cref="StatDefOf.MoveSpeed"/> for 120 ticks and re-derives the
		/// half that changes per cell on every call.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Vanilla evaluates the whole stat once per cell walked - <see cref="Pawn.TicksPerMove"/> is read
		/// from <c>EnterCell</c> - even though only the ground glow, the roof and weather factor and the
		/// revenant curve vary between two cells. <see cref="Helpers.MoveSpeedFastPath"/> keeps the result
		/// of <c>GetValueUnfinalized</c> per pawn and still runs <c>FinalizeValue</c> on every call, so no
		/// stat part is frozen and the number is exactly vanilla's.
		/// </para>
		/// <para>
		/// MoveSpeed stays <c>cacheable = false</c> on purpose: no reader supplies an interval for it, so a
		/// temporary cache would only ever be written by the fallback calls - an unspawned pawn or a
		/// revenant - and never read back. This option therefore does not use
		/// <see cref="Helpers.StatIntervalTable"/> at all, and it stays separate from
		/// <see cref="OptStatCache"/> because it changes movement timing while that one only touches
		/// temperature, filth and the shield stats.
		/// </para>
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_StatWorker_GetValue_MoveSpeedFastPath"/>
		/// <seealso cref="Patches.RimWorld_StatWorker_GetValue_Thing_MoveSpeedFastPath"/>
		/// <seealso cref="Patches.RimWorld_StatPart_Glow_ActiveFor"/>
		public OptimizationOption OptMoveSpeedStatCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.MoveSpeedStatCache",
			Desc = "YaOpt.Setting.Option.MoveSpeedStatCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
		};

		/// <summary>
		/// Caches <see cref="StatDefOf.PsychicEntropyMax"/> for 60 ticks at the neural heat getters.
		/// </summary>
		/// <seealso cref="Patches.MultiTargets_PsychicEntropyStatCache"/>
		public OptimizationOption OptPsychicEntropyCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PsychicEntropyCache",
			Desc = "YaOpt.Setting.Option.PsychicEntropyCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
		};

		/// <summary>
		/// Caches <see cref="GenCelestial.CelestialSunGlow(Map, int)"/> for the same map and absolute tick,
		/// below <see cref="GenCelestial.CurCelestialSunGlow"/> so postfixes on that method still run on every call.
		/// </summary>
		/// <seealso cref="Patches.RimWorld_GenCelestial_CelestialSunGlow"/>
		public OptimizationOption OptCelestialSunGlowCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.CelestialSunGlowCache",
			Desc = "YaOpt.Setting.Option.CelestialSunGlowCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.MapAndWorld
		};

		/// <summary>
		/// Memoises <see cref="RimWorld.Frame.WorkToBuild"/> by buildable def and stuff.
		/// </summary>
		/// <seealso cref="Patches.RimWorld_Frame_WorkToBuild"/>
		public OptimizationOption OptFrameWorkToBuildCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FrameWorkToBuildCache",
			Desc = "YaOpt.Setting.Option.FrameWorkToBuildCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches
		};

		/// <summary>
		/// Reuses the deterministic result of <see cref="ThingSetMaker_MarketValue"/>'s sampling for the
		/// same merged parameters and seed.
		/// </summary>
		/// <remarks>
		/// Reward and event item generation runs the same sample repeatedly: once per option to build the
		/// weighted option table and again to generate the chosen option. The sample is already wrapped
		/// in <c>Rand.PushState(seed)</c>/<c>PopState</c>, so identical parameters and seed always produce
		/// identical results and skipping the call does not advance the ambient random stream. Samples also
		/// read world state such as colonist titles and research progress, so entries expire every tick.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_ThingSetMaker_MarketValue_GeneratePossibleDefs"/>
		/// <seealso cref="Helpers.ThingSetMakerSampleCache"/>
		public OptimizationOption OptThingSetMakerSampleCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ThingSetMakerSampleCache",
			Desc = "YaOpt.Setting.Option.ThingSetMakerSampleCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ItemGeneration
		};

		/// <summary>
		/// Answers <see cref="ThingSetMaker_MarketValue"/>'s CanGenerate check from the first sampling
		/// iteration instead of running the full sample.
		/// </summary>
		/// <remarks>
		/// Option tables ask every option whether it can generate before picking one, so the full sample
		/// runs several times while only one option is actually generated. The first iteration already
		/// decides whether the result is non-empty. Automatically disabled when another mod patches the
		/// sampling members this check mirrors.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_ThingSetMaker_MarketValue_CanGenerateSub"/>
		/// <seealso cref="Helpers.ThingSetMakerCanGenerate"/>
		/// <seealso cref="Helpers.GenerationOptimizationCompat"/>
		public OptimizationOption OptThingSetMakerCanGenerateFastPath { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ThingSetMakerCanGenerateFastPath",
			Desc = "YaOpt.Setting.Option.ThingSetMakerCanGenerateFastPath.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ItemGeneration
		};

		/// <summary>
		/// Memoises the min/max/single-value callbacks of
		/// <see cref="ThingSetMakerByTotalStatUtility.GenerateDefsWithPossibleTotalValue"/> for the
		/// duration of one call.
		/// </summary>
		/// <remarks>
		/// Vanilla evaluates the same stat up to three times per candidate (median threshold, minimum
		/// value and single-item value). Only callbacks declared in the vanilla assembly are wrapped; the
		/// cache is per call and discarded afterwards, so no values are shared between generations.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_ThingSetMakerByTotalStatUtility_GenerateDefsWithPossibleTotalValue"/>
		/// <seealso cref="Helpers.GenerationStatMemo"/>
		public OptimizationOption OptThingSetMakerStatCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ThingSetMakerStatCache",
			Desc = "YaOpt.Setting.Option.ThingSetMakerStatCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ItemGeneration
		};

		/// <summary>
		/// Caches pure def-derived results used while generating items: whether a weapon material is a
		/// derp choice, the allowed stuff list of each def, and the recipe used to price a def.
		/// </summary>
		/// <remarks>
		/// All three only depend on def data and are rebuilt when a save loads. Any foreign patch on the
		/// cached methods disables that part instead of bypassing it.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_PawnWeaponGenerator_IsDerpWeapon"/>
		/// <seealso cref="Patches.RimWorld_GenStuff_AllowedStuffsFor"/>
		/// <seealso cref="Patches.RimWorld_StatWorker_MarketValue_CalculableRecipe"/>
		/// <seealso cref="Helpers.GenerationDefCaches"/>
		public OptimizationOption OptGenerationDefCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.GenerationDefCache",
			Desc = "YaOpt.Setting.Option.GenerationDefCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ItemGeneration
		};

		/// <summary>
		/// Reuses values that stay constant for the duration of one apparel or weapon generation call.
		/// </summary>
		/// <remarks>
		/// Apparel generation retries the same candidate set up to 80 times and re-runs the same
		/// material restrictions and pawn temperature stats on every attempt. Weapon selection
		/// evaluates every candidate weight twice because the IList sampler makes two passes. The memo
		/// is opened and closed by the generation methods themselves and only skips pure lookups, so
		/// the random stream and the produced gear are unchanged.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_PawnWeaponGenerator_TryGenerateWeaponFor"/>
		/// <seealso cref="Patches.RimWorld_PawnWeaponGenerator_GetCommonality"/>
		/// <seealso cref="Patches.RimWorld_PawnApparelGenerator_GenerateStartingApparelFor"/>
		/// <seealso cref="Patches.RimWorld_PawnApparelGenerator_CanUseStuff"/>
		/// <seealso cref="Patches.Verse_GenTemperature_SafeTemperatureRange"/>
		/// <seealso cref="Helpers.PawnGearSessionCaches"/>
		public OptimizationOption OptPawnGearSessionCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PawnGearSessionCache",
			Desc = "YaOpt.Setting.Option.PawnGearSessionCache.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.PawnGearSessionCache.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnGeneration
		};

		/// <summary>
		/// Enables single-threaded indexes and batching for the pawn generation pipeline.
		/// </summary>
		/// <remarks>
		/// The index path covers the required apparel index, one-pass filtered apparel weights, one-pass
		/// relation sample weights, Rosaline's birth-parent lookup and gene notification batching. Each
		/// part keeps its own fallback: unknown patches, missing methods or foreign relation chance
		/// patches disable only that part. The apparel parts additionally require
		/// <see cref="OptPawnGearRebuild"/>. No pawn generation work is moved to another thread.
		/// </remarks>
		/// <seealso cref="Helpers.PawnGenerationIndexCompat"/>
		/// <seealso cref="Helpers.PawnRelationIndex"/>
		/// <seealso cref="Helpers.GeneNotificationBatch"/>
		public OptimizationOption OptPawnGenerationIndex { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PawnGenerationIndex",
			Desc = "YaOpt.Setting.Option.PawnGenerationIndex.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.PawnGenerationIndex.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnGeneration
		};

		/// <summary>
		/// Prevents degenerate generation data from aborting the whole world-generation step.
		/// </summary>
		/// <remarks>
		/// Vanilla <c>PawnTechHediffsGenerator</c> reads <c>BaseMarketValue</c> from a null weighted
		/// pick when every candidate implant costs zero, and a null entry in
		/// <c>techHediffsRequired</c> reaches the install path. A faction leader generated after 120
		/// failed attempts is also dereferenced without a check. Any of these throws through
		/// <c>GeneratePawn</c> and makes the world generator skip the rest of the faction step. The
		/// guards keep the vanilla random stream and only skip the pathological entry.
		/// </remarks>
		/// <seealso cref="Helpers.TechHediffFallback"/>
		/// <seealso cref="Patches.RimWorld_PawnTechHediffsGenerator_GenerateTechHediffsFor"/>
		/// <seealso cref="Patches.RimWorld_PawnTechHediffsGenerator_InstallPart"/>
		/// <seealso cref="Patches.RimWorld_Faction_TryGenerateNewLeader"/>
		public OptimizationOption OptPawnGenerationFailureGuard { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PawnGenerationFailureGuard",
			Desc = "YaOpt.Setting.Option.PawnGenerationFailureGuard.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.PawnGenerationFailureGuard.Compatibility",
			Category = OptimizationCategory.Misc,
			SubCategory = OptimizationSubCategory.Stability
		};

		/// <summary>
		/// Replaces apparel and weapon generation with constructive selection instead of retrying a full
		/// random candidate set.
		/// </summary>
		/// <remarks>
		/// Apparel generation rebuilds and re-validates the whole candidate set up to 80 times; the
		/// replacement filters once, seeds torso and leg coverage and fills the budget directly. Weapon
		/// selection evaluates every candidate twice; the replacement draws from a single weighted
		/// pass. Output is no longer identical to vanilla per seed, but mutual exclusivity, budget,
		/// required items, race restrictions and naked rules are preserved. Disabled by default. With
		/// Humanoid Alien Races loaded this neutralises its pool patches and filters per race instead.
		/// Passer Race's apparel context runs before the rewrite, known gear postfixes still execute, and
		/// unknown generation patches make the option default to off.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_PawnApparelGenerator_GenerateStartingApparelFor_Rebuild"/>
		/// <seealso cref="Patches.RimWorld_PawnWeaponGenerator_TryGenerateWeaponFor_Rebuild"/>
		/// <seealso cref="Patches.Compatibility.HumanoidAlienRaces.AlienRace_PawnGearNeutralizer"/>
		/// <seealso cref="Helpers.PawnGearRebuildCompat"/>
		/// <seealso cref="Helpers.PawnGearRebuild"/>
		/// <seealso cref="Helpers.PawnGearPools"/>
		public OptimizationOption OptPawnGearRebuild { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PawnGearRebuild",
			Desc = "YaOpt.Setting.Option.PawnGearRebuild.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.PawnGearRebuild.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnGeneration,
			Default = false
		};

		/// <summary>
		/// Uses the destination map's live weather, pollution and vacuum state instead of world-tile
		/// season averages when the gear rewrite generates apparel.
		/// </summary>
		/// <remarks>
		/// The map is resolved once per Pawn from <see cref="Pawn.MapHeld"/> or the generation tile.
		/// All checks are constant-time field reads with no new allocations; when no map can be
		/// resolved the rewrite falls back to the exact vanilla calculations. Only effective while
		/// <see cref="OptPawnGearRebuild"/> is enabled.
		/// </remarks>
		/// <seealso cref="Helpers.PawnGearEnvironment"/>
		public OptimizationOption OptPawnGearEnvironment { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PawnGearEnvironment",
			Desc = "YaOpt.Setting.Option.PawnGearEnvironment.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnGeneration,
			Default = false,
			FuncShow = settings => settings.OptPawnGearRebuild.Enabled
		};

		/// <summary>
		/// Answers Humanoid Alien Races' apparel restriction lookups without their per-call closure and
		/// skips the race check when vanilla already rejected the apparel.
		/// </summary>
		/// <remarks>
		/// HAR's <c>GetApparelFromApparelProps</c> allocates a capturing closure before consulting its
		/// cache, and its <c>PawnCanWear</c> postfix always queries race restrictions even when the vanilla
		/// result is already false. Apparel generation calls both once per candidate pair. The replacement
		/// map reproduces HAR's first-match def lookup and is rebuilt when defs change.
		/// </remarks>
		/// <seealso cref="Patches.Compatibility.HumanoidAlienRaces.AlienRace_CachedData_GetApparelFromApparelProps"/>
		/// <seealso cref="Patches.Compatibility.HumanoidAlienRaces.AlienRace_HarmonyPatches_PawnCanWearPostfix"/>
		/// <seealso cref="Helpers.HarGearCaches"/>
		public OptimizationOption OptPawnGearHarFastPath { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PawnGearHarFastPath",
			Desc = "YaOpt.Setting.Option.PawnGearHarFastPath.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.PawnGearHarFastPath.Compatibility",
			RequiredMod = "erdelf.HumanoidAlienRaces",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ModIntegration
		};

		/// <summary>
		/// Memoises the per-definition apparel candidate checks for one generation parameter set.
		/// </summary>
		/// <remarks>
		/// The headgear test, <c>PawnCanWear</c>, the kind's apparel tags and the seeded generate chance
		/// only depend on the pair's <see cref="ThingDef"/> while the pawn, headgear flag and fixed seed stay
		/// the same, which holds for the whole candidate scan. Prices remain per pair. A different pawn or
		/// parameter set clears the cache.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_PawnApparelGenerator_CanUsePair"/>
		/// <seealso cref="Helpers.PawnApparelPairCache"/>
		public OptimizationOption OptPawnApparelPairCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PawnApparelPairCache",
			Desc = "YaOpt.Setting.Option.PawnApparelPairCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnGeneration
		};

		/// <summary>
		/// Replaces the allocating backstory category match with an allocation-free, bitmap-cached check.
		/// </summary>
		/// <remarks>
		/// Every shuffled backstory slot evaluates one filter against all loaded backstories. The result is
		/// a pure function of the filter and the def data, so it is cached as a bitmap until the def count
		/// changes or a save loads.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_BackstoryCategoryFilter_Matches"/>
		/// <seealso cref="Helpers.BackstoryMatchCache"/>
		public OptimizationOption OptPawnBackstoryMatchCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PawnBackstoryMatchCache",
			Desc = "YaOpt.Setting.Option.PawnBackstoryMatchCache.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.PawnGeneration
		};

		/// <summary>
		/// Materialises Humanoid Alien Races' permitted trait list once per trait generation.
		/// </summary>
		/// <remarks>
		/// HAR wraps the trait def list in a lazy filter that runs its race check on every sampler pass and
		/// every draw, allocating the pawn's backstory restriction list each time. The permitted defs only
		/// depend on the pawn, so they are validated once and reused for the call. HAR chance rolls therefore
		/// run once per candidate instead of repeatedly.
		/// </remarks>
		/// <seealso cref="Patches.Compatibility.HumanoidAlienRaces.AlienRace_GenerateTraitsValidator"/>
		/// <seealso cref="Patches.Verse_PawnGenerator_GenerateTraitsFor"/>
		/// <seealso cref="Helpers.HarTraitCandidates"/>
		public OptimizationOption OptPawnTraitsHarFastPath { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PawnTraitsHarFastPath",
			Desc = "YaOpt.Setting.Option.PawnTraitsHarFastPath.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.PawnTraitsHarFastPath.Compatibility",
			RequiredMod = "erdelf.HumanoidAlienRaces",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ModIntegration
		};

		/// <summary>
		/// Replaces the two-pass quest lodger lookup with one allocation-free scan.
		/// </summary>
		/// <seealso cref="Patches.RimWorld_QuestUtility_IsQuestLodger"/>
		public OptimizationOption OptQuestLodgerFastPath { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.QuestLodgerFastPath",
			Desc = "YaOpt.Setting.Option.QuestLodgerFastPath.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Quests
		};

		/// <summary>
		/// Selects a natural random quest root by weighted random order with early CanRun exit.
		/// </summary>
		/// <remarks>
		/// Vanilla runs CanRun on every root, then samples the weighted valid set. This path first builds a
		/// weighted random order from the cheap natural weights, then runs CanRun in that order until the
		/// first valid root. Selection probability stays proportional to the natural weight, while roots
		/// after the first valid one are never tested. Disabled automatically when another mod owns the
		/// chooser.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_NaturalRandomQuestChooser_ChooseNaturalRandomQuest"/>
		/// <seealso cref="Helpers.QuestSelectionUtility"/>
		/// <seealso cref="Helpers.QuestGenerationOptimizationCompat"/>
		public OptimizationOption OptQuestSelectionFastPath { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.QuestSelectionFastPath",
			Desc = "YaOpt.Setting.Option.QuestSelectionFastPath.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Quests
		};

		/// <summary>
		/// Tries the Ancient Complex quest roots when normal selection returns no quest.
		/// </summary>
		/// <seealso cref="Helpers.QuestSelectionUtility.TryGetAncientComplexFallback"/>
		public OptimizationOption OptQuestAncientComplexFallback { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.QuestAncientComplexFallback",
			Desc = "YaOpt.Setting.Option.QuestAncientComplexFallback.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Quests
		};

		/// <summary>
		/// Replaces zero quest-generation points with the target's current threat points.
		/// </summary>
		/// <remarks>
		/// The fast selector may compute points to build weights while the caller still passes zero. The
		/// recent value is reused only for the same target and tick window, and explicit positive points
		/// are left untouched.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_QuestUtility_GenerateQuestAndMakeAvailable"/>
		/// <seealso cref="Helpers.QuestPointsUtility"/>
		public OptimizationOption OptQuestPointsNormalize { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.QuestPointsNormalize",
			Desc = "YaOpt.Setting.Option.QuestPointsNormalize.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Quests
		};

		/// <summary>
		/// Skips history event allocation when checking pawns without an ideo for teetotalism.
		/// </summary>
		/// <seealso cref="Patches.RimWorld_PawnUtility_IsTeetotaler"/>
		public OptimizationOption OptTeetotalerFastPath { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.TeetotalerFastPath",
			Desc = "YaOpt.Setting.Option.TeetotalerFastPath.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.NeedsAndMood
		};

		/// <summary>
		/// Legacy setting retained for save compatibility; its 1.6 implementation has been removed.
		/// </summary>
		public OptimizationOption OptParallelPawnTick { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ParallelPawnTick",
			Desc = "YaOpt.Setting.Option.ParallelPawnTick.Desc",
			Category = OptimizationCategory.Tps,
			Flags = OptimizationFlags.MultiplayerIncompatible,
		};

		/// <summary>
		/// Legacy setting retained for save compatibility; its 1.6 implementation has been removed.
		/// </summary>
		public OptimizationOption OptParallelWorkGiver { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ParallelWorkGiver",
			Desc = "YaOpt.Setting.Option.ParallelWorkGiver.Desc",
			NoteStability = "YaOpt.Setting.Option.ParallelWorkGiver.Stable",
			NoteCompatibility = "YaOpt.Setting.Option.ParallelWorkGiver.Compatibility",
			NoteMultithread = "YaOpt.Setting.Option.ParallelWorkGiver.Multithread",
			Category = OptimizationCategory.Tps,
			Flags = OptimizationFlags.MultiplayerIncompatible,
		};

		/// <summary>
		/// Legacy setting retained for save compatibility; its 1.6 implementation has been removed.
		/// </summary>
		public OptimizationOption OptParallelThoughtUpdate { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ParallelThoughtUpdate",
			Desc = "YaOpt.Setting.Option.ParallelThoughtUpdate.Desc",
			NoteStability = "YaOpt.Setting.Option.ParallelThoughtUpdate.Stable",
			NoteMultithread = "YaOpt.Setting.Option.ParallelThoughtUpdate.Multithread",
			Category = OptimizationCategory.Tps,
			Flags = OptimizationFlags.MultiplayerIncompatible,
		};

		/// <summary>
		/// Legacy setting retained for save compatibility; its 1.6 implementation has been removed.
		/// </summary>
		public OptimizationOption OptParallelPostMapTick { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ParallelPostMapTick",
			Desc = "YaOpt.Setting.Option.ParallelPostMapTick.Desc",
			NoteStability = "YaOpt.Setting.Option.ParallelPostMapTick.Stable",
			NoteMultithread = "YaOpt.Setting.Option.ParallelPostMapTick.Multithread",
			Category = OptimizationCategory.Tps,
			Flags = OptimizationFlags.MultiplayerIncompatible,
		};

		/// <summary>
		/// Optimizes the check for whether an Ideoligion allows a willing action, and the per-tick precept
		/// walk.
		/// Vanilla iterates through all precepts to make this determination, and calls <c>Tick</c> on every
		/// precept every tick even though the base method is empty.
		/// This optimization creates a cache of precepts that impose restrictions whenever precepts are
		/// updated, a per-ideo list of the precepts whose runtime type actually overrides <c>Tick</c>, and a
		/// per-ritual plan that skips a ritual tick when none of its obligation triggers can do observable
		/// work for that Ideoligion.
		/// </summary>
		/// <seealso cref="Prepatch.PrepatcherMethods.IdeoTick"/>
		/// <seealso cref="Helpers.PreceptTickCache"/>
		/// <seealso cref="Patches.RimWorld_Ideo_MemberWillingToDo"/>
		/// <seealso cref="Patches.RimWorld_Ideo_RecachePrecepts"/>
		public OptimizationOption OptIdeoCheck { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.IdeoCheck",
			Desc = "YaOpt.Setting.Option.IdeoCheck.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.NeedsAndMood
		};

		/// <summary>
		/// Skips the per-tick precept walk of ideoligions that have no pawn spawned on any map.
		/// Vanilla <c>IdeoManagerTick</c> ticks every ideoligion in the world, including NPC faction
		/// ideoligions that cannot affect anything currently on the map. The holder table is rebuilt by
		/// one map scan every 250 ticks; the player's primary ideoligion always ticks.
		/// </summary>
		/// <seealso cref="Prepatch.PrepatcherMethods.IdeoManagerTick"/>
		/// <seealso cref="Helpers.IdeoLocalHolderGate"/>
		public OptimizationOption OptSkipIdleIdeoTick { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.SkipIdleIdeoTick",
			Desc = "YaOpt.Setting.Option.SkipIdleIdeoTick.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.NeedsAndMood,
			Default = true
		};

		/// <summary>
		/// Calls only the world-object comps that override the tick phase being run, instead of walking
		/// every comp to reach an empty base body.
		/// </summary>
		/// <remarks>
		/// <c>WorldObject.Tick</c> and <c>WorldObject.TickInterval</c> are a walk over every comp, and most
		/// comp classes inherit the empty base bodies: a settlement carries five comps and none of them
		/// overrides <c>CompTick</c>, so five dispatches per game tick reach no code. The set of comps that
		/// must be called is fixed for a comp because a type cannot change, and the comp list is proved
		/// unchanged by <c>(list reference, List._version)</c>, so the answer is cached per object.
		/// </remarks>
		/// <seealso cref="Prepatch.PrepatcherMethods.WorldObjectTick"/>
		/// <seealso cref="Helpers.WorldObjectCompTickCache"/>
		public OptimizationOption OptSkipEmptyWorldObjectTick { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.EmptyWorldObjectTick",
			Desc = "YaOpt.Setting.Option.EmptyWorldObjectTick.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.MapAndWorld,
			Default = true
		};

		/// <summary>
		/// Raises <c>WorldObject.UpdateRateTicks</c> off the world map from vanilla's 15 to a configurable
		/// period, 60 by default.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Fifteen ticks is a quarter of a second: settlements, outposts, sites and every quest timer on the
		/// world layer are asked to do their interval work four times a second, and nearly all of those
		/// answers are "nothing to do". The replacement reports a longer period instead, so the work that does
		/// exist still happens, at a coarser cadence.
		/// </para>
		/// <para>
		/// What changes is when a phase runs, never whether: anything that scales by the delta - a caravan's
		/// pathing and needs, a comp's <c>CompTickInterval(delta)</c> - advances the same total over a period.
		/// Caravans are exempt and keep 15, because their dot is redrawn every tick and a longer period makes it
		/// step once per period.
		/// </para>
		/// <para>
		/// The getter body is replaced at load time, so the checkbox needs a restart; the slider does not, and
		/// lands at the next ring rebuild. With the buckets option also on, the ring is built for this period
		/// and the walk is divided by it instead of by fifteen.
		/// </para>
		/// </remarks>
		/// <seealso cref="Prepatch.PrepatcherMethods.WorldObjectUpdateRateTicks"/>
		/// <seealso cref="Prepatch.WorldObjectPeriodGate"/>
		public OptimizationOption OptSlowWorldObjectTick { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.SlowWorldObjectTick",
			Desc = "YaOpt.Setting.Option.SlowWorldObjectTick.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.MapAndWorld,
			Default = true,
			FuncPostDraw = SettingsPanel.SlowWorldObjectTickPostDraw,
			FuncReset = SettingDefaults.SlowWorldObjectTick.Reset,
			FuncExposeData = (settings) =>
			{
				var ticks = settings.WorldObjectTickPeriod;
				Scribe_Values.Look(ref ticks, "OptSlowWorldObjectTick_Ticks",
					SettingDefaults.SlowWorldObjectTick.Ticks);
				settings.WorldObjectTickPeriod = ticks;
			}
		};

		/// <summary>
		/// Off-map world-object period in ticks. Higher means fewer interval firings and coarser timing;
		/// vanilla's 15 is the floor.
		/// </summary>
		public int WorldObjectTickPeriod
		{
			get => _worldObjectTickPeriod;
			set => _worldObjectTickPeriod = Mathf.Clamp(value,
				SettingDefaults.SlowWorldObjectTick.MinTicks, SettingDefaults.SlowWorldObjectTick.MaxTicks);
		}

		[Unsaved]
		private int _worldObjectTickPeriod = SettingDefaults.SlowWorldObjectTick.Ticks;

		/// <summary>
		/// Visits only the world objects whose interval phase is due this tick, instead of every object.
		/// </summary>
		/// <remarks>
		/// <para>
		/// <c>WorldObjectsHolderTick</c> copies the whole list and calls <c>DoTick</c> on every element, and
		/// <c>WorldObject.DoTick</c> then decides for itself whether the interval phase is due. Vanilla's
		/// condition is <c>(TicksGame + ID.HashOffset()) % UpdateRateTicks == 0</c>, so the phase is a
		/// constant per object: with the default period of 15 the same 1/15 of the list is due every tick.
		/// Since the other 14/15 reach no code at all once the comp phase is known to be empty, the holder can
		/// keep 15 buckets and walk one of them, which turns 431 visits into about 48. Measured on the save
		/// that motivated this: 28 us of a 745 us tick, of which only the visited part is real.
		/// </para>
		/// <para>
		/// <c>DoTick</c> itself is not modified, and a visit does not go through it: for a bucketed object the
		/// method reduces to <c>Tick()</c> plus <c>TickInterval(delta)</c>, because the rest is the holder tail
		/// and the bookkeeping only that tail reads. The visit runs those two phases itself with the period as
		/// the delta, which is exactly what vanilla passes on a phase tick, so the delta is right by
		/// construction. Vanilla's phase only staggers objects across ticks, so the slot is used for that and
		/// nothing else: a shifted slot changes when an object is visited, never whether its phase runs.
		/// </para>
		/// <para>
		/// What stays on the every-tick path is whatever does per-tick work: a type that overrides
		/// <c>Tick</c> (<c>Site</c> and its hostile-threat scan), an object with a comp that overrides
		/// <c>CompTick</c> (<c>ImportantPawnComp</c> drives its held pawn that way), a period other than 15, and
		/// any holder whose tail would reach a content list that is actually ticked. Settlements and caravans
		/// are both inside the ring: <c>Settlement</c> is a <c>MapParent</c> whose own non-virtual
		/// <c>GetDirectlyHeldThings</c> is null, the map it adds is skipped by owner, and its trader's stock is
		/// created with <c>dontTickContents</c>, so even a full stock ticks nothing; a caravan's <c>pawns</c> is
		/// skipped by the caravan-owner rule, and all of a caravan's per-tick work is in its interval phase.
		/// While the world map is drawn every object runs its interval phase on every call by design, so that
		/// state stays vanilla.
		/// </para>
		/// <para>
		/// Because the visit supplies the delta itself, a load or a rate change costs one period at most. The
		/// one exception is vanilla's first fire after a load, which passes whatever countdown it had reached:
		/// a reader that scales by the delta advances up to 14 ticks further, once per object. The schedule is
		/// derived from the ID and the tick, so it holds no per-object state, survives a save unchanged, and
		/// stays deterministic.
		/// </para>
		/// <para>
		/// A foreign patch on <c>WorldObjectsHolderTick</c>, <c>WorldObject.DoTick</c>, <c>WorldObject.Tick</c>
		/// or <c>WorldObject.TickInterval</c> turns the option off: the first two mean someone else owns the
		/// loop, the last two mean someone is relying on a call per object per tick. So does a patch on
		/// <c>WorldObjectComp.CompTick</c> or <c>CompTickInterval</c>, including a postfix, because the answer
		/// "this object's comp phase reaches no code" is what the ring rests on and a diluted call is as lost
		/// as one that never happened. With it off the vanilla five-line method runs untouched.
		/// </para>
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_Planet_WorldObjectsHolder_WorldObjectsHolderTick"/>
		/// <seealso cref="Helpers.WorldObjectTickScheduler"/>
		public OptimizationOption OptWorldObjectTickBuckets { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.WorldObjectTickBuckets",
			Desc = "YaOpt.Setting.Option.WorldObjectTickBuckets.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.MapAndWorld,
			Default = true
		};

		/// <summary>
		/// Optimizes plant sway effect updates.
		/// Vanilla writes the sway phase into every plant material once per tick. This moves that
		/// write to the render frame, at most once per frame and only when the phase actually moved,
		/// so the write count drops from tps to min(tps, fps) per second. There is no saving at 1x
		/// with a frame rate at or above 60; the gain appears at higher game speeds or when the frame
		/// rate drops below the tick rate.
		/// </summary>
		/// <seealso cref="Patches.MultiTargets_WindMaterialDeferral"/>
		public OptimizationOption OptWindUpdate { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.WindUpdate",
			Desc = "YaOpt.Setting.Option.WindUpdate.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.MapAndWorld
		};

		/// <summary>
		/// Optimizes the performance of removing things from the game.
		/// Vanilla maintains various lists (ListerThings) for object classification.
		/// Removing an object requires a linear search (O(N)) in each list.
		/// This optimization adds an index record to each object to track its position.
		/// Removal uses this index to directly access the object, swaps it with the last element (swap-remove),
		/// and updates the index of the moved element.
		/// This reduces complexity to O(1) at the cost of a negligible increase in memory usage.
		/// </summary>
		/// <seealso cref="Patches.RimWorld_JobGiver_AIResurrectTarget_UpdateResurrectTarget"/>
		/// <seealso cref="Patches.Verse_ListerThings_Add"/>
		/// <seealso cref="Patches.Verse_ListerThings_Clear"/>
		/// <seealso cref="Patches.Verse_ListerThings_Constructor"/>
		/// <seealso cref="Patches.Verse_ListerThings_Contains"/>
		/// <seealso cref="Patches.Verse_ListerThings_Remove"/>
		/// <seealso cref="Patches.Verse_ThingDef_HasAssignableCompFrom"/>
		/// <seealso cref="Patches.Verse_TickManager_DoSingleTick"/>
		public OptimizationOption OptFastListerRemove { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FastListerRemove",
			Desc = "YaOpt.Setting.Option.FastListerRemove.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.FastListerRemove.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms
		};

		/// <summary>
		/// Indexes <see cref="Map.spawnedThings"/> so removals during despawn are O(1).
		/// </summary>
		/// <seealso cref="Patches.Verse_ThingOwner_Remove"/>
		/// <seealso cref="Patches.Verse_ThingOwner_TryAdd"/>
		/// <seealso cref="Helpers.SpawnedThingsIndexer"/>
		public OptimizationOption OptFastSpawnedThingsRemove { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FastSpawnedThingsRemove",
			Desc = "YaOpt.Setting.Option.FastSpawnedThingsRemove.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms
		};

		/// <summary>
		/// Answers <see cref="Thing.UpdateRateTicks"/> for a minified thing without the camera test.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The vanilla answer is the current zoom plus one while the thing is drawn, and 15 otherwise. That
		/// rate only decides how often the caller runs <c>TickInterval</c>; <c>Tick</c> runs every tick
		/// either way. A minified thing's <c>TickInterval</c> ends in the comp walk, and the two comps its
		/// def carries (<c>Forbiddable</c> and <c>Styleable</c>) override neither <c>CompTick</c> nor
		/// <c>CompTickInterval</c>, so the walk being shortened does nothing.
		/// </para>
		/// <para>
		/// The substitute returns the vanilla maximum tick interval and leaves the caller's min/max clamp
		/// untouched, so a mod that narrows the bounds still gets them respected. It matches on the def
		/// being <c>ThingDefOf.MinifiedThing</c> exactly, because the argument above is a statement about
		/// that def's comp list; a subclass or a custom <c>ThingDef.minifiedDef</c> keeps the vanilla rate.
		/// Declines when a mod patches the getter itself.
		/// </para>
		/// </remarks>
		/// <seealso cref="Patches.Verse_Thing_DoTick"/>
		public OptimizationOption OptMinifiedTickRate { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.MinifiedTickRate",
			Desc = "YaOpt.Setting.Option.MinifiedTickRate.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.MinifiedTickRate.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms,
			Default = true
		};

		/// <summary>
		/// Answers the normal ticker's interval test without an integer divide.
		/// </summary>
		/// <remarks>
		/// <para>
		/// <c>(TicksGame + offset) % num == 0</c> takes a hardware divide because <c>num</c> is a runtime
		/// value. The replacement answers the two values the normal ticker can actually produce - 15 for
		/// everything that is not drawn, 1 at the closest zoom - with a literal divisor, which the JIT turns
		/// into a multiply-high, and keeps the vanilla expression for anything else, including the 2 to 6 the
		/// other zoom steps pass. The measured gain is about 15% of that expression, so this is a
		/// micro-optimization rather than a lever.
		/// </para>
		/// <para>
		/// The body of <c>GenTicks.IsTickInterval</c> is replaced at load time rather than the call site, so
		/// every caller gets the answer: <c>WorldObject.DoTick</c> and any mod calling the method are covered
		/// without touching the methods themselves, and a foreign prefix or postfix on <c>Thing.DoTick</c>
		/// keeps wrapping it. The replacement happens while mod assemblies load, before any mod applies
		/// Harmony, so a foreign transpiler on the test never sees the vanilla body it anchors on; the
		/// conflict pass records that and turns this off, which restores the vanilla answer but not those
		/// anchors. Do not widen the specialisation: a switch over the whole 1..15 range stops inlining and is
		/// slower than the divide it replaces.
		/// </para>
		/// <para>
		/// <see cref="OptFastThingPhase"/> supersedes this for things: once its countdown is installed,
		/// <c>Thing.DoTick</c> does not call this method at all. What is left here is
		/// <c>WorldObject.DoTick</c>, the handful of game systems that ask directly, and the option-off
		/// fallback of the countdown.
		/// </para>
		/// </remarks>
		/// <seealso cref="Prepatch.TickIntervalGate"/>
		public OptimizationOption OptFastTickInterval { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FastTickInterval",
			Desc = "YaOpt.Setting.Option.FastTickInterval.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.FastTickInterval.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms,
			Default = true
		};

		/// <summary>
		/// Caches each thing's tick phase in an injected field and turns the normal ticker's interval test
		/// into a countdown.
		/// </summary>
		/// <remarks>
		/// <para>
		/// <c>Gen.HashOffsetTicks</c> adds <c>thingIDNumber.HashOffset()</c> to the current tick for every
		/// <c>IsHashIntervalTick</c> question, and <c>Thing.DoTick</c> asks for the same hash through
		/// <c>UpdateRateTickOffset</c> on <c>num - 1</c> of every <c>num</c> calls. The value depends on
		/// nothing but the ID, so it is computed once when the ID is assigned and read back afterwards.
		/// </para>
		/// <para>
		/// The offset term inside <c>Thing.DoTick</c> can only decide the first fire, because every fire after
		/// that is periodic either way. Replacing it with a countdown seeded from the earlier of the two
		/// halves keeps the first fire identical and the period at <c>num</c>, and drops the divide, the hash
		/// and both <c>TicksGame</c> null checks. Vanilla may insert one short realigning cycle when a
		/// restored <c>tickDelta</c> fires before the ID's phase does, so the two schedules can sit up to
		/// <c>num - 1</c> ticks apart in phase; the interval rate is unchanged. A rate change does not reseed:
		/// the countdown finishes the cycle it started, so the first fire at the new rate can arrive up to
		/// <c>num - 1</c> ticks later than vanilla's, which switches immediately.
		/// </para>
		/// <para>
		/// A foreign patch on one of the tick-rate getters (<c>Pawn.UpdateRateTicks</c>,
		/// <c>Thing.UpdateRateTicks</c>, <c>Thing.MaxTickIntervalRate</c>) can change a thing's period between
		/// two fires. In that case the rewrite points at <see cref="PrepatcherMethods.ThingTickDueSafe"/>
		/// (and warns naming the patch), which keeps vanilla's <c>tickDelta &gt;= num</c> half in front of the
		/// countdown so a rate that shrinks still fires on the next call instead of finishing the old cycle.
		/// </para>
		/// <para>
		/// Measured on Zen 4: the hash costs 0.8-1.2 ns and a cached read 0.4-0.5 ns, while the countdown
		/// costs about 0.2 ns against 1.7 ns for the vanilla expression. At 15k normal things that is roughly
		/// 10 us per tick, under 0.1% of a 60 Hz frame. Both bodies fall back to vanilla when this is off, and
		/// a foreign transpiler on either replacement target switches it off before the gate settles - which
		/// restores the vanilla answer but, because the bodies were replaced while mod assemblies loaded,
		/// cannot restore the anchors that transpiler needs. The countdown half is a separate Harmony
		/// transpiler and is audited separately: if its anchor does not match, the phase cache stays active and
		/// a warning names <c>Thing.DoTick</c>.
		/// </para>
		/// </remarks>
		/// <seealso cref="Prepatch.ThingPhaseGate"/>
		public OptimizationOption OptFastThingPhase { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FastThingPhase",
			Desc = "YaOpt.Setting.Option.FastThingPhase.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.FastThingPhase.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms,
			Default = true
		};

		/// <summary>
		/// Removes the global lock from <see cref="GenTypes.IsSealedWithCache"/>.
		/// </summary>
		/// <seealso cref="Patches.Verse_GenTypes_IsSealedWithCache"/>
		public OptimizationOption OptGenTypesLockFree { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.GenTypesLockFree",
			Desc = "YaOpt.Setting.Option.GenTypesLockFree.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches
		};

		/// <summary>
		/// Skips stack-trace capture and formatting for Info-level log messages.
		/// </summary>
		/// <remarks>
		/// Vanilla WaylithLogFormatter captures a full stack with file info for every log level,
		/// which costs several microseconds and several KB per Info line. Warning and Error stacks
		/// are unchanged, including their console stack frames.
		/// </remarks>
		/// <seealso cref="Patches.Waylith_Logging_WaylithLogFormatter_Write"/>
		public OptimizationOption OptInfoLogNoStack { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.InfoLogNoStack",
			Desc = "YaOpt.Setting.Option.InfoLogNoStack.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Diagnostics,
			Default = false,
		};

		/// <summary>
		/// Optimizes <see cref="ConnectivitySource.UpdateIncrementally"/>.
		/// Vanilla re-clears a massive 160k-capacity HashSet within a loop when updating connectivity,
		/// causing significant overhead. This optimization replaces it with a smaller HashSet
		/// and hoists the clear operation outside the loop to improve performance and preserve deduplication.
		/// </summary>
		/// <seealso cref="Patches.Verse_ConnectivitySource_UpdateIncrementally"/>
		public OptimizationOption OptConnectivityUpdate { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ConnectivityUpdate",
			Desc = "YaOpt.Setting.Option.ConnectivityUpdate.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.MapAndWorld
		};

		/// <summary>
		/// Reuses a static <see cref="HashSet{T}"/> in Humanoid Alien Races' need update postfix.
		/// HAR builds a two-element <c>HashSet&lt;Type&gt;</c> every time <see cref="Need.CurLevel"/>
		/// is written and only ever reads it, so the same set can be passed on every call.
		/// </summary>
		/// <seealso cref="Patches.Compatibility.HumanoidAlienRaces.AlienRace_HarmonyPatches_NeedLevelPostfix"/>
		public OptimizationOption OptHARNeedCondition { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.HARNeedCondition",
			Desc = "YaOpt.Setting.Option.HARNeedCondition.Desc",
			RequiredMod = "erdelf.HumanoidAlienRaces",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ModIntegration
		};

		/// <summary>
		/// Caches Humanoid Alien Races' alien-slave-kind answer per race and pawn kind.
		/// </summary>
		/// <remarks>
		/// HAR's infix rescans every <c>RaceSettings</c> def and allocates a
		/// <c>Predicate&lt;PawnKindEntry&gt;</c> closure on every call, while the answer only depends on
		/// the pawn's race and kind. <see cref="Pawn.ThreatDisabled"/> asks that question once per
		/// candidate in every target search, so during a raid the scan runs millions of times for the
		/// same few answers. The first lookup of a new pair still runs HAR's own code.
		/// </remarks>
		/// <seealso cref="Patches.Compatibility.HumanoidAlienRaces.AlienRace_HarmonyPatches_GetTraderCaravanRoleInfix"/>
		/// <seealso cref="Helpers.HarTraderRoleCache"/>
		public OptimizationOption OptHARThreatRoleCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.HARThreatRoleCache",
			Desc = "YaOpt.Setting.Option.HARThreatRoleCache.Desc",
			RequiredMod = "erdelf.HumanoidAlienRaces",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ModIntegration
		};

		/// <summary>
		/// Skips VEF's per-pawn scaling rebuild for pawns that carry no scaling content, writing the
		/// neutral result the rebuild would have produced.
		/// </summary>
		/// <remarks>
		/// VEF rebuilds a per-pawn cache from eight of its own stat defs, and each read walks the pawn's
		/// traits, hediffs, precepts, genes, life stage and gear through
		/// <c>StatWorker.GetValueUnfinalized</c>. The slow queue rebuilds one pawn every 25 ticks and the
		/// dirty set drains every frame, so a colony whose pawns mostly carry no scaling content pays
		/// full pipeline evaluations that can only produce zeroes and ones. Those eight stats have no
		/// stat parts, no worker and no capacity or skill offsets - checked at install, and the option
		/// refuses itself when a mod adds one - which makes "no scaling content" answerable from the
		/// pawn's def data alone. The skip writes the neutral state and never suppresses an
		/// invalidation, so a pawn that loses a scaling gene still updates on that same rebuild. No
		/// save data changes and no VEF patch is removed.
		/// </remarks>
		/// <seealso cref="Patches.Compatibility.VEF.VEF_CachedPawnData_RegenerateCache"/>
		/// <seealso cref="Helpers.VEFScalingCleanPawn"/>
		public OptimizationOption OptVEFCleanPawnCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.VEFCleanPawnCache",
			Desc = "YaOpt.Setting.Option.VEFCleanPawnCache.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.VEFCleanPawnCache.Compatibility",
			RequiredMod = "oskarpotocki.vanillafactionsexpanded.core",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ModIntegration
		};

		/// <summary>
		/// Caches ReBuild: Doors and Corners' appearance-texture folder enumeration per graphic initialization.
		/// </summary>
		/// <seealso cref="Patches.Compatibility.ReBuildDoorsAndCorners.ReBuildDoorsAndCorners_Graphic_AppearancesMulti_Init"/>
		public OptimizationOption OptReBuildDoorsAndCornersGraphicInitCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ReBuildDoorsAndCornersGraphicInitCache",
			Desc = "YaOpt.Setting.Option.ReBuildDoorsAndCornersGraphicInitCache.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.ReBuildDoorsAndCornersGraphicInitCache.Compatibility",
			RequiredMod = "ReBuild.COTR.DoorsAndCorners",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ModIntegration
		};

		/// <summary>
		/// Removes AB's Head Apparel Tweaker's transpiler from <c>Thing.Position</c>'s setter.
		/// </summary>
		/// <remarks>
		/// That transpiler runs <c>IsPositionChange</c> after every pawn cell change: two room
		/// lookups, two thing-list scans for a bed, and on Odyssey two vacuum lookups, all so it can
		/// decide whether to re-render the pawn's apparel. It only serves the mod's location-driven
		/// apparel system, so a player who does not use that system pays for the test on every step.
		/// Removing it restores the vanilla setter but stops that system from refreshing on its own,
		/// which is why this is off by default and hidden when the mod is absent. The removal is
		/// one-way for the session and is refused when another transpiler targets the same method.
		/// </remarks>
		/// <seealso cref="Helpers.HatweakerPositionPatch"/>
		public OptimizationOption OptUnpatchHatweakerPositionSetter { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.UnpatchHatweakerPositionSetter",
			Desc = "YaOpt.Setting.Option.UnpatchHatweakerPositionSetter.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.UnpatchHatweakerPositionSetter.Compatibility",
			RequiredMod = "AB.HATweaker",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ModIntegration,
			// Removing another mod's data path must be a deliberate choice, never a side effect of
			// "enable everything".
			Flags = OptimizationFlags.IgnoreEnableAll,
			Default = false
		};

		/// <summary>
		/// Removes redundant work from DynamicPortrait's colonist-bar draw path.
		/// </summary>
		/// <remarks>
		/// <para>
		/// DynamicPortrait classifies each colonist-bar texture draw by comparing the incoming texture
		/// to a fresh <c>PortraitsCache.Get</c> result, which costs a full cache lookup on every draw
		/// even on a hit. The portrait is the only <see cref="UnityEngine.RenderTexture"/> drawn in
		/// <c>DrawColonist</c>, so a type test answers the same question without touching the cache.
		/// </para>
		/// <para>
		/// Its targeted-colonist lookup and work-item draw each allocate a three-element list per
		/// colonist per repaint, and the former rescans the colonist bar for every job target. Both
		/// use reusable buffers here, and the membership test uses a set rebuilt once per frame.
		/// </para>
		/// <para>
		/// DynamicPortrait is no longer maintained. If its methods are missing or their IL differs,
		/// the affected patch is skipped and the mod keeps its original behavior.
		/// </para>
		/// </remarks>
		/// <seealso cref="Patches.Compatibility.DynamicPortrait.DynamicPortrait_RenderColonist_CheckDrawTexture"/>
		/// <seealso cref="Patches.Compatibility.DynamicPortrait.DynamicPortrait_Utils_GetOtherColonistInJobTarget"/>
		/// <seealso cref="Patches.Compatibility.DynamicPortrait.DynamicPortrait_RenderColonist_DrawWorkItems"/>
		public OptimizationOption OptDynamicPortraitFastPath { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.DynamicPortraitFastPath",
			Desc = "YaOpt.Setting.Option.DynamicPortraitFastPath.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.DynamicPortraitFastPath.Compatibility",
			RequiredMod = "Nals.DynamicPortraits",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.ModIntegration
		};

		/// <summary>
		/// Writes HairAnim's dynamic hair mesh vertices and lock-mask UVs straight into the engine storage.
		/// </summary>
		/// <remarks>
		/// The compatibility wrapper's <c>SetVertices</c>/<c>SetUVs</c> clone the managed array and mark
		/// the mesh dirty, so the next flush rebuilds the whole native buffer, submeshes and bounds. The
		/// direct writer reuses the existing vertex streams, and falls back to the original wrapper call
		/// whenever the mesh layout, attribute or vertex count does not match.
		/// </remarks>
		/// <seealso cref="Patches.Compatibility.HairAnim.HairAnim_HairMesh_Upload"/>
		/// <seealso cref="Patches.Compatibility.HairAnim.HairAnim_HairMesh_DrawUnder"/>
		/// <seealso cref="Helpers.HairAnimMeshWriter"/>
		public OptimizationOption OptHairAnimUploadFastPath { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.HairAnimUploadFastPath",
			Desc = "YaOpt.Setting.Option.HairAnimUploadFastPath.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.HairAnimUploadFastPath.Compatibility",
			RequiredMod = "meer.hairanim",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.ModIntegration
		};

		/// <seealso cref="Patches.Verse_GenTicks_GetCameraUpdateRate"/>
		public OptimizationOption OptCameraUpdateRate { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.CameraUpdateRate",
			Desc = "YaOpt.Setting.Option.CameraUpdateRate.Desc",
			Category = OptimizationCategory.Fps,
			SubCategory = OptimizationSubCategory.Graphics
		};

		/// <summary>
		/// Steps projectiles one tick at a time even while they are off screen.
		/// </summary>
		/// <remarks>
		/// <c>Projectile.UpdateRateTicks</c> answers 1 in view and 15 otherwise, and
		/// <c>Projectile.TickInterval</c> does not tolerate the larger delta: it resolves
		/// <c>ticksToImpact</c> only at interval boundaries, it runs the free intercept test before
		/// <c>Position</c> is moved, and it samples every cell of the interval against the world state
		/// of that single tick. An off-screen intercept therefore resolves up to 15 ticks late and at
		/// the cell the interval started from, which an explosive projectile then uses as its blast
		/// centre. Projectiles are few, the added per-tick work is one grid move plus one cell probe,
		/// and the in-view path already pays both, so the full rate costs close to nothing.
		/// </remarks>
		/// <seealso cref="Patches.Verse_Projectile_UpdateRateTicks"/>
		public OptimizationOption OptProjectileFullUpdate { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ProjectileFullUpdate",
			Desc = "YaOpt.Setting.Option.ProjectileFullUpdate.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.ProjectileFullUpdate.Compatibility",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Combat,
			// A correctness fix rather than a speed trade: "disable everything" must not bring the
			// late impact and the misplaced blast back.
			Flags = OptimizationFlags.IgnoreDisableAll
		};

		/// <seealso cref="Patches.RimWorld_GenHostility_HostileTo"/>
		/// <seealso cref="Patches.Verse_AI_AttackTargetFinder_BestAttackTarget"/>
		/// <seealso cref="Patches.Verse_AI_AttackTargetFinder_FriendlyFireConeTargetScoreOffset"/>
		/// <seealso cref="Patches.Verse_IntVec3_AngleFlat"/>
		public OptimizationOption OptAttackTargetFinder { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.AttackTargetFinder",
			Desc = "YaOpt.Setting.Option.AttackTargetFinder.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Combat
		};

		/// <summary>
		/// Indexes colonist buildings by <see cref="ThingDef"/> and answers the definition-based
		/// building queries from that map-local index.
		/// </summary>
		/// <remarks>
		/// The vanilla queries scan every colonist building each time. The index is built on the
		/// first query and maintained by <c>ListerBuildings.Add/Remove</c>. List results are copied
		/// into the vanilla result buffer, and empty results stay cached.
		/// </remarks>
		/// <seealso cref="Prepatch.PrepatcherFreePatches"/>
		/// <seealso cref="Patches.Verse_ListerBuildings_Add"/>
		/// <seealso cref="Patches.Verse_ListerBuildings_Remove"/>
		/// <seealso cref="Patches.Verse_ListerBuildings_Dispose"/>
		public OptimizationOption OptListerBuildingsCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ListerBuildingsCache",
			Desc = "YaOpt.Setting.Option.ListerBuildingsCache.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms
		};

		/// <summary>
		/// Caches <see cref="ImmunityHandler.NeededImmunitiesNow"/> until the hediff list changes.
		/// </summary>
		/// <remarks>
		/// Vanilla rebuilds the needed-immunity list on every health tick for every pawn.
		/// The list only depends on the hediff defs, so the hediff list identity and
		/// <c>List&lt;T&gt;._version</c> are sufficient invalidation keys.
		/// </remarks>
		/// <seealso cref="Prepatch.PrepatcherFreePatches"/>
		/// <seealso cref="Helpers.ImmunityCache"/>
		public OptimizationOption OptImmunityCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ImmunityCache",
			Desc = "YaOpt.Setting.Option.ImmunityCache.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches
		};

		/// <summary>
		/// Removes the duplicate scans in the social opinion pipeline, which is what the social tab
		/// runs for every visible pawn on every frame.
		/// </summary>
		/// <remarks>
		/// Two independent redundancies, both result-preserving:
		/// <list type="bullet">
		/// <item><c>ThoughtHandler.TotalOpinionOffset</c> rescans the whole social-thought list once
		/// per distinct thought group (and calls <c>OpinionOffset()</c> twice per thought). One scan
		/// serves the whole call and each thought's offset is computed once.</item>
		/// <item><c>SituationalThoughtHandler.TryCreateSocialThought</c> evaluates
		/// <c>ThoughtUtility.CanGetThought</c> and then calls the worker, which evaluates it again
		/// through <c>ThoughtWorker.FailState</c>. The inner duplicate is skipped.</item>
		/// </list>
		/// Entry guards are prepended to both targets without touching their original bodies: foreign
		/// prefixes and postfixes still wrap the guard and the original body, while a foreign transpiler,
		/// or a patch on a grouping/worker method the fast path bypasses, closes the option through the
		/// conflict detector.
		/// </remarks>
		/// <seealso cref="Prepatch.PrepatcherFreePatches"/>
		/// <seealso cref="Prepatch.PrepatcherMethods.TryTotalOpinionOffset"/>
		/// <seealso cref="Helpers.SocialOpinionHelper"/>
		public OptimizationOption OptSocialOpinionFastPath { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.SocialOpinionFastPath",
			Desc = "YaOpt.Setting.Option.SocialOpinionFastPath.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.NeedsAndMood
		};

		/// <summary>
		/// Publishes the invisibility state into an injected per-pawn field and answers the
		/// invisibility queries from it.
		/// </summary>
		/// <remarks>
		/// Vanilla answers <c>IsPsychologicallyInvisible</c>, <c>IsHiddenFromPlayer</c> and
		/// <c>GetAlpha</c> by scanning the pawn's hediff list; the renderer does that three to four
		/// times per visible pawn per frame, inside the parallel pre-draw job. The state is
		/// republished from the per-tick path vanilla already runs, so reading it costs one aligned
		/// 8-byte load. Pawns with several invisibility comps, or a fade duration that does not fit
		/// the packed field, keep the vanilla path.
		/// </remarks>
		/// <seealso cref="Prepatch.PrepatcherFields"/>
		/// <seealso cref="Helpers.PawnInvisibilityCache"/>
		/// <seealso cref="Patches.RimWorld_InvisibilityUtility_IsPsychologicallyInvisible"/>
		/// <seealso cref="Patches.RimWorld_InvisibilityUtility_IsHiddenFromPlayer"/>
		/// <seealso cref="Patches.RimWorld_InvisibilityUtility_GetAlpha"/>
		public OptimizationOption OptInvisibilityCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.InvisibilityCache",
			Desc = "YaOpt.Setting.Option.InvisibilityCache.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches
		};

		/// <summary>
		/// Extends the shambler's idle target-search interval when it has no target at all.
		/// </summary>
		/// <remarks>
		/// Vanilla searches every 900-1800 ticks even while the shambler is standing idle.
		/// Idle search is stretched to 9000-12000 ticks. Active shamblers, the 180-tick
		/// post-engagement grace and delayed alerts keep vanilla timing.
		/// </remarks>
		/// <seealso cref="Patches.Verse_Hediff_Shambler_TickInterval"/>
		public OptimizationOption OptShamblerIdleThrottle { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ShamblerIdleThrottle",
			Desc = "YaOpt.Setting.Option.ShamblerIdleThrottle.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Combat
		};

		/// <summary>
		/// Reuses refuel fuel searches and supplies a maintained per-map refuel candidate list.
		/// </summary>
		/// <remarks>
		/// A work giver validates a refuel target with <c>CanRefuel</c> and then builds the job with
		/// <c>RefuelJob</c>; both run the same global closest-fuel search and, for atomic fueling,
		/// the same region traversal. Each result is reused once. The broad candidate list is
		/// maintained on spawn and despawn; vanilla validation checks all dynamic conditions.
		/// It is only used for the fallback after the normal local region scan.
		/// </remarks>
		/// <seealso cref="Prepatch.PrepatcherFreePatches"/>
		/// <seealso cref="Patches.RimWorld_CompRefuelable_PostSpawnSetup"/>
		/// <seealso cref="Patches.RimWorld_RefuelWorkGiverUtility_FindBestFuel"/>
		/// <seealso cref="Patches.RimWorld_RefuelWorkGiverUtility_FindAllFuel"/>
		public OptimizationOption OptRefuelSearchCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.RefuelSearchCache",
			Desc = "YaOpt.Setting.Option.RefuelSearchCache.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms
		};

		/// <summary>
		/// Restricts reload ammo searches to stacks of the needed ammo def before running fog,
		/// forbidden and reservation checks.
		/// </summary>
		/// <remarks>
		/// Vanilla <c>ReloadableUtility.FindEnoughAmmo</c> scans every haulable thing of every
		/// traversed region and runs fog, forbidden and reservation checks before the ammo def
		/// predicate rejects a thing. The optimized search checks the def first, skips regions
		/// without any thing of that def via the region lister's def index, and returns null
		/// immediately when the map holds less than the minimum needed. Region traversal order
		/// and per-region list order are unchanged, so the chosen stacks match vanilla.
		/// </remarks>
		/// <seealso cref="Helpers.ReloadAmmoSearch"/>
		/// <seealso cref="Patches.RimWorld_Utility_ReloadableUtility_FindEnoughAmmo"/>
		public OptimizationOption OptReloadAmmoSearch { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ReloadAmmoSearch",
			Desc = "YaOpt.Setting.Option.ReloadAmmoSearch.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.ReloadAmmoSearch.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms
		};

		/// <summary>
		/// Narrows death-thought witness and relation scans and deduplicates multi-cell witnesses.
		/// </summary>
		/// <remarks>
		/// Witnesses are collected from the twelve-cell radius around the victim instead of every
		/// living pawn, and relation candidates are materialized once. General lost memories still
		/// cover map, world and temporary pawns; relation-specific cleanup uses relation candidates.
		/// </remarks>
		/// <seealso cref="Patches.RimWorld_PawnDiedOrDownedThoughtsUtility_TryGiveThoughts"/>
		/// <seealso cref="Patches.RimWorld_PawnDiedOrDownedThoughtsUtility_RemoveLostThoughts"/>
		public OptimizationOption OptDeathThoughts { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.DeathThoughts",
			Desc = "YaOpt.Setting.Option.DeathThoughts.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.NeedsAndMood
		};

		/// <summary>
		/// Short-circuits player turret target searches when the map holds no candidate that can be hostile.
		/// </summary>
		/// <seealso cref="Patches.RimWorld_Building_TurretGun_TryFindNewTarget"/>
		public OptimizationOption OptTurretTargetPrune { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.TurretTargetPrune",
			Desc = "YaOpt.Setting.Option.TurretTargetPrune.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Combat
		};

		/// <summary>
		/// Reuses the target an attacker picked last time while the request and the target are still
		/// unchanged, so the candidate scan runs once per period instead of once per call.
		/// </summary>
		/// <seealso cref="Patches.Verse_AI_AttackTargetFinder_BestAttackTarget"/>
		public OptimizationOption OptFightTargetReuse { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FightTargetReuse",
			Desc = "YaOpt.Setting.Option.FightTargetReuse.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Combat,
			FuncPostDraw = SettingsPanel.FightTargetReusePostDraw,
			FuncReset = SettingDefaults.FightTargetReuse.Reset,
			FuncExposeData = (settings) =>
			{
				var ticks = settings.FightTargetReuseTicks;
				Scribe_Values.Look(ref ticks, "OptFightTargetReuse_Ticks", SettingDefaults.FightTargetReuse.Ticks);
				settings.FightTargetReuseTicks = ticks;
			}
		};

		public int FightTargetReuseTicks
		{
			get => _fightTargetReuseTicks;
			set => _fightTargetReuseTicks = math.clamp(value, 15, 600);
		}

		[Unsaved]
		private int _fightTargetReuseTicks = SettingDefaults.FightTargetReuse.Ticks;

		/// <summary>
		/// Merges the per-cell freeze and melt passes so one temperature read serves both and room
		/// lookups only happen after a successful random roll.
		/// </summary>
		/// <remarks>
		/// Vanilla runs <c>DoWaterFreezing</c> and <c>DoIceMelting</c> for every sampled cell, and both
		/// read the temperature and room before their guards. The merged pass keeps the freezing roll
		/// first and the melting roll second under the same conditions, so the random stream and the
		/// resulting ice are unchanged. It also checks terrain before the region lookup inside both
		/// radial scans.
		/// </remarks>
		/// <seealso cref="Patches.Verse_FreezeManager_DoCellSteadyEffects"/>
		/// <seealso cref="Helpers.TempTerrainMergeHelper"/>
		public OptimizationOption OptTempTerrainMerge { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.TempTerrainMerge",
			Desc = "YaOpt.Setting.Option.TempTerrainMerge.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.MapAndWorld,
			FuncShow = (_) => ModsConfig.OdysseyActive,
		};

		/// <summary>
		/// Skips water freezing on cells whose terrain cannot freeze.
		/// </summary>
		/// <remarks>
		/// Vanilla <c>FreezeManager.DoWaterFreezing</c> reads cell temperature and room before
		/// checking <c>TerrainDef.canFreeze</c>. Terrain is the cheaper and decisive check, so
		/// non-freezable cells can skip the rest of the freezing pass. Melting is not pruned
		/// because its center cell does not need to be ice; melting is driven by the radial scan.
		/// This option is only shown while the merged temporary-terrain pass is disabled.
		/// </remarks>
		/// <seealso cref="Patches.Verse_FreezeManager_DoWaterFreezing"/>
		public OptimizationOption OptTempTerrainPrune { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.TempTerrainPrune",
			Desc = "YaOpt.Setting.Option.TempTerrainPrune.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.MapAndWorld,
			FuncShow = (s) => ModsConfig.OdysseyActive && !s.OptTempTerrainMerge.Enabled,
		};

		/// <summary>
		/// Reads the region grid directly when the grid is known to be clean, flattening the
		/// <c>RoomAt</c>/<c>GetRoom</c> entry points onto one lookup and replacing the per-call rebuild
		/// probe with a maintained hint.
		/// </summary>
		/// <remarks>
		/// The fast path only applies when the maintained clean hint says the grid is published, which
		/// is exactly the state in which vanilla's rebuild call returns without doing anything. The
		/// hint is cleared by every region dirty entry point and recomputed at every rebuild exit, so
		/// a missed writer can only serve one frame of stale rooms. Dirty grids, an uninitialized or
		/// disabled updater, a disposed grid and out-of-bounds cells keep the vanilla path, including
		/// its logging. No result is cached, so no invalidation is needed.
		/// </remarks>
		/// <seealso cref="Prepatch.PrepatcherMethods.RegionAt"/>
		/// <seealso cref="Prepatch.PrepatcherMethods.RoomAt"/>
		/// <seealso cref="Prepatch.PrepatcherMethods.GetRoom"/>
		/// <seealso cref="Prepatch.PrepatcherMethods.GetValidRegionAt"/>
		/// <seealso cref="Helpers.RegionQueryFast"/>
		public OptimizationOption OptRegionQueryFast { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.RegionQueryFast",
			Desc = "YaOpt.Setting.Option.RegionQueryFast.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.MapAndWorld,
			Default = true
		};

		/// <summary>
		/// Rejects a Thing on squared distance before the reachability check in unprioritized
		/// closest-thing region searches.
		/// </summary>
		/// <remarks>
		/// <c>ClosestThingReachable</c> passes no priority getter, so its acceptance test depends on
		/// distance alone. A Thing beyond <c>maxDistSquared</c>, or one that cannot beat the current
		/// <c>closestDistSquared</c>, is discarded on arithmetic before the path-grid and forbidden
		/// checks. The validator call set and BFS order are unchanged. A foreign patch on the
		/// reachability method can be skipped for those discarded Things, so such patches disable the
		/// option by default. Prioritized searches are controlled by
		/// <see cref="OptRegionProcessorPriorityDistFilter"/>.
		/// </remarks>
		/// <seealso cref="Patches.Verse_RegionProcessorClosestThingReachable_ProcessThing"/>
		/// <seealso cref="Helpers.RegionProcessorDistanceFilter"/>
		public OptimizationOption OptRegionProcessorDistFilter { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.RegionProcessorDistFilter",
			Desc = "YaOpt.Setting.Option.RegionProcessorDistFilter.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms,
		};

		/// <summary>
		/// Rejects a Thing beyond the maximum distance before the reachability and priority checks in
		/// prioritized closest-thing region searches.
		/// </summary>
		/// <remarks>
		/// The acceptance test always requires the squared distance to be below <c>maxDistSquared</c>,
		/// so a Thing at or beyond it cannot be selected regardless of its priority. The
		/// best-candidate distance check is not applied because a farther Thing with a higher priority
		/// can still win. The validator call set and BFS order are unchanged. A foreign patch on the
		/// reachability method or a known priority getter can be skipped for discarded Things, so such
		/// patches disable the option by default; arbitrary priority getters are delegates and cannot be
		/// checked statically.
		/// </remarks>
		/// <seealso cref="Patches.Verse_RegionProcessorClosestThingReachable_ProcessThing"/>
		/// <seealso cref="Helpers.RegionProcessorDistanceFilter"/>
		public OptimizationOption OptRegionProcessorPriorityDistFilter { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.RegionProcessorPriorityDistFilter",
			Desc = "YaOpt.Setting.Option.RegionProcessorPriorityDistFilter.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.RegionProcessorPriorityDistFilter.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms,
		};

		/// <summary>
		/// Runs the caller's validator before the reachability check in the two global closest-thing
		/// searches.
		/// </summary>
		/// <remarks>
		/// <c>ClosestThing_Global_Reachable</c> and the global fallback of <c>ClosestThingReachable</c>
		/// ask <c>Reachability.CanReach</c> first and the validator second, so a candidate the
		/// validator rejects still pays a region traversal. Work scans accept fewer than one candidate
		/// in a thousand, and joy and food searches scan hundreds of things per call, which is where
		/// the multi-millisecond spikes came from. The validator call set is unchanged: rejected
		/// candidates were never selected and still are not, while accepted candidates are validated
		/// exactly once and keep the vanilla reachability, priority and tie-break order. The
		/// unreachable global scan already uses this order.
		/// </remarks>
		/// <seealso cref="Patches.Verse_GenClosest_ClosestThing_Global_Reachable_ValidateThing"/>
		/// <seealso cref="Patches.Verse_GenClosest_ClosestThingReachable_GlobalValidator"/>
		/// <seealso cref="Helpers.ClosestSearchValidatorOrder"/>
		public OptimizationOption OptClosestValidatorFirst { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ClosestValidatorFirst",
			Desc = "YaOpt.Setting.Option.ClosestValidatorFirst.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.ClosestValidatorFirst.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms,
		};

		/// <summary>
		/// Stops <c>GenClosest.EarlyOutSearch</c> from enumerating a non-<c>ICollection</c>
		/// <c>customGlobalSearchSet</c> (a lazy iterator, a <c>HashSet</c>, and so on) merely to test
		/// whether it is empty.
		/// </summary>
		/// <remarks>
		/// <c>GenCollection.EnumerableNullOrEmpty</c> only gets an O(1) answer for non-generic
		/// <c>ICollection</c> sources; for any other source it runs <c>Enumerable.Any</c>, whose first
		/// <c>MoveNext</c> on a C# iterator executes the iterator body up to the first yield - or the
		/// whole scan when the iterator is empty. The fifteen iterator
		/// <c>WorkGiver_Scanner.PotentialWorkThingsGlobal</c> overrides and
		/// <c>MineAIUtility.PotentialMineables</c> all serve an undefined
		/// <see cref="Verse.ThingRequest"/>, so the check ran on every call and the global search then
		/// enumerated the same iterator from the start again. With this option an undefined request
		/// treats a non-<c>ICollection</c> search set as non-empty: <c>ClosestThing_Global</c> still
		/// enumerates it once and returns null for an empty set, so the result is unchanged.
		/// </remarks>
		/// <seealso cref="Patches.Verse_GenClosest_EarlyOutSearch"/>
		public OptimizationOption OptClosestEarlyOutIteratorCheck { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ClosestEarlyOutIteratorCheck",
			Desc = "YaOpt.Setting.Option.ClosestEarlyOutIteratorCheck.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.ClosestEarlyOutIteratorCheck.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms,
		};

		/// <summary>
		/// Skips the <see cref="Verse.ThingComp"/> entries in a thing's tick chain that do not implement
		/// the phase being run.
		/// </summary>
		/// <remarks>
		/// A thing's comp list is built from its def in <c>InitializeComps</c> and vanilla never changes it
		/// afterwards, so which comps implement <c>CompTick</c>, <c>CompTickInterval</c>, <c>CompTickRare</c>
		/// and <c>CompTickLong</c> is fixed for the object's lifetime. That set is cached as one 64-bit mask
		/// per phase, shared between all instances of a def, and the live list is re-checked against it once
		/// per tick. Measured on .NET 10 the skip wins as soon as one comp can be skipped, because both
		/// answers pay the entry validation; a thing whose comps all implement the phase keeps the vanilla
		/// loop, and a list longer than 64 comps cannot be described by the mask.
		/// </remarks>
		/// <seealso cref="Prepatch.PrepatcherMethods.ThingCompTick"/>
		/// <seealso cref="Helpers.ThingCompTickCache"/>
		public OptimizationOption OptSkipEmptyCompTick { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.EmptyCompTick",
			Desc = "YaOpt.Setting.Option.EmptyCompTick.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms,
			Default = true
		};

		/// <summary>
		/// Fast path for the hediff loops in <c>Pawn_HealthTracker.HealthTick</c> and
		/// <c>HealthTickInterval</c>, plus the empty-comp skip in the hediff post-tick chain.
		/// </summary>
		/// <remarks>
		/// The tracker walks an in-place per-pawn snapshot keyed to the live list by reference plus
		/// <c>List._version</c>; a base-empty <see cref="Verse.Hediff.Tick"/> is skipped, while
		/// <see cref="Verse.Hediff.TickInterval"/> keeps its real logic. A hediff's comp list is built
		/// from its def in <c>InitializeComps</c> and vanilla never changes it afterwards, so which comps
		/// implement <c>CompPostTick</c> and <c>CompPostTickInterval</c> is fixed for the object's
		/// lifetime. That set is cached as one 64-bit mask per phase, shared between all instances of a
		/// def, and the live list is re-checked once per tick. The severity adjustment the vanilla loop
		/// accumulates across comps, and the backwards removal sweep, are preserved exactly. Derived
		/// hediff types keep their own overrides; a hediff whose comps all implement the phase keeps the
		/// vanilla loop.
		/// </remarks>
		/// <seealso cref="Prepatch.PrepatcherMethods.HealthTick"/>
		/// <seealso cref="Helpers.HediffTickFastPath"/>
		/// <seealso cref="Helpers.HediffCompTickCache"/>
		public OptimizationOption OptSkipEmptyHediffCompTick { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.EmptyHediffCompTick",
			Desc = "YaOpt.Setting.Option.EmptyHediffCompTick.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms,
			Default = true
		};

		/// <summary>
		/// Skips <see cref="Pawn_GeneTracker"/>'s per-gene tick loops when every gene inherits the vanilla
		/// behavior.
		/// </summary>
		/// <remarks>
		/// <c>Gene.Tick()</c> is empty in vanilla and no vanilla subclass overrides it. <c>Gene.TickInterval</c>
		/// only does work when Biotech is active and the def has a positive <c>mentalBreakMtbDays</c> plus a
		/// <c>mentalBreakDef</c>. The live gene list is audited once per change; when nothing can run, the
		/// whole loop is skipped. A subclass that overrides either method keeps the vanilla loop, and the
		/// option falls back when <c>Gene.Tick</c> is no longer empty or another mod patches either method.
		/// </remarks>
		/// <seealso cref="Helpers.GeneTickSkip"/>
		/// <seealso cref="Prepatch.PrepatcherFreePatches"/>
		public OptimizationOption OptSkipEmptyGeneTick { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.EmptyGeneTick",
			Desc = "YaOpt.Setting.Option.EmptyGeneTick.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
			Default = true,
			FuncShow = (_) => ModLister.BiotechInstalled
		};

		/// <summary>
		/// Skips the per-verb <c>VerbTick</c> call for verbs whose state and effecter list say they have
		/// nothing to do.
		/// </summary>
		/// <remarks>
		/// A verb only acts while it is bursting or maintaining an effecter, but <c>VerbTracker.VerbsTick</c>
		/// dispatches on all of them every tick. A pawn that is not fighting therefore pays a virtual call per
		/// tool verb per tick to run two comparisons. The tracker is audited once for whether any verb
		/// declares its own <c>VerbTick</c>; when none does, the dispatch is skipped in favor of a read of those two
		/// fields. Active verbs still go through the real call, which is what keeps a melee verb that failed
		/// mid-swing (<c>FullBodyBusy</c>) able to finish on a later tick.
		/// </remarks>
		/// <seealso cref="Prepatch.PrepatcherMethods.TryVerbsTickFastPath"/>
		/// <seealso cref="Helpers.VerbTrackSkip"/>
		public OptimizationOption OptVerbTickSkip { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.VerbTickSkip",
			Desc = "YaOpt.Setting.Option.VerbTickSkip.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Combat,
			Default = true
		};

		/// <summary>
		/// Skips the whole <c>VerbTracker.VerbsTick</c> walk for a tracker whose verbs are all vanilla
		/// melee attacks.
		/// </summary>
		/// <remarks>
		/// A melee-only tracker is the normal case, not an edge case: every pawn carries two fist verbs and
		/// a melee weapon adds one or two more, and the list never changes after it is built. Vanilla melee
		/// is single-shot and finishes inside the call that starts it, so none of those verbs can be
		/// bursting or holding an effecter when the tracker ticks — the option above still reads two fields
		/// per verb to discover that, this one proves it once and drops the walk. Only the exact
		/// <c>Verb_MeleeAttackDamage</c> and <c>Verb_MeleeApplyHediff</c> classes qualify; a subclass that
		/// overrides <c>WarmupComplete</c> or <c>ShotsPerBurst</c> keeps the per-verb scan. Requires
		/// <see cref="OptVerbTickSkip"/>, and ships off because a melee verb left <c>Bursting</c> by an
		/// exception inside <c>TryCastShot</c> would no longer be retried every tick.
		/// </remarks>
		/// <seealso cref="Prepatch.PrepatcherMethods.TryVerbsTickFastPath"/>
		/// <seealso cref="Helpers.VerbTrackSkip"/>
		public OptimizationOption OptSkipAllMeleeVerbTick { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.VerbTickSkipAllMelee",
			Desc = "YaOpt.Setting.Option.VerbTickSkipAllMelee.Desc",
			RequiresRestart = true,
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Combat,
			Default = false
		};

		/// <summary>
		/// Keeps the hot body of <see cref="Thing.Spawned"/> small enough for the JIT to inline by moving
		/// the invalid-map-index logging branch into a separate cold method.
		/// </summary>
		/// <remarks>
		/// The vanilla getter is dominated by a never-taken <c>Log.ErrorOnce</c> branch whose interpolated
		/// string pushes the IL past the inlining budget. That cost is paid on every direct read, and once
		/// more inside <c>MapHeld</c>, <c>PositionHeld</c> and <c>Suspended</c>. The replacement keeps the
		/// exact same result, log text and key; its fast path is only reached while the option is active,
		/// otherwise a byte-for-byte vanilla copy runs.
		/// </remarks>
		/// <seealso cref="Prepatch.PrepatcherMethods.ThingSpawned"/>
		/// <seealso cref="Prepatch.PrepatcherFreePatches"/>
		public OptimizationOption OptFastSpawned { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FastSpawned",
			Desc = "YaOpt.Setting.Option.FastSpawned.Desc",
			RequiresRestart = true,
			NoteCompatibility = "YaOpt.Setting.Option.FastSpawned.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
			Default = true
		};

		/// <summary>
		/// Rewrites <see cref="Verse.AI.JobDriver"/>'s <c>CurToil</c> and <c>HaveCurToil</c> getters so
		/// their hot paths can be inlined, moving the <c>CurToil</c> error log into a cold helper.
		/// </summary>
		/// <remarks>
		/// The vanilla <c>CurToil</c> getter is 211 IL bytes and <c>HaveCurToil</c> is 58; both are
		/// rejected by the .NET 10 inline heuristic and are called repeatedly per tick from
		/// <c>JobDriver.DriverTick</c> and related paths. The replacements keep the exact same results,
		/// check order and log text; the option gate only chooses between the fast path and a vanilla
		/// fallback.
		/// </remarks>
		/// <seealso cref="Prepatch.PrepatcherMethods.JobDriverCurToil"/>
		/// <seealso cref="Prepatch.PrepatcherFreePatches"/>
		public OptimizationOption OptFastCurToil { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FastCurToil",
			Desc = "YaOpt.Setting.Option.FastCurToil.Desc",
			RequiresRestart = true,
			NoteCompatibility = "YaOpt.Setting.Option.FastCurToil.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
			Default = true
		};

		/// <summary>
		/// Answers <c>WorldPawnsUtility.IsWorldPawn</c> and <c>Pawn.Suspended</c> from the pawn's map
		/// association before falling back to the world-pawn set lookups.
		/// </summary>
		/// <remarks>
		/// A pawn that is on a map is removed from <c>WorldPawns</c> during spawn, so the three
		/// <c>HashSet&lt;Pawn&gt;.Contains</c> calls in <c>WorldPawns.Contains</c> can only miss for it. Both
		/// callers run several times per pawn tick; <c>Pawn.Suspended</c> reaches the same lookup through
		/// <c>GetSituation</c> even after <c>base.Suspended</c> already returned false. The prepended check
		/// only answers the spawned case; everything else keeps the vanilla body.
		/// </remarks>
		/// <seealso cref="Helpers.WorldPawnFast"/>
		/// <seealso cref="Prepatch.PrepatcherFreePatches"/>
		public OptimizationOption OptFastWorldPawn { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FastWorldPawn",
			Desc = "YaOpt.Setting.Option.FastWorldPawn.Desc",
			RequiresRestart = true,
			NoteCompatibility = "YaOpt.Setting.Option.FastWorldPawn.Compatibility",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.StatsAndCaches,
			Default = true
		};

		/// <seealso cref="Patches.RimWorld_ChildcareUtility_FindAutofeedBaby"/>
		/// <seealso cref="Patches.RimWorld_ColonistBar_CheckRecacheEntries"/>
		/// <seealso cref="Patches.RimWorld_PawnsFinder_AllAlive_FreeColonistsAndPrisoners"/>
		/// <seealso cref="Patches.Verse_MapPawns_FreeColonistsAndPrisoners"/>
		/// <seealso cref="Patches.Verse_ThingOwnerUtility_GetAllThingsRecursively"/>
		public OptimizationOption OptGetMapPawns { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.GetMapPawns",
			Desc = "YaOpt.Setting.Option.GetMapPawns.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms
		};

		/// <summary>
		/// Legacy setting retained for save compatibility; its 1.6 implementation has been removed.
		/// </summary>
		public OptimizationOption OptAppendThingHolders { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.AppendThingHolders",
			Desc = "YaOpt.Setting.Option.AppendThingHolders.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms
		};

		/// <summary>
		/// Eliminates redundant CanTouchTargetFromValidCell checks in construction resource delivery.
		/// Vanilla calls CanTouchTargetFromValidCell before FirstBlockingThing and again inside CanConstruct.
		/// This optimization moves the CanTouchTargetFromValidCell check into FirstBlockingThing,
		/// so it is only evaluated when there is actually a blocking thing to handle.
		/// Also adds a per-thread cache to TryFindGoodAdjacentSpotToTouch for IsGoodDestinationFor
		/// and CanReach results, avoiding redundant pathfinding within the same tick.
		/// </summary>
		/// <seealso cref="Patches.MultiTargets_ConstructDeliverResources"/>
		/// <seealso cref="Patches.RCellFinder_TryFindGoodAdjacentSpotToTouch"/>
		public OptimizationOption OptConstructDeliverResources { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.ConstructDeliverResources",
			Desc = "YaOpt.Setting.Option.ConstructDeliverResources.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.ThingsAndRooms
		};

		/// <summary>
		/// Legacy setting retained for save compatibility; its 1.6 implementation has been removed.
		/// </summary>
		public OptimizationOption OptLazyTextureLoad { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.LazyTextureLoad",
			Desc = "YaOpt.Setting.Option.LazyTextureLoad.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.LazyTextureLoad.Compatibility",
			Category = OptimizationCategory.Misc
		};

		/// <summary>
		/// Caches the Harmony type table used by <c>AccessTools.TypeByName</c> and
		/// <c>AccessTools.TypeSearch</c>. With a large mod list, each name miss otherwise
		/// materialises every type of every loaded assembly; optional-dependency probes make this
		/// a repeated startup cost. The cache is built once and refreshed when assemblies load.
		/// The patch is global: other mods' type lookups benefit too.
		/// </summary>
		/// <seealso cref="Patches.Early.HarmonyLib_AccessTools_AllTypes"/>
		/// <seealso cref="Helpers.AllTypesCache"/>
		public OptimizationOption OptFastTypeLookup { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FastTypeLookup",
			Desc = "YaOpt.Setting.Option.FastTypeLookup.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.FastTypeLookup.Compatibility",
			SubCategory = OptimizationSubCategory.Startup,
			Category = OptimizationCategory.Misc,
			Default = false
		};

		/// <summary>
		/// Indexes full type names for vanilla <c>GenTypes.GetTypeInAnyAssembly</c>'s raw lookup
		/// from the type table vanilla already caches. Each unique type name it sees for the first
		/// time otherwise probes every active assembly with a case-insensitive
		/// <c>Assembly.GetType</c>, up to fifteen times on a miss. The index is rebuilt whenever
		/// <c>GenTypes.ClearCache()</c> replaces that type table. Kept as its own option so the
		/// GenTypes path and the Harmony type table cache cannot disable or report conflicts for
		/// each other.
		/// </summary>
		/// <seealso cref="Patches.Early.Verse_GenTypes_GetTypeInAnyAssemblyRaw"/>
		/// <seealso cref="Helpers.GenTypesTypeIndex"/>
		public OptimizationOption OptFastGenTypesTypeIndex { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FastGenTypesTypeIndex",
			Desc = "YaOpt.Setting.Option.FastGenTypesTypeIndex.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.FastGenTypesTypeIndex.Compatibility",
			SubCategory = OptimizationSubCategory.Startup,
			Category = OptimizationCategory.Misc,
			Default = false
		};

		/// <summary>
		/// Skips mods without loaded asset bundles inside
		/// <c>ContentFinder&lt;T&gt;.TryFindAssetInModBundlesUncached</c>. Vanilla builds two
		/// candidate path prefixes per running mod before iterating its bundle list, so on a large
		/// mod list most of that work happens for mods that ship no asset bundles. Lookup order,
		/// candidates and results are unchanged.
		/// </summary>
		/// <remarks>
		/// Enabled by default on purpose: the rewrite preserves lookup order, candidates and results.
		/// A foreign transpiler on the shared <c>ContentFinder&lt;T&gt;</c> body is detected by
		/// <c>PatchConflictDetector</c> (all three closed instantiations) and holds this option off,
		/// while the player can still enable it.
		/// </remarks>
		/// <seealso cref="Patches.Verse_ContentFinder_TryFindAssetInModBundlesUncached"/>
		public OptimizationOption OptSkipBundlelessMods { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.SkipBundlelessMods",
			Desc = "YaOpt.Setting.Option.SkipBundlelessMods.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.SkipBundlelessMods.Compatibility",
			SubCategory = OptimizationSubCategory.Startup,
			Category = OptimizationCategory.Misc,
			Default = false
		};

		/// <summary>
		/// Optimizes XML patch operations by simplifying common XPath expressions.
		/// If an XPath expression follows a simple pattern like <c>Defs/DefType[defName="DefName"]</c>,
		/// this optimization replaces the complex XPath evaluation with a faster, direct node lookup.
		/// This significantly improves game startup time, especially with many mods.
		/// </summary>
		/// <seealso cref="Patches.Early.MultiTargets_PatchOperationMulti"/>
		/// <seealso cref="Patches.Early.MultiTargets_PatchOperationSingle"/>
		/// <seealso cref="Patches.Early.Verse_LoadedModManager_ApplyPatches"/>
		public OptimizationOption OptFastPatchOperation { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FastPatchOperation",
			Desc = "YaOpt.Setting.Option.FastPatchOperation.Desc",
			SubCategory = OptimizationSubCategory.Startup,
			Category = OptimizationCategory.Misc
		};

		/// <summary>
		/// Evaluates <c>Defs/DefType[...]</c> patch queries whose predicates use functions
		/// (<c>not()</c>, <c>contains(translate(...))</c>) or relative child paths directly over the
		/// top-level defs instead of the native XPath engine.
		/// </summary>
		/// <remarks>
		/// The native engine takes seconds for such queries on the unified document. The bow rotation
		/// patch shipped by Patch Operation Collection spends about 19 s on
		/// <c>Defs/ThingDef[not(rotateInShelves)][not(apparel)][verbs/li][equipmentType="Primary"]...</c>.
		/// Queries outside the supported subset still fall back to the native engine.
		/// </remarks>
		/// <seealso cref="Helpers.XPathReducer"/>
		public OptimizationOption OptFastDefPredicateXPath { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FastDefPredicateXPath",
			Desc = "YaOpt.Setting.Option.FastDefPredicateXPath.Desc",
			SubCategory = OptimizationSubCategory.Startup,
			Category = OptimizationCategory.Misc
		};

		/// <summary>
		/// Optimizes the translation injection process during game startup.
		/// When injecting translation data into XML Defs, the game checks for errors (e.g. duplicate injections).
		/// Vanilla uses an O(N^2) nested loop for this check, which is very slow with large numbers of Defs.
		/// This optimization replaces the inner loop with a hash lookup, reducing the complexity to O(N).
		/// This speeds up game startup, especially for non-English languages.
		/// </summary>
		/// <seealso cref="Patches.Early.Verse_DefInjectionPackage_InjectIntoDefs"/>
		/// <seealso cref="Patches.Early.Verse_DefInjectionPackage_SetDefFieldAtPath"/>
		public OptimizationOption OptFastTranslationInjection { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FastTranslationInjection",
			Desc = "YaOpt.Setting.Option.FastTranslationInjection.Desc",
			NoteCompatibility = "YaOpt.Setting.Option.FastTranslationInjection.Compatibility",
			SubCategory = OptimizationSubCategory.Startup,
			Category = OptimizationCategory.Misc
		};

		/// <summary>
		/// Runs one blocking full garbage collection after a save finishes loading, on the main thread
		/// once vanilla's post-load callbacks have run.
		/// </summary>
		/// <remarks>
		/// Vanilla collects once after loading play data, then loads the save with no explicit
		/// collection. The save's allocations therefore stay until an automatic collection interrupts
		/// gameplay. This trades one pause at the end of the loading screen for fewer pauses right after
		/// entering the colony; off by default because it is a latency trade, not a speedup.
		/// </remarks>
		/// <seealso cref="Patches.Verse_Game_LoadGame"/>
		public OptimizationOption OptGcAfterLoadGame { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.GcAfterLoadGame",
			Desc = "YaOpt.Setting.Option.GcAfterLoadGame.Desc",
			SubCategory = OptimizationSubCategory.Startup,
			Category = OptimizationCategory.Misc,
			Default = false
		};

		/// <summary>
		/// Legacy setting retained for save compatibility; its 1.6 implementation has been removed.
		/// </summary>
		public OptimizationOption OptRuntimeInfoCache { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.RuntimeInfoCache",
			Desc = "YaOpt.Setting.Option.RuntimeInfoCache.Desc",
			Category = OptimizationCategory.Misc
		};

		/// <summary>
		/// Legacy setting retained for save compatibility; its 1.6 implementation has been removed.
		/// </summary>
		public OptimizationOption OptFixTextureAtlas { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.FixTextureAtlas",
			Desc = "YaOpt.Setting.Option.FixTextureAtlas.Desc",
			Category = OptimizationCategory.Misc
		};

		/// <summary>
		/// Completes outstanding path jobs without the per-tick persistent <c>NativeArray&lt;JobHandle&gt;</c>
		/// allocation.
		/// </summary>
		/// <seealso cref="Patches.Verse_PathFinder_ForceCompleteScheduledJobs"/>
		public OptimizationOption OptPathJobCompletion { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PathJobCompletion",
			Desc = "YaOpt.Setting.Option.PathJobCompletion.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Pathfinding
		};

		/// <summary>
		/// Skips the global job barrier in synchronous <see cref="PathFinder.FindPathNow"/> unless it still
		/// needs to gather path data.
		/// </summary>
		/// <seealso cref="Patches.Verse_PathFinder_FindPathNow"/>
		/// <seealso cref="Helpers.Pathfinding.PathFindNowBarrier"/>
		public OptimizationOption OptPathFindNowNoBarrier { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PathFindNowNoBarrier",
			Desc = "YaOpt.Setting.Option.PathFindNowNoBarrier.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Pathfinding
		};

		/// <summary>
		/// Resets only the A* scratch cells a path actually touched instead of clearing the whole node grid.
		/// </summary>
		/// <seealso cref="Patches.Verse_PathFinderJob_Execute"/>
		/// <seealso cref="Helpers.Pathfinding.OptimizedPathFinderJob"/>
		public OptimizationOption OptPathNodeReset { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PathNodeReset",
			Desc = "YaOpt.Setting.Option.PathNodeReset.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Pathfinding
		};

		/// <summary>
		/// Clears only the door/pawn overlay cells a path wrote instead of clearing the two whole-map arrays.
		/// </summary>
		/// <seealso cref="Patches.Verse_PathGridDoorsBlockedJob_Execute"/>
		/// <seealso cref="Helpers.Pathfinding.OptimizedDoorsJob"/>
		public OptimizationOption OptPathOverlaySparse { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PathOverlaySparse",
			Desc = "YaOpt.Setting.Option.PathOverlaySparse.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Pathfinding
		};

		/// <summary>
		/// Deduplicates the expanded cell deltas with a per-cell stamp array instead of hashing every
		/// <see cref="IntVec3"/> into a <c>HashSet</c>.
		/// </summary>
		/// <seealso cref="Patches.Verse_PathFinderMapData_GatherData"/>
		/// <seealso cref="Helpers.Pathfinding.CellDeltaStamp"/>
		public OptimizationOption OptPathGatherFast { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PathGatherFast",
			Desc = "YaOpt.Setting.Option.PathGatherFast.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Pathfinding
		};

		/// <summary>
		/// Allocates recycled path-grid buffers with <c>UninitializedMemory</c>; the grid job writes every
		/// cell, so the whole-map zero-fill is redundant.
		/// </summary>
		/// <seealso cref="Patches.Verse_PathFinder_GetOrCreateGridJobOutput"/>
		public OptimizationOption OptPathGridOutputUninit { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PathGridOutputUninit",
			Desc = "YaOpt.Setting.Option.PathGridOutputUninit.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Pathfinding
		};

		/// <summary>
		/// Sizes the path-grid job in chunks per worker thread instead of chunks per thread index, so
		/// the worker that finishes first does not have to run a second chunk on its own.
		/// </summary>
		/// <remarks>
		/// <c>UnityData.GetIdealBatchCount</c> divides by <c>ThreadIndexCount + 1</c> while the pool
		/// starts <c>ProcessorCount - 1</c> workers, so a grid pass takes about two chunk times. The
		/// replacement divides by four chunks per worker, matching the runtime's own
		/// <c>IdealBatchCount</c>. Only the <c>ScheduleGridJob</c> call site is rewritten; render
		/// preparation has the opposite requirement and keeps its own value.
		/// </remarks>
		/// <seealso cref="Patches.Verse_PathFinder_ScheduleGridJob"/>
		public OptimizationOption OptPathGridBatch { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PathGridBatch",
			Desc = "YaOpt.Setting.Option.PathGridBatch.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Pathfinding
		};

		/// <summary>
		/// Schedules the door/pawn overlay as a single by-value struct job instead of a class wrapped in a
		/// <c>ManagedJob</c> plus a dispose job, on both the batched and synchronous paths.
		/// </summary>
		/// <seealso cref="Patches.Verse_PathFinder_ScheduleBatchedPathJobs"/>
		/// <seealso cref="Patches.Verse_PathFinder_FindPathNow_DoorsJob"/>
		/// <seealso cref="Helpers.Pathfinding.DoorsOverlayScheduler"/>
		public OptimizationOption OptPathDoorsJobFast { get; } = new OptimizationOption
		{
			Name = "YaOpt.Setting.Option.PathDoorsJobFast",
			Desc = "YaOpt.Setting.Option.PathDoorsJobFast.Desc",
			Category = OptimizationCategory.Tps,
			SubCategory = OptimizationSubCategory.Pathfinding
		};

		/// <summary>
		/// Optimizations that are unavailable in RimWorld 1.7.
		/// </summary>
		/// <remarks>
		/// Multithreading and mod-compatibility optimizations are retired. The remaining entries
		/// duplicate behavior now built into 1.7, depend on the engine texture pipeline that 1.7
		/// replaced, or rely on pre-1.7 IL.
		/// </remarks>
		private static readonly HashSet<string> LockedOffOptimizations = new HashSet<string>(StringComparer.Ordinal)
		{
			// Multithreading
			nameof(OptParallelPawnTick),
			nameof(OptParallelWorkGiver),
			nameof(OptParallelThoughtUpdate),
			nameof(OptParallelPostMapTick),

			// Superseded by vanilla 1.7 or incompatible with the 1.7 engine.
			// The JIT inlines the vanilla getter chain to one field read, so mirroring it only adds a call.
			"OptFastTickReads",
			nameof(OptThingGetComp),
			nameof(OptMaterialGetColor),
			nameof(OptAppendThingHolders),
			nameof(OptFixTextureAtlas),
			nameof(OptRuntimeInfoCache),
			nameof(OptLazyTextureLoad),
		};

		private static void ApplyPlatformLock(OptimizationOption option)
		{
			if (!LockedOffOptimizations.Contains(option.SettingId))
				return;
			option.Flags |= OptimizationFlags.LockedOff;
			option.Default = false;
		}

		[Unsaved]
		private readonly List<OptimizationOption> _allOptimizations;

		/// <summary>
		/// Built once in the constructor. The list is never replaced or reordered after that, so a fresh
		/// <c>AsReadOnly()</c> wrapper per draw would only add garbage to every redraw.
		/// </summary>
		[Unsaved]
		private IReadOnlyList<OptimizationOption> _allOptimizationsView;

		[Unsaved]
		private readonly SettingsPanel _settingsPanel;

		/// <summary>
		/// The player's answer for each shared capability, keyed by <c>DuplicateCapability.Name</c> and
		/// stored as the <see cref="YaOpt.Helpers.DuplicateOwner"/> value. A capability present here is
		/// not asked about again - <c>Contested</c> ("later") included, because a window that cannot be
		/// cancelled needs "later" to be a real answer rather than a dismissal that comes back every launch.
		/// </summary>
		/// <remarks>
		/// Absent from older configuration files, so <see cref="ExposeData"/> always restores a dictionary.
		/// Answers are edited again from the settings page's recheck button, which opens the table over every
		/// row that is still answerable, answered ones included.
		/// </remarks>
		private Dictionary<string, int> _duplicateChoices = new Dictionary<string, int>(StringComparer.Ordinal);

		/// <summary>
		/// Snapshot of the last prompt's clickable set and row flags. When the live signature matches
		/// this value the question window is not shown again; a mismatch (new clickable row, field flip,
		/// parallel-axis flip, option flip) prompts once more.
		/// </summary>
		private string _duplicatePromptSignature;

		/// <summary>
		/// The player asked not to be asked about shared capabilities again. Saved answers and the
		/// resolver's defaults still apply every launch; only the question window is skipped.
		/// </summary>
		private bool _suppressDuplicateDialog;

		public IReadOnlyList<OptimizationOption> AllOptimizations => _allOptimizationsView;

		public bool DebugLogging
		{
			set => DebugOutput.Enabled = value;
			get => DebugOutput.Enabled;
		}

		public YaOptSettings()
		{
			_allOptimizations = new List<OptimizationOption>();
			var props = GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			foreach (var propertyInfo in props)
			{
				if (typeof(OptimizationOption).IsAssignableFrom(propertyInfo.PropertyType))
				{
					if (!(propertyInfo.GetValue(this) is OptimizationOption option))
					{
						// Should never happen
						continue;
					}
					_allOptimizations.Add(option);
					if (string.IsNullOrWhiteSpace(option.SettingId))
						option.SettingId = propertyInfo.Name;
					ApplyPlatformLock(option);
				}
			}

			_allOptimizations.Sort((a, b) =>
			{
				var i = a.Category.CompareTo(b.Category);
				if (i == 0)
				{
					// Group declaration order, then the key. The group is an enum, so the page reads in
					// the order the groups are meant to be read in, the same order in every language,
					// instead of in whatever order their keys happened to sort alphabetically.
					i = a.SubCategory.CompareTo(b.SubCategory);
					if (i == 0)
					{
						i = string.Compare(a.Name, b.Name, StringComparison.Ordinal);
					}
				}
				return i;
			});

			_allOptimizationsView = _allOptimizations.AsReadOnly();
			_settingsPanel = new SettingsPanel(this);
		}

		public override void ExposeData()
		{
			base.ExposeData();
			if (YaOptGlobal.IsLibraryLoaded && Scribe.mode == LoadSaveMode.Saving)
			{
				ValidateOptions();
			}
			foreach (var option in _allOptimizations)
			{
				if ((option.Flags & OptimizationFlags.DontSave) == 0)
				{
					Scribe_Values.Look(ref option._enabled, option.SettingId, option.Default);
					// The player's "on despite the conflict" answer rides with the option, so it survives
					// a launch that has no conflict at all.
					Scribe_Values.Look(ref option._conflictOverride,
						option.SettingId + ".conflictOverride", false);
					if (option.FuncExposeData != null)
						option.FuncExposeData(this);
				}
			}
			Scribe_Collections.Look(ref _duplicateChoices, "duplicateChoices", LookMode.Value, LookMode.Value);
			if (_duplicateChoices == null)
				_duplicateChoices = new Dictionary<string, int>(StringComparer.Ordinal);

			Scribe_Values.Look(ref _duplicatePromptSignature, "duplicatePromptSignature", null, false);
			Scribe_Values.Look(ref _suppressDuplicateDialog, "suppressDuplicateDialog", false);

			// An answered batch leaves no answerable row behind, so a stored signature that still lists a
			// clickable row cannot describe a state the player answered - it is what an earlier build wrote
			// when "later" was thrown away instead of stored, and trusting it would keep the question
			// closed over rows nobody ever answered. Dropping it costs one prompt.
			if (Scribe.mode == LoadSaveMode.LoadingVars && _duplicatePromptSignature != null
				&& SignatureListsClickableRow(_duplicatePromptSignature))
			{
				_duplicatePromptSignature = null;
				YaOptMod.Log("Discarded a prompt signature that still lists unanswered rows; asking again.");
			}

			if (YaOptGlobal.IsLibraryLoaded && Scribe.mode == LoadSaveMode.LoadingVars)
			{
				ValidateOptions();
			}
		}

		public void ValidateOptions()
		{
			foreach (var option in _allOptimizations)
			{
				option.Validate();
			}
		}

		/// <summary>
		/// Holds an option off because a foreign patch is attached to it. The stored value is left alone,
		/// so the player's own choice survives a launch that does not have the other mod and comes back
		/// intact when it returns; the hold itself is rebuilt by every detection pass.
		/// </summary>
		internal void HoldOffForConflict(string settingId)
		{
			if (CompatibilityDefines.CachedBannedOptimizations.Contains(settingId))
				return;

			FindOption(settingId)?.HoldOffForConflict();
		}

		/// <summary>
		/// Drops a conflict hold once the player's answer cleared the marker, so the option can come back
		/// without waiting for the next launch.
		/// </summary>
		internal void ClearConflictOff(string settingId)
		{
			FindOption(settingId)?.ClearConflictOff();
		}

		/// <summary>
		/// Looks an option up by <see cref="OptimizationOption.SettingId"/>. Linear over the registered
		/// options; used by the conflict-resolution pass and its dialog, never from a hot path.
		/// </summary>
		internal OptimizationOption FindOption(string settingId)
		{
			if (string.IsNullOrEmpty(settingId))
				return null;
			var options = _allOptimizations;
			for (var i = 0; i < options.Count; i++)
			{
				if (options[i].SettingId == settingId)
					return options[i];
			}
			return null;
		}

		/// <summary>
		/// The player's saved answer for a shared capability, or null when it was never answered.
		/// <c>Contested</c> ("later") is an answer like the other two: the window cannot be cancelled, so
		/// "later" is the closest thing to a dismissal and has to count as one, or it would be asked again
		/// on every launch.
		/// </summary>
		internal DuplicateOwner? GetDuplicateChoice(string capability)
		{
			if (string.IsNullOrEmpty(capability) || _duplicateChoices == null)
				return null;
			if (!_duplicateChoices.TryGetValue(capability, out var value))
				return null;
			if (value < (int)DuplicateOwner.Self || value > (int)DuplicateOwner.Contested)
				return null;
			return (DuplicateOwner)value;
		}

		internal void SetDuplicateChoice(string capability, DuplicateOwner choice)
		{
			if (string.IsNullOrEmpty(capability))
				return;
			if (_duplicateChoices == null)
				_duplicateChoices = new Dictionary<string, int>(StringComparer.Ordinal);
			_duplicateChoices[capability] = (int)choice;
		}

		/// <summary>
		/// True while the only reason this option is off is the hold the conflict check placed on it. Used to
		/// tell "we are holding it down and may let go" apart from "the player turned it off".
		/// </summary>
		internal bool IsPatchConflictDefaulted(string settingId)
		{
			var option = FindOption(settingId);
			return option != null && option.IsHeldOffByConflict;
		}

		/// <summary>Forgets one answered capability, so the question is asked again.</summary>
		internal void ClearDuplicateChoice(string capability)
		{
			if (string.IsNullOrEmpty(capability) || _duplicateChoices == null)
				return;
			_duplicateChoices.Remove(capability);
		}

		/// <summary>Forgets every answered capability; used when the whole page is reset.</summary>
		internal void ClearDuplicateChoices()
		{
			_duplicateChoices?.Clear();
			_duplicatePromptSignature = null;
		}

		/// <summary>Last signature the prompt was answered against; null until the first prompt.</summary>
		internal string DuplicatePromptSignature
		{
			get => _duplicatePromptSignature;
			set => _duplicatePromptSignature = value;
		}

		/// <summary>Forgets the stored signature, so the next menu scan compares against a fresh state.</summary>
		internal void ClearDuplicatePromptSignature()
		{
			_duplicatePromptSignature = null;
		}

		/// <summary>
		/// Reads the <c>name|clickable|fields|blocked|selfOn</c> segments and reports whether any of them
		/// still says a row was answerable. Parsed by hand: this runs once on load, the format is ours and
		/// fixed, and the settings object must not depend on the resolver for it.
		/// </summary>
		private static bool SignatureListsClickableRow(string signature)
		{
			var segments = signature.Split(';');
			// Segment 0 is the row count, not a row.
			for (var i = 1; i < segments.Length; i++)
			{
				var segment = segments[i];
				var first = segment.IndexOf('|');
				if (first < 0)
					continue;
				var second = segment.IndexOf('|', first + 1);
				if (second <= first + 1)
					continue;
				if (segment.Substring(first + 1, second - first - 1) == "1")
					return true;
			}
			return false;
		}

		/// <summary>
		/// When true the compatibility question window is never opened; the answers already stored and
		/// the resolver's own defaults keep applying. Read on the main menu, written from the window's
		/// "do not ask again" switch and from the mod settings page.
		/// </summary>
		internal bool SuppressDuplicateDialog
		{
			get => _suppressDuplicateDialog;
			set => _suppressDuplicateDialog = value;
		}

		public void DoSettingsWindowContents(Rect inRect)
		{
			// The note this produces is read by the rows below, so the page that shows it is the place to
			// ask. A running colony pays nothing for it.
			DuplicateResolver.RefreshRuntimeSkipReasons();
			_settingsPanel.Draw(inRect);
		}
	}
}
