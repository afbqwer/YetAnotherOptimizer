#if YAOPT_RENDER_PROBE
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using HarmonyLib;
using Waylith.Graphics.Meshes;
using Waylith.Rendering;

namespace YaOpt.Helpers
{
	/// <summary>
	/// One-shot micro-benchmark that splits the per-command cost of the
	/// <c>MapRenderFeature.CaptureFrame</c> draw-item loop into its parts.
	/// </summary>
	/// <remarks>
	/// The frame profiler reports roughly 900 ns per draw command for that loop, which is far
	/// more than the work inside <c>DrawItemFactory.TryMake</c> can account for. The profiler
	/// cannot answer where the time goes either: the Harmony patches it installs on
	/// <c>TryMake</c> are part of what it measures. This benchmark walks the same command array
	/// through paths that differ only in how much instrumentation they pass through:
	///
	/// <list type="bullet">
	/// <item><c>bare</c> — array walk and one field read per element.</item>
	/// <item><c>cache</c> — the direct <see cref="MapDrawItemCache"/> lookups, no Harmony.</item>
	/// <item><c>rent</c> — <c>FinalDrawItem.Rent</c> plus <c>Return</c> through a cached delegate.</item>
	/// <item><c>trymake</c> — the real <c>DrawItemFactory.TryMake</c> with every patch applied.</item>
	/// </list>
	///
	/// <c>trymake - cache - (rent - bare)</c> is instrumentation plus list bookkeeping;
	/// <c>cache - bare</c> is what the two memo tables actually cost. It runs twice at startup
	/// and then never again, so the log carries the numbers without affecting normal play.
	///
	/// Diagnostic only: compiled only into a probe build (<c>YAOPT_RENDER_PROBE</c>), alongside the
	/// map-render profiler it measures.
	/// </remarks>
	/// <seealso cref="Patches.Waylith_MeshDrawSubmission_Bench"/>
	internal static class MapRenderMicroBench
	{
		private const int WarmupRounds = 2;

		private const int SampleRounds = 5;

		private const int FirstFrame = 600;

		private const int RepeatFrames = 1800;

		private const int MaxRuns = 2;

		/// <summary>
		/// Matches the transparent cut-off in <c>TransparentDepthOrder.Compute</c>.
		/// </summary>
		private const int TransparentQueueMax = 2500;

		private static int _framesUntilRun = FirstFrame;

		private static int _runsLeft = MaxRuns;

		/// <summary>
		/// Keeps the measured loops observable so the JIT cannot delete them.
		/// </summary>
		private static long _sink;

		private delegate FinalDrawItem RentDelegate(Matrix4x4 matrix, byte passId,
			MeshDrawGeometry meshDraw, MaterialBinding materialBinding, bool hasOverride,
			in MaterialUniformBytes overrideUniforms,
			in MaterialTextureResourceSet<Texture> overrideResources, int queueOrder, int renderQueue,
			InstancedDrawInfo instancing, int layer, ushort hostOrder, InstanceStorageBinding[] storage);

		private static RentDelegate _rent;

		private static bool _rentResolved;

		public static bool Enabled
		{
			get { return _runsLeft > 0; }
		}

		public static void Tick(MeshDrawSubmissionSnapshot snapshot, DrawItemFactory maker)
		{
			if (_runsLeft <= 0 || maker == null || snapshot.CommandCount <= 0)
				return;
			if (--_framesUntilRun > 0)
				return;

			_framesUntilRun = RepeatFrames;
			_runsLeft--;
			try
			{
				Run(snapshot, maker);
			}
			catch (Exception ex)
			{
				_runsLeft = 0;
				YaOptMod.Warning("Map render micro-benchmark aborted: " + ex);
			}
		}

		private static void Run(MeshDrawSubmissionSnapshot snapshot, DrawItemFactory maker)
		{
			var commands = snapshot.Commands;
			var count = snapshot.CommandCount;
			var arena = snapshot.PropertyArena;
			var keywordKey = UnityEngine.Shader.GlobalKeywordKey;

			// Prime every lookup once so the first measured round is not paying for cold tables.
			for (var i = 0; i < count; i++)
			{
				ref var warmup = ref commands[i];
				MapDrawItemCache.TryGetGeometry(warmup.Mesh, warmup.SubmeshIndex, out _);
				MapDrawItemCache.TryGetBinding(warmup.Material, keywordKey, out _);
			}

			var bare = MeasureBare(commands, count);
			var cache = MeasureCache(commands, count, keywordKey, out var misses);
			var geometry = SampleGeometry(commands, count);
			var binding = SampleBinding(commands, count, keywordKey);
			var rent = -1L;
			if (geometry != null && binding != null && ResolveRent())
				rent = MeasureRent(count, geometry, binding);
			var tryMake = MeasureTryMake(commands, count, arena, keywordKey, maker);
			var sortKeys = MeasureSortKeys(commands, count, out var transparent);

			YaOptMod.Log("[MRF bench] n=" + count + " transparent=" + transparent +
				" misses=" + misses +
				" bare=" + PerCommand(bare, count) +
				" cache=" + PerCommand(cache, count) +
				" rent=" + (rent < 0 ? "n/a" : PerCommand(rent, count)) +
				" sortKey=" + (sortKeys < 0 ? "n/a" : PerCommand(sortKeys, count)) +
				" trymake=" + PerCommand(tryMake, count) +
				" | derived: lookup=" + PerCommand(cache - bare, count) +
				" rentOnly=" + (rent < 0 ? "n/a" : PerCommand(rent - bare, count)) +
				" instrumentation+bookkeeping=" + (rent < 0
					? "n/a"
					: PerCommand(tryMake - cache - (rent - bare), count)) +
				" | frame: " + MapRenderProfiler.LastCommandCount + "cmds " +
				PerCommand(MapRenderProfiler.LastMakeDrawItemsTicks,
					MapRenderProfiler.LastCommandCount) +
				" (slowPath=" + MapRenderProfiler.LastMakeDrawItemsCommands + " of last loop)");
		}

