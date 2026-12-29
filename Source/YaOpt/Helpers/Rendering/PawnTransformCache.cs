using System;
using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Per-pass transform cache for <see cref="PawnRenderTree.ParallelPreDraw"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Every draw request in a pass is prepared with the same <see cref="PawnDrawParms"/>, so an ancestor
	/// node's <see cref="PawnRenderNode.GetTransform"/> result is identical for each request whose
	/// ancestor chain walks through it. Vanilla calls <c>GetTransform</c> once per request per ancestor,
	/// re-running the virtual worker calls and the head offset math for the shared chain.
	/// </para>
	/// <para>
	/// The cache is per thread and lives only for the duration of one <c>ParallelPreDraw</c> call.
	/// <c>ParallelPreDraw</c> runs on Unity job worker threads for the map and on the main thread for
	/// portrait baking, and several worker threads call it at the same time, so a global pass stamp
	/// cannot be shared between passes: every pass gets its own dictionary cleared at the next pass.
	/// No node field is touched, so a node accessed from two threads never races on cached state.
	/// </para>
	/// <para>
	/// Nodes whose worker or sub-worker comes from another assembly are never cached: a modded worker
	/// may carry per-call state, so it always runs vanilla. If a foreign patch touches the transform
	/// chain, the patches are not installed at all (see <c>PatchConflictDetector</c>).
	/// </para>
	/// </remarks>
	public static class PawnTransformCache
	{
		private struct Snapshot
		{
			public Vector3 Offset;
			public Vector3 Pivot;
			public Quaternion Rotation;
			public Vector3 Scale;
		}

		[ThreadStatic] private static Dictionary<PawnRenderNode, Snapshot> _cache;

		[ThreadStatic] private static Stack<Dictionary<PawnRenderNode, Snapshot>> _saved;

		[ThreadStatic] private static Stack<Dictionary<PawnRenderNode, Snapshot>> _pool;

		private static bool _blockedByForeignPatches;

		private static string _appliedSkipNote;

		private const string SkipFallback =
			"Render transform cache did not match PawnRenderTree.TryGetMatrix; vanilla behavior kept this session.";

		internal static bool BlockedByForeignPatches => _blockedByForeignPatches;

		/// <summary>
		/// Records the result of the startup conflict check. While blocked, the patches do not install,
		/// so <see cref="BeginPass"/> never runs and <see cref="GetTransform"/> takes the vanilla path.
		/// </summary>
		internal static void SetBlockedByForeignPatches(bool blocked)
		{
			_blockedByForeignPatches = blocked;
		}

		internal static void ReportSkipped()
		{
			var option = YaOptMod.Instance?.Settings?.OptRenderNodeTransformCache;
			RuntimeSkipNote.Apply(option, false, ref _appliedSkipNote, SkipFallback);
		}

		internal static void ClearSkipped()
		{
			var option = YaOptMod.Instance?.Settings?.OptRenderNodeTransformCache;
			RuntimeSkipNote.Apply(option, true, ref _appliedSkipNote, SkipFallback);
		}

		/// <summary>
		/// Opens a pass on the calling thread. Nested passes on the same thread keep their outer cache.
		/// </summary>
		internal static void BeginPass()
		{
			if (_blockedByForeignPatches)
				return;

			if (_cache != null)
			{
				if (_saved == null)
					_saved = new Stack<Dictionary<PawnRenderNode, Snapshot>>(2);
				_saved.Push(_cache);
			}

			Dictionary<PawnRenderNode, Snapshot> next;
			if (_pool != null && _pool.Count > 0)
			{
				next = _pool.Pop();
				next.Clear();
			}
			else
			{
				next = new Dictionary<PawnRenderNode, Snapshot>(64);
			}

			_cache = next;
		}

		/// <summary>
		/// Closes the pass on the calling thread and returns the dictionary to the thread-local pool.
		/// </summary>
		internal static void EndPass()
		{
			if (_blockedByForeignPatches)
				return;

			var done = _cache;
			if (done == null)
				return;

			_cache = _saved != null && _saved.Count > 0 ? _saved.Pop() : null;
			done.Clear();
			if (_pool == null)
				_pool = new Stack<Dictionary<PawnRenderNode, Snapshot>>(2);
			_pool.Push(done);
		}

		/// <summary>
		/// Static receiver replacement for <c>PawnRenderNode.GetTransform(PawnDrawParms, out ...)</c> in
		/// <c>PawnRenderTree.TryGetMatrix</c>.
		/// </summary>
		internal static void GetTransform(PawnRenderNode node, PawnDrawParms parms,
			out Vector3 offset, out Vector3 pivot, out Quaternion rotation, out Vector3 scale)
		{
			var cache = _cache;
			if (cache == null)
			{
				node.GetTransform(parms, out offset, out pivot, out rotation, out scale);
				return;
			}

			if (cache.TryGetValue(node, out var snapshot))
			{
				offset = snapshot.Offset;
				pivot = snapshot.Pivot;
				rotation = snapshot.Rotation;
				scale = snapshot.Scale;
				return;
			}

			node.GetTransform(parms, out offset, out pivot, out rotation, out scale);
			if (!IsVanillaWorkers(node))
				return;

			cache[node] = new Snapshot
			{
				Offset = offset,
				Pivot = pivot,
				Rotation = rotation,
				Scale = scale
			};
		}

		private static bool IsVanillaWorkers(PawnRenderNode node)
		{
			var vanilla = typeof(PawnRenderNodeWorker).Assembly;
			var worker = node.Worker;
			if (worker == null || worker.GetType().Assembly != vanilla)
				return false;

			var subWorkers = node.Props?.SubWorkers;
			if (subWorkers == null)
				return false;

			for (var i = 0; i < subWorkers.Count; i++)
			{
				var subWorker = subWorkers[i];
				if (subWorker == null || subWorker.GetType().Assembly != vanilla)
					return false;
			}
			return true;
		}
	}
}