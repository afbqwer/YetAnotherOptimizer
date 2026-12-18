using System;
using System.Collections.Generic;
using System.Reflection;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Static, fail-closed classification of a <see cref="HediffDef"/> as cosmetic-neutral for the portrait
	/// invalidation that <c>HediffSet.DirtyCache</c> skips.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>DirtyCache</c> carries no argument saying which hediff changed, so the test cannot be "this
	/// change is harmless". The defensible sufficient condition is the whole set: every hediff the pawn
	/// currently carries fails to change how it looks in the portrait. When that holds, the portrait mark
	/// cannot turn a correct picture stale, so skipping it is observationally identical to vanilla.
	/// </para>
	/// <para>
	/// A def is counted appearance-affecting on the first matching signal below; anything unknown, null
	/// or ambiguous fails closed. The per-def answer is cached because defs are fixed after startup; the
	/// hot path is one linear walk over <c>hediffSet.hediffs</c> plus an O(1) dictionary lookup per def,
	/// with no closure and no per-call collection allocation.
	/// </para>
	/// <para>
	/// Appearance signals read from the def (verified against the 1.7 assembly):
	/// <list type="bullet">
	/// <item><c>renderNodeProperties</c> (exposed via <see cref="HediffDef.RenderNodeProperties"/>):
	/// Pawn render nodes attached to the pawn's render tree. Non-empty means the hediff visibly shapes
	/// the body/head/hair render.</item>
	/// <item><c>addedPartProps</c>: definition of an added/prosthetic body part, whose graphic replaces
	/// the natural one.</item>
	/// <item><c>skinShader</c>: custom skin material shader; part of vanilla's own
	/// <c>HasDefinedGraphicProperties</c> test.</item>
	/// <item><c>skinColorOverride</c> / <c>skinColorTint</c> (+ <c>skinColorTintStrength</c>): skin color
	/// consumed by <c>HediffSet.GetSkinColor</c> while render nodes pick their material.</item>
	/// <item><c>hairColorOverride</c>: writes the pawn story's hair color at add time and forces a render
	/// tree recache.</item>
	/// <item><c>forceRenderTreeRecache</c>: vanilla forces a full render-tree rebuild when this hediff
	/// leaves the body, which only matters for a visual source.</item>
	/// <item>hediff class is <see cref="Hediff_MissingPart"/>, <see cref="Hediff_Implant"/> or
	/// <see cref="Hediff_AddedPart"/> (or a subclass). Missing parts remove body graphics; implants and
	/// added parts install them. The 1.7 chain is
	/// <c>Hediff_AddedPart : Hediff_Implant : HediffWithComps : Hediff</c>; each type is tested with
	/// <c>IsAssignableFrom</c> so the plain implant case is caught even though it sits above the added
	/// part class.</item>
	/// <item>an invisibility comp (<see cref="HediffComp_Invisibility"/>): it drives renderer visibility
	/// and alpha, and calls <c>SetAllGraphicsDirty</c> on itself.</item>
	/// </list>
	/// </para>
	/// <para>
	/// Fields treated as appearance signals <i>in addition</i> to the render data above:
	/// <list type="bullet">
	/// <item><c>displayWound</c>: a wound is drawn into the portrait. <c>PawnRenderNodeWorker_OverlayWounds</c>
	/// is a portrait render node (it appears in <c>PawnRenderTreeDefs.xml</c> for the body and head trees),
	/// and vanilla's own <c>Hediff_Injury.PostRemoved</c> calls <c>WoundOverlays.ClearCache()</c> and
	/// <c>PortraitsCache.SetDirty(pawn)</c> for exactly that reason. A def that shows a wound is therefore
	/// never neutral, whatever its class.</item>
	/// <item><c>woundAnchorRange</c>: a non-zero range anchors that wound overlay on the body. Same
	/// conclusion; a null or zero range declares no anchor.</item>
	/// </list>
	/// </para>
	/// <para>
	/// Fields deliberately <i>not</i> treated as appearance signals:
	/// <list type="bullet">
	/// <item><c>injuryProps</c>: pain, bleed and label data only; no graphic channel.</item>
	/// <item><c>organicAddedBodypart</c>, <c>countsAsAddedPartOrImplant</c>, <c>defaultInstallPart</c>:
	/// classification and install-site metadata, not graphics by themselves. The visual source, when one
	/// exists, is <c>addedPartProps</c> and the part def, which is checked above.</item>
	/// <item>stage data on <c>stages</c>: no vanilla stage carries a graphic or color field; visibility
	/// flags there are health-window UI, not portrait rendering.</item>
	/// </list>
	/// </para>
	/// <para>
	/// Two tiers, split by how much a class from another assembly is trusted, because the def-data proof
	/// is the same for both and the class is the only remaining unknown:
	/// <list type="bullet">
	/// <item><b>Conservative</b> (the shipped sub-default) requires every rejected-looking hedge to come
	/// from the game assembly: the hediff class and every comp class must be vanilla. Vanilla classes that
	/// declare no visual channel - diseases, addictions, drug highs, the three wound-free injury defs - are
	/// neutral, so the tier has a real population instead of being empty as an injury-only whitelist would
	/// now be.</item>
	/// <item><b>Aggressive</b> additionally accepts a hediff class or comp class from another assembly on
	/// the same def-data proof, so a modded flu, addiction or plain timed buff stops re-rendering. A foreign
	/// class that does draw would have to declare it in the def (render nodes, added part, skin or hair
	/// color) or carry the invisibility comp, and both are rejected before the class is looked at; a class
	/// that draws in its own code without declaring anything is the residual risk this tier accepts.</item>
	/// </list>
	/// </para>
	/// <para>
	/// A verdict is only half of the answer. <c>DirtyCache</c> does not say what changed, so the set verdict
	/// alone misses the frame where a set stops being all-neutral: when the last appearance-carrying hediff
	/// leaves, the remaining set is neutral, the mark would be skipped, and the portrait would keep the
	/// wound that just disappeared. The last verdict is therefore remembered per pawn and a change of
	/// verdict forces one mark, which is precisely the vanilla behaviour for a set that changed.
	/// </para>
	/// <para>
	/// Non-hediff portrait sources (apparel, equipment, headgear, genes, body/head type, hair, health
	/// state) each invalidate the portrait through their own notification point; this gate removes only the
	/// hediff-driven <c>PortraitsCache.SetDirty</c> mark. Those paths are left in place, so a portrait
	/// whose other source changed is still marked stale by that source's own dirty call.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptHediffPortraitSkip"/>
	/// <seealso cref="YaOptSettings.HediffPortraitSkipAggressive"/>
	internal static class HediffAppearanceClassifier
	{
		private static readonly Assembly VanillaAssembly = typeof(Hediff).Assembly;

		private static readonly Type MissingPartType = typeof(Hediff_MissingPart);
		private static readonly Type ImplantType = typeof(Hediff_Implant);
		private static readonly Type AddedPartType = typeof(Hediff_AddedPart);
		private static readonly Type InvisibilityCompType = typeof(HediffComp_Invisibility);

		private const byte ConservativeNeutral = 1;
		private const byte AggressiveNeutral = 2;

		/// <summary>
		/// Per-def cached answers, one bit per mode. Defs are reference-stable after startup; a hot reload
		/// replaces the def instance and the key follows it.
		/// </summary>
		private static readonly Dictionary<HediffDef, byte> ResultCache =
			new Dictionary<HediffDef, byte>(128);

		/// <summary>
		/// Last all-neutral verdict per pawn, keyed by <c>thingIDNumber</c> so the entry dies with the pawn
		/// on the next save load and holds no pawn reference.
		/// </summary>
		private static readonly Dictionary<int, bool> LastVerdict = new Dictionary<int, bool>(256);

		private const int VerdictPruneThreshold = 4096;

		static HediffAppearanceClassifier()
		{
			UpdateCallbackHelper.RegisterClearCacheCallback(Reset);
		}

		/// <summary>
		/// Drops every cached per-def answer and per-pawn verdict. Registered as a clear-cache callback, so
		/// a new game or a save load starts from scratch and stale <c>thingIDNumber</c> keys cannot collide
		/// with the pawns of the next save.
		/// </summary>
		internal static void Reset()
		{
			ResultCache.Clear();
			LastVerdict.Clear();
		}

		/// <summary>
		/// True when the portrait mark raised for this set can be dropped. A set is only skipped while its
		/// verdict is all-neutral <i>and</i> its previous verdict was all-neutral too, so the frame where the
		/// last appearance-carrying hediff leaves still marks once.
		/// </summary>
		internal static bool ShouldSkip(HediffSet set, bool aggressive)
		{
			var allNeutral = AllNeutral(set, aggressive);

			var pawn = set.pawn;
			if (pawn == null)
				return allNeutral;

			var id = pawn.thingIDNumber;
			if (!LastVerdict.TryGetValue(id, out var previous))
			{
				if (LastVerdict.Count >= VerdictPruneThreshold)
					LastVerdict.Clear();
				LastVerdict[id] = allNeutral;
				return allNeutral;
			}

			if (previous == allNeutral)
				return allNeutral;

			// The verdict flipped. Either a set that was all-invisible gained something visible, or the
			// last visible hediff went away; both mean the drawn portrait is one change behind, so mark.
			LastVerdict[id] = allNeutral;
			return false;
		}

		/// <summary>
		/// True when every hediff on <paramref name="set"/> is cosmetic-neutral under the active mode.
		/// One linear walk; no allocations.
		/// </summary>
		internal static bool AllNeutral(HediffSet set, bool aggressive)
		{
			var hediffs = set.hediffs;
			for (var i = 0; i < hediffs.Count; i++)
			{
				if (!IsNeutral(hediffs[i].def, aggressive))
					return false;
			}
			return true;
		}

		/// <summary>
		/// True when <paramref name="def"/> cannot change how the pawn looks in the portrait. Any null or
		/// ambiguous answer fails closed as appearance-affecting.
		/// </summary>
		internal static bool IsNeutral(HediffDef def, bool aggressive)
		{
			if (def == null)
				return false;

			var bit = aggressive ? AggressiveNeutral : ConservativeNeutral;
			if (ResultCache.TryGetValue(def, out var cached))
				return (cached & bit) != 0;

			var neutral = Evaluate(def, aggressive);
			ResultCache[def] = (byte)(cached | (neutral ? bit : 0));
			return neutral;
		}

		private static bool Evaluate(HediffDef def, bool aggressive)
		{
			var cls = def.hediffClass;
			if (cls == null)
				return false;

			// Missing parts, implants and added parts reshape the body and its render tree.
			if (MissingPartType.IsAssignableFrom(cls) || ImplantType.IsAssignableFrom(cls) ||
				AddedPartType.IsAssignableFrom(cls))
			{
				return false;
			}

			// Render nodes attached to the pawn tree; the added-part body; custom skin material/color;
			// hair color override; the vanilla "forces a tree recache" marker.
			if (!def.RenderNodeProperties.NullOrEmpty())
				return false;
			if (def.addedPartProps != null)
				return false;
			if (def.skinShader != null)
				return false;
			if (def.skinColorOverride.HasValue || def.skinColorTint.HasValue)
				return false;
			if (def.hairColorOverride.HasValue)
				return false;
			if (def.forceRenderTreeRecache)
				return false;

			// A wound is drawn into the portrait: PawnRenderNodeWorker_OverlayWounds is a portrait render
			// node, and vanilla's Hediff_Injury.PostRemoved marks the portrait itself when an injury goes
			// away. A def that displays a wound, or anchors one on the body, is appearance for either
			// class.
			if (def.displayWound)
				return false;
			if (def.woundAnchorRange.HasValue && def.woundAnchorRange.Value != 0f)
				return false;

			var comps = def.comps;
			if (comps != null)
			{
				for (var i = 0; i < comps.Count; i++)
				{
					var comp = comps[i];
					if (comp == null)
						continue;

					var compClass = comp.compClass ?? comp.GetType();

					// The invisibility comp drives renderer visibility and alpha.
					if (InvisibilityCompType.IsAssignableFrom(compClass))
						return false;

					// Conservative still rejects comp classes defined outside the vanilla assembly.
					if (!aggressive && compClass.Assembly != VanillaAssembly)
						return false;
				}
			}

			// Class tier. Conservative trusts only classes the game itself ships; aggressive also trusts a
			// foreign class that made the same def-data promises above.
			if (!aggressive && cls.Assembly != VanillaAssembly)
				return false;

			return true;
		}
	}
}