		private static long MeasureBare(MeshDrawCommand[] commands, int count)
		{
			var best = long.MaxValue;
			for (var round = 0; round < WarmupRounds + SampleRounds; round++)
			{
				var start = Stopwatch.GetTimestamp();
				var accumulator = 0;
				for (var i = 0; i < count; i++)
				{
					ref var command = ref commands[i];
					accumulator += command.PassId;
				}
				var elapsed = Stopwatch.GetTimestamp() - start;
				_sink += accumulator;
				if (round >= WarmupRounds && elapsed < best)
					best = elapsed;
			}
			return best;
		}

		private static long MeasureCache(MeshDrawCommand[] commands, int count, string keywordKey,
			out int misses)
		{
			var best = long.MaxValue;
			misses = 0;
			for (var round = 0; round < WarmupRounds + SampleRounds; round++)
			{
				var start = Stopwatch.GetTimestamp();
				var hits = 0;
				for (var i = 0; i < count; i++)
				{
					ref var command = ref commands[i];
					if (MapDrawItemCache.TryGetGeometry(command.Mesh, command.SubmeshIndex, out _))
						hits++;
					if (MapDrawItemCache.TryGetBinding(command.Material, keywordKey, out _))
						hits++;
				}
				var elapsed = Stopwatch.GetTimestamp() - start;
				_sink += hits;
				if (round >= WarmupRounds)
				{
					misses = count * 2 - hits;
					if (elapsed < best)
						best = elapsed;
				}
			}
			return best;
		}

		private static long MeasureRent(int count, MeshDrawGeometry geometry, MaterialBinding binding)
		{
			var best = long.MaxValue;
			for (var round = 0; round < WarmupRounds + SampleRounds; round++)
			{
				var start = Stopwatch.GetTimestamp();
				for (var i = 0; i < count; i++)
				{
					var item = _rent(Matrix4x4.Identity, 0, geometry, binding, false, default,
						default, i, binding.RenderQueue, null, 0, 0, null);
					// A plain field read keeps the loop observable. GetHashCode on the sort key
					// would add its own virtual dispatch to what is supposed to price the pool.
					_sink += item.RenderQueue;
					FinalDrawItem.Return(item);
				}
				var elapsed = Stopwatch.GetTimestamp() - start;
				if (round >= WarmupRounds && elapsed < best)
					best = elapsed;
			}
			return best;
		}

		/// <summary>
		/// Reproduces the per-command half of <c>TransparentDepthOrder.Compute</c>: the sort-bounds
		/// lookup, the local centre, the two point transforms and the rounding. The sort itself is
		/// not included, so <c>DepthOrder - sortKey</c> is what the sort costs.
		/// </summary>
		/// <remarks>
		/// The view matrix is the identity here. Every command shares it, so it stays in cache and
		/// the measurement is not distorted; the point is to price the per-command pointer chasing
		/// through <c>Mesh.CpuStorage.SubMeshes</c>, which no batching can avoid.
		/// </remarks>
		private static long MeasureSortKeys(MeshDrawCommand[] commands, int count, out int transparent)
		{
			var best = long.MaxValue;
			transparent = 0;
			for (var round = 0; round < WarmupRounds + SampleRounds; round++)
			{
				var start = Stopwatch.GetTimestamp();
				var accumulator = 0f;
				var visited = 0;
				for (var i = 0; i < count; i++)
				{
					ref var command = ref commands[i];
					var queue = command.RenderQueueOverride > 0
						? command.RenderQueueOverride
						: command.Material.RenderQueue;
					if (queue <= TransparentQueueMax)
						continue;
					visited++;
					accumulator += SortKeyOf(in command);
				}
				var elapsed = Stopwatch.GetTimestamp() - start;
				_sink += (long)accumulator + visited;
				if (round >= WarmupRounds)
				{
					transparent = visited;
					if (elapsed < best)
						best = elapsed;
				}
			}
			return best;
		}

