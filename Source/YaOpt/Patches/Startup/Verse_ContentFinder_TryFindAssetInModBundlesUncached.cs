using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Skips mods that have no loaded asset bundles inside
	/// <c>ContentFinder&lt;T&gt;.TryFindAssetInModBundlesUncached</c>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Vanilla walks every running mod from the last one backwards and builds two candidate path
	/// prefixes for each (<c>Path.Combine("Assets\Data", FolderName)</c> and the
	/// <c>PackageIdPlayerFacing</c> variant) before it enumerates that mod's
	/// <c>loadedAssetBundles</c>. On a large mod list most mods ship no asset bundles, so the loop
	/// allocates two strings per bundle-less mod on every uncached lookup. The transpiler prepends a
	/// guard that jumps past the loop body to the decrement when the mod's bundle list is empty, so
	/// only mods that can contribute are visited. The lookup order, candidates and results are
	/// unchanged.
	/// </para>
	/// <para>
	/// The method sits on the generic <see cref="ContentFinder{T}"/> type. The target is the closed
	/// <see cref="Texture2D"/> instantiation, and the guard is type-agnostic: it only reads
	/// <c>ModContentPack.assetBundles.loadedAssetBundles.Count</c>, so reference-type sharing with
	/// the audio clip and shader instantiations stays correct either way. Because those three closed
	/// instantiations share one native method body, a foreign transpiler attached to any of them can
	/// change what the loop does here; <c>PatchConflictDetector</c> checks all three patch tables and
	/// holds this option off when one is found.
	/// </para>
	/// <para>
	/// The whole expected loop shape is validated before anything is changed: one
	/// <c>mods[i].FolderName</c> prefix build sequence and one matching loop decrement after it,
	/// both outside every exception block. A mismatch, a missing <see cref="ILGenerator"/> or an
	/// unexpected exception leaves the method untouched, reports the failure on the option row and
	/// logs a warning. The insertion is one atomic <c>InsertRange</c> with the body head's incoming
	/// labels and blocks moved onto the guard's first instruction.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptSkipBundlelessMods"/>
	[HarmonyPatch]
	internal static class Verse_ContentFinder_TryFindAssetInModBundlesUncached
	{
		private const string SkippedKey = "YaOpt.Setting.Option.SkipBundlelessMods.Skipped";

		// A private method on the generic ContentFinder<T> type, so nameof cannot reach it.
		private const string MethodName = "TryFindAssetInModBundlesUncached";

		// Locals of ContentFinder<T>.TryFindAssetInModBundlesUncached as emitted by the current
		// compiler: [1] List<ModContentPack> mods, [2] string "Assets\Data", [4] int index,
		// [5] string folder prefix. The anchors below match these exact slots, so a compiler that
		// renumbers its locals makes the match fail and the method fall back to vanilla.
		private const int LOCAL_MODS = 1;
		private const int LOCAL_PATH = 2;
		private const int LOCAL_INDEX = 4;
		private const int LOCAL_FOLDER_PREFIX = 5;

		// "Item" is the default indexer property of List<T>; C# has no nameof expression for it.
		private static readonly MethodInfo ListItemGetter =
			AccessTools.PropertyGetter(typeof(List<ModContentPack>), "Item");

		private static readonly MethodInfo FolderNameGetter =
			AccessTools.PropertyGetter(typeof(ModContentPack), nameof(ModContentPack.FolderName));

		private static readonly MethodInfo PathCombine =
			typeof(Path).GetMethod(nameof(Path.Combine), new[] { typeof(string), typeof(string) });

		private static readonly MethodInfo ShouldVisitHelper =
			AccessTools.Method(typeof(Verse_ContentFinder_TryFindAssetInModBundlesUncached),
				nameof(ShouldVisitMod));

		// The last skip reason this patch wrote, so a successful install clears only its own report
		// and never wipes a reason another detector placed on the same option.
		private static string _writtenSkipReason;

		/// <summary>
		/// Target is resolved explicitly so a missing member skips this patch instead of failing the
		/// whole patch pass.
		/// </summary>
		static MethodBase TargetMethod()
		{
			return AccessTools.Method(typeof(ContentFinder<Texture2D>), MethodName,
				new[] { typeof(string) });
		}

		static bool Prepare()
		{
			if (!YaOptGlobal.Settings.OptSkipBundlelessMods.Enabled)
			{
				ReportSkip(string.Empty);
				return false;
			}

			if (TargetMethod() == null || ListItemGetter == null || FolderNameGetter == null ||
				PathCombine == null || ShouldVisitHelper == null)
			{
				YaOptMod.Warning("Skip bundle-less mods: ContentFinder<Texture2D>." + MethodName +
					" or one of its loop operands could not be resolved; the option is inactive.");
				ReportSkipped();
				return false;
			}

			ReportSkip(string.Empty);
			return true;
		}

		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
			ILGenerator generator, MethodBase __originalMethod)
		{
			var list = new List<CodeInstruction>(instructions);
			try
			{
				if (generator == null)
				{
					Fail("no ILGenerator was provided", __originalMethod);
					return list;
				}

				var bodyIndex = FindLoopBodyStart(list);
				if (bodyIndex < 0)
				{
					Fail("the mod loop body was not found", __originalMethod);
					return list;
				}

				var decrementIndex = FindLoopDecrement(list, bodyIndex);
				if (decrementIndex < 0)
				{
					Fail("the loop decrement was not found after the loop body", __originalMethod);
					return list;
				}

				// The guard branches past the foreach's try block to the decrement instruction. Both
				// the body head sequence and the decrement sequence must stay outside every exception
				// block for that branch and the inserted guard to be legal, and the loop back edge
				// must still target the body head.
				for (var i = bodyIndex; i < bodyIndex + 7; i++)
				{
					if (list[i].blocks.Count != 0)
					{
						Fail("the loop body head belongs to an exception block", __originalMethod);
						return list;
					}
				}

				for (var i = decrementIndex; i < decrementIndex + 4; i++)
				{
					if (list[i].blocks.Count != 0)
					{
						Fail("the loop decrement belongs to an exception block", __originalMethod);
						return list;
					}
				}

				if (list[bodyIndex].labels.Count == 0)
				{
					Fail("the loop body head has no incoming branch target", __originalMethod);
					return list;
				}

				var continueLabel = generator.DefineLabel();
				var skipLabel = generator.DefineLabel();

				var guard = new[]
				{
					CodeInstruction.LoadLocal(LOCAL_MODS),
					CodeInstruction.LoadLocal(LOCAL_INDEX),
					new CodeInstruction(OpCodes.Call, ShouldVisitHelper),
					new CodeInstruction(OpCodes.Brtrue, continueLabel),
					new CodeInstruction(OpCodes.Br, skipLabel)
				};

				// Every check has passed; move the branch targets and exception blocks in one step
				// and insert the guard.
				guard[0].labels.AddRange(list[bodyIndex].labels);
				guard[0].blocks.AddRange(list[bodyIndex].blocks);
				list[bodyIndex].labels.Clear();
				list[bodyIndex].blocks.Clear();
				list[bodyIndex].labels.Add(continueLabel);
				list[decrementIndex].labels.Add(skipLabel);

				list.InsertRange(bodyIndex, guard);

				YaOptMod.Debug("Skip bundle-less mods: guarded the mod loop in " +
					DescribeTarget(__originalMethod) + ".");
				ReportSkip(string.Empty);
				return list;
			}
			catch (Exception ex)
			{
				// An unexpected failure must not abort the whole patch pass through Patcher's
				// global error path; keep vanilla behavior and expose the skip on this option's row.
				YaOptMod.Warning("Skip bundle-less mods: unexpected error while rewriting " +
					DescribeTarget(__originalMethod) + ": " + ex + "; leaving the method unchanged.");
				ReportSkipped();
				return list;
			}
		}

		/// <summary>
		/// True when the mod has at least one loaded asset bundle. Kept as a helper so the transpiler
		/// only rewrites the branch into one call and never touches the generic type argument.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		internal static bool ShouldVisitMod(List<ModContentPack> mods, int index)
		{
			return mods[index].assetBundles.loadedAssetBundles.Count != 0;
		}

		/// <summary>
		/// Finds the single <c>Path.Combine(path, mods[i].FolderName)</c> prefix build that opens the
		/// mod loop body. Returns -1 unless the exact seven-instruction sequence occurs once.
		/// </summary>
		private static int FindLoopBodyStart(List<CodeInstruction> list)
		{
			var match = -1;
			for (var i = 0; i + 6 < list.Count; i++)
			{
				if (!IsLoadLocal(list[i], LOCAL_PATH) ||
					!IsLoadLocal(list[i + 1], LOCAL_MODS) ||
					!IsLoadLocal(list[i + 2], LOCAL_INDEX) ||
					list[i + 3].opcode != OpCodes.Callvirt ||
					!Equals(list[i + 3].operand, ListItemGetter) ||
					list[i + 4].opcode != OpCodes.Callvirt ||
					!Equals(list[i + 4].operand, FolderNameGetter) ||
					list[i + 5].opcode != OpCodes.Call ||
					!Equals(list[i + 5].operand, PathCombine) ||
					!IsStoreLocal(list[i + 6], LOCAL_FOLDER_PREFIX))
				{
					continue;
				}

				if (match >= 0)
					return -1;
				match = i;
			}

			return match;
		}

		/// <summary>
		/// Finds the single <c>index--</c> sequence (<c>ldloc index; ldc.i4.1; sub; stloc index</c>)
		/// after the given loop body start. Returns -1 unless exactly one such sequence exists.
		/// </summary>
		private static int FindLoopDecrement(List<CodeInstruction> list, int bodyIndex)
		{
			var match = -1;
			for (var i = bodyIndex + 7; i + 3 < list.Count; i++)
			{
				if (!IsLoadLocal(list[i], LOCAL_INDEX) ||
					list[i + 1].opcode != OpCodes.Ldc_I4_1 ||
					list[i + 2].opcode != OpCodes.Sub ||
					!IsStoreLocal(list[i + 3], LOCAL_INDEX))
				{
					continue;
				}

				if (match >= 0)
					return -1;
				match = i;
			}

			return match;
		}

		private static bool IsLoadLocal(CodeInstruction code, int index)
		{
			var opcode = code.opcode;
			if (opcode == OpCodes.Ldloc_0)
				return index == 0;
			if (opcode == OpCodes.Ldloc_1)
				return index == 1;
			if (opcode == OpCodes.Ldloc_2)
				return index == 2;
			if (opcode == OpCodes.Ldloc_3)
				return index == 3;
			if (opcode == OpCodes.Ldloc_S || opcode == OpCodes.Ldloc)
				return code.LocalIndex() == index;
			return false;
		}

		private static bool IsStoreLocal(CodeInstruction code, int index)
		{
			var opcode = code.opcode;
			if (opcode == OpCodes.Stloc_0)
				return index == 0;
			if (opcode == OpCodes.Stloc_1)
				return index == 1;
			if (opcode == OpCodes.Stloc_2)
				return index == 2;
			if (opcode == OpCodes.Stloc_3)
				return index == 3;
			if (opcode == OpCodes.Stloc_S || opcode == OpCodes.Stloc)
				return code.LocalIndex() == index;
			return false;
		}

		private static string DescribeTarget(MethodBase original)
		{
			return original != null
				? original.ToString()
				: "ContentFinder<T>." + MethodName;
		}

		private static void Fail(string reason, MethodBase original)
		{
			YaOptMod.Warning("Skip bundle-less mods: " + reason + " in " + DescribeTarget(original) +
				"; leaving the method unchanged.");
			ReportSkipped();
		}

		/// <summary>
		/// Mirrors this patch's install/fallback into its own settings row without touching the
		/// option switch. A successful install only clears a reason this patch wrote itself.
		/// </summary>
		private static void ReportSkip(string reason)
		{
			var option = YaOptGlobal.Settings?.OptSkipBundlelessMods;
			if (option == null)
				return;

			var text = reason ?? string.Empty;
			if (text.Length == 0)
			{
				if (option.RuntimeSkipReason.Length == 0 ||
					_writtenSkipReason != option.RuntimeSkipReason)
				{
					return;
				}

				_writtenSkipReason = null;
				option.RuntimeSkipReason = string.Empty;
				YaOptGlobal.InvalidateMarkers();
				return;
			}

			_writtenSkipReason = text;
			if (option.RuntimeSkipReason == text)
				return;

			option.RuntimeSkipReason = text;
			YaOptGlobal.InvalidateMarkers();
		}

		private static void ReportSkipped()
		{
			// Prepare runs during mod construction, before language metadata loads; keep a plain
			// fallback text for that window so the report never asks the translator for a key it
			// cannot resolve yet.
			var text = LanguageDatabase.activeLanguage != null
				? SkippedKey.Translate().ToString()
				: "ContentFinder bundle lookup mod-loop skip skipped; vanilla behavior is kept.";
			ReportSkip(text);
		}
	}
}