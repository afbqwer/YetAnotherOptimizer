using System;
using HarmonyLib;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Opens a thread-local transform cache at the start of every <see cref="PawnRenderTree.ParallelPreDraw"/>
	/// call and releases it in the finalizer, which also runs when the original method throws.
	/// </summary>
	/// <remarks>
	/// <c>ParallelPreDraw</c> runs on Unity job worker threads for the map and on the main thread for
	/// portrait baking, and several worker threads run it concurrently. The cache is therefore thread-local
	/// rather than keyed by one global stamp: each pass sees exactly its own entries. The finalizer is used
	/// instead of a postfix so an exception cannot leave a pass cache behind on a pooled worker thread.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptRenderNodeTransformCache"/>
	[HarmonyPatch(typeof(PawnRenderTree))]
	[HarmonyPatch(nameof(PawnRenderTree.ParallelPreDraw))]
	internal static class Verse_PawnRenderTree_ParallelPreDraw_RenderTransformCache
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptRenderNodeTransformCache.Enabled &&
				!PawnTransformCache.BlockedByForeignPatches;
		}

		static void Prefix(out bool __state)
		{
			// __state records that this prefix actually ran: another prefix returning false before this one
			// skips it, and the finalizer must then leave the thread-local cache untouched.
			__state = true;
			PawnTransformCache.BeginPass();
		}

		static Exception Finalizer(Exception __exception, bool __state)
		{
			if (__state)
				PawnTransformCache.EndPass();
			return __exception;
		}
	}
}