		private static float SortKeyOf(in MeshDrawCommand command)
		{
			var subMeshes = command.Mesh.CpuStorage.SubMeshes;
			var sectionSubmesh = false;
			MeshBounds bounds;
			if ((uint)command.SubmeshIndex < (uint)subMeshes.Length)
			{
				bounds = subMeshes[command.SubmeshIndex].Bounds;
				if (!bounds.IsEmpty && (bounds.MinX != 0f || bounds.MinY != 0f || bounds.MinZ != 0f ||
						bounds.MaxX != 0f || bounds.MaxY != 0f || bounds.MaxZ != 0f))
				{
					var whole = command.Mesh.Bounds;
					sectionSubmesh = whole.MinY != bounds.MinY || whole.MaxY != bounds.MaxY;
				}
				else
				{
					bounds = command.Mesh.Bounds;
				}
			}
			else
			{
				bounds = command.Mesh.Bounds;
			}

			var y = sectionSubmesh ? bounds.MinY : (bounds.MinY + bounds.MaxY) * 0.5f;
			var local = new Vector3((bounds.MinX + bounds.MaxX) * 0.5f, y,
				(bounds.MinZ + bounds.MaxZ) * 0.5f);
			var world = TransformPoint(command.Matrix, local);
			var view = Matrix4x4.Identity;
			return MathF.Round(TransformPoint(view, world).Z * 4096f);
		}

		private static Vector3 TransformPoint(Matrix4x4 m, Vector3 p)
		{
			return new Vector3(
				m.M11 * p.X + m.M12 * p.Y + m.M13 * p.Z + m.M14,
				m.M21 * p.X + m.M22 * p.Y + m.M23 * p.Z + m.M24,
				m.M31 * p.X + m.M32 * p.Y + m.M33 * p.Z + m.M34);
		}

		/// <summary>
		/// The whole draw-item loop, not just <c>TryMake</c>: rent, list append and the scene-grab
		/// scan are all part of what <c>MakeDrawItems</c> measures, so leaving them out would make
		/// the two numbers incomparable.
		/// </summary>
		private static long MeasureTryMake(MeshDrawCommand[] commands, int count,
			DrawPropertyArena arena, string keywordKey, DrawItemFactory maker)
		{
			var items = new List<FinalDrawItem>(count);
			var sceneGrabs = new List<SceneGrabPoint>(8);
			var best = long.MaxValue;
			MapRenderProfiler.Suspend();
			try
			{
				for (var round = 0; round < WarmupRounds + SampleRounds; round++)
				{
					items.Clear();
					sceneGrabs.Clear();
					var start = Stopwatch.GetTimestamp();
					for (var i = 0; i < count; i++)
					{
						ref var command = ref commands[i];
						var item = maker.TryMake(in command, arena, keywordKey, i, null, 0);
						if (item == null)
							continue;
						items.Add(item);
						var grab = item.Binding.Shader.SceneGrab;
						if (grab != null && !sceneGrabs.Contains(grab))
							sceneGrabs.Add(grab);
					}
					var elapsed = Stopwatch.GetTimestamp() - start;
					_sink += items.Count + sceneGrabs.Count;
					for (var i = 0; i < items.Count; i++)
						FinalDrawItem.Return(items[i]);
					if (round >= WarmupRounds && elapsed < best)
						best = elapsed;
				}
			}
			finally
			{
				MapRenderProfiler.Resume();
			}
			return best;
		}

		private static MeshDrawGeometry SampleGeometry(MeshDrawCommand[] commands, int count)
		{
			for (var i = 0; i < count; i++)
			{
				ref var command = ref commands[i];
				if (MapDrawItemCache.TryGetGeometry(command.Mesh, command.SubmeshIndex, out var geometry))
					return geometry;
			}
			return null;
		}

		private static MaterialBinding SampleBinding(MeshDrawCommand[] commands, int count,
			string keywordKey)
		{
			for (var i = 0; i < count; i++)
			{
				ref var command = ref commands[i];
				if (MapDrawItemCache.TryGetBinding(command.Material, keywordKey, out var binding))
					return binding;
			}
			return null;
		}

		private static bool ResolveRent()
		{
			if (_rentResolved)
				return _rent != null;
			_rentResolved = true;
			try
			{
				var method = AccessTools.Method(typeof(FinalDrawItem), "Rent");
				if (method == null)
					return false;
				_rent = (RentDelegate)Delegate.CreateDelegate(typeof(RentDelegate), method);
				return _rent != null;
			}
			catch (Exception ex)
			{
				YaOptMod.Warning("Map render micro-benchmark could not bind FinalDrawItem.Rent: " +
					ex.Message);
				return false;
			}
		}

		private static string PerCommand(long ticks, int count)
		{
			if (ticks < 0 || count <= 0)
				return "n/a";
			var ns = ticks * 1_000_000_000.0 / Stopwatch.Frequency / count;
			return ns.ToString("F1") + "ns";
		}
	}
}
#endif
