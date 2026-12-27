using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Waylith.Graphics.Meshes;
using Waylith.Rendering;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Remembers the result of <c>DrawItemFactory.TryResolveMesh</c> and
	/// <c>MaterialBindingCache.TryGetOrCreate</c> so the per-command lookups can be replaced by a
	/// handful of comparisons.
	/// </summary>
	/// <remarks>
	/// Both engine lookups answer "is the cached object still valid for this input". In the steady
	/// state the answer is always yes and the answer never changes between frames, yet the engine
	/// recomputes it for every draw command, twice per frame (map pass plus camera-capture pass).
	/// Caching the answer is an equivalent substitution, not an approximation, because the guards
	/// below are the same conditions the engine itself uses to decide that nothing needs updating:
	///
	/// <list type="bullet">
	/// <item><c>TryResolveMesh</c> returns the cached geometry when <c>ReferencesCurrentBuffers</c>
	/// holds. Comparing <c>Mesh.Version</c> plus the index buffer identity covers the same state:
	/// any mesh data change bumps <c>Version</c> and an in-place buffer swap replaces the buffer.</item>
	/// <item><c>TryGetOrCreate</c> skips its update when <c>MaterialVersion</c>,
	/// <c>GlobalRegistrationVersion</c>, <c>GlobalVersion</c> (only when <c>UsesGlobals</c>) and the
	/// material layout all match, i.e. it writes no field and returns the same <c>MaterialBinding</c>
	/// instance. The guards below test exactly those fields, so a hit returns the very object the
	/// engine would have returned.</item>
	/// </list>
	///
	/// Entries are direct-mapped: a hash collision or any failed guard is a plain miss that lets the
	/// original method run and repopulate the slot. Main thread only.
	/// </remarks>
	/// <seealso cref="Patches.Waylith_DrawItemFactory_Cache"/>
	internal static class MapDrawItemCache
	{
		private const int GeometrySlots = 4096;

		private const int BindingSlots = 4096;

		private const int GeometryMask = GeometrySlots - 1;

		private const int BindingMask = BindingSlots - 1;

		/// <summary>
		/// Upper bound on the fused table. Callers that pass a queue order outside a normal
		/// command range (the render-texture capture path passes 0 for every command) must not be
		/// able to grow it without limit.
		/// </summary>
		private const int FusedLimit = 16384;

		private const int InitialFusedCapacity = 1024;

		private struct GeometryEntry
		{
			public long Epoch;

			public Mesh Mesh;

			public int SubmeshIndex;

			public long MeshVersion;

			public GpuMeshBuffer IndexBuffer;

			public MeshDrawGeometry Geometry;
		}

		private struct BindingEntry
		{
			public long Epoch;

			public Material Material;

			public string KeywordKey;

			public MaterialBinding Binding;
		}

		private static readonly GeometryEntry[] _geometryEntries = new GeometryEntry[GeometrySlots];

		private static readonly BindingEntry[] _bindingEntries = new BindingEntry[BindingSlots];

		/// <summary>
		/// Fused resolution addressed by draw-command index instead of a hash.
		/// </summary>
		/// <remarks>
		/// The two hashed tables above answer "is this still valid" by landing on a slot whose
		/// address has no relation to the previous command's, so every lookup is a cold access.
		/// A frame's command order barely changes between frames, so the same answer can be
		/// stored at index <c>i</c>. Walking <c>i</c> in order keeps the accesses sequential:
		/// the hardware prefetcher sees a constant stride and pulls the next lines in ahead of
		/// time, which is the one thing a hash table can never do.
		///
		/// One entry holds everything the caller needs, so a hit is a single cache line instead
		/// of two random table probes plus the property chains hanging off them.
		/// </remarks>
		private struct FusedEntry
		{
			public long Epoch;

			public Mesh Mesh;

			public Material Material;

			public string KeywordKey;

			public MeshDrawGeometry Geometry;

			public MaterialBinding Binding;

			/// <summary>
			/// The binding's validation state, copied at fill time. Checking the entry against the
			/// mesh/material/global state therefore never has to dereference <see cref="Binding"/>,
			/// which sits at a random address and would otherwise cost a cache miss on every
			/// command — the one remaining random access the fast path could not avoid.
			/// </summary>
			public Shader Shader;

			public long MeshVersion;

			public long GlobalRegistrationVersion;

			public long GlobalVersion;

			public int SubmeshIndex;

			public int RenderQueue;

			public int MaterialVersion;

			public bool UsesGlobals;
		}

		private static FusedEntry[] _fusedEntries = new FusedEntry[InitialFusedCapacity];

		private static readonly Mesh[] _churnSeen = new Mesh[5];

		private static int _churnSeenCount;

		private static bool _churnSampled;

		public static int FusedHits;

		public static int FusedMisses;

		/// <summary>
		/// Misses where the slot held a different command shape: the draw order moved, or the entry
		/// was never filled. Split out because the two reasons call for opposite responses.
		/// </summary>
		public static int FusedKeyMisses;

		/// <summary>
		/// Misses where the shape matched but a version moved. This is the number that says whether
		/// the scene content is churning, and it should be a small fraction of the total.
		/// </summary>
		public static int FusedStaleMisses;

		/// <summary>
		/// The same misses, attributed to the condition that rejected them. Only one counter is
		/// bumped per miss, in rejection order, so the five sum to <see cref="FusedStaleMisses"/>.
		/// </summary>
		public static int FusedStaleMesh;

		/// <summary>
		/// Hits saved by the buffer-identity fallback: the mesh was rewritten, but its buffers were
		/// the ones already resolved, so the geometry was still valid.
		/// </summary>
		public static int FusedRecoveredMesh;

		public static int FusedStaleMaterial;

		public static int FusedStaleRegistration;

		public static int FusedStaleGlobals;

		public static int FusedStaleShader;

		/// <summary>
		/// Bumped whenever a mesh or material is released. Entries stamped with an older value are
		/// treated as empty, which is O(1) and needs no table walk on the release path.
		/// </summary>
		private static long _epoch = 1L;

		/// <summary>
		/// Set by <see cref="Invalidate"/> when the table slots still hold references that must be
		/// dropped. The clear itself is deferred to the next table entry point so it runs on the
		/// thread that owns the tables and repeated release notifications coalesce into one clear.
		/// </summary>
		private static int _clearPending;

		private static bool _hooked;

		static MapDrawItemCache()
		{
			UpdateCallbackHelper.RegisterClearCacheCallback(Clear);
		}

		/// <summary>
		/// Cache outcome counters. They decide whether a single fused table (one lookup instead of
		/// two) is worth building: if the steady-state miss rate is high, a fused fast path would
		/// pay for a lookup and then still fall through to the original method.
		/// </summary>
		/// <remarks>
		/// The only writer is the renderer probe (<see cref="MapRenderProfiler"/>), which is compiled
		/// only into a probe build, so in a normal build this stays false and every counter branch is a
		/// field read that the JIT folds away against the constant.
		/// </remarks>
		public static bool Counting = false;

		public static int GeometryHits;

		public static int GeometryMisses;

		public static int BindingHits;

		public static int BindingMisses;

		/// <summary>
		/// Subscribes to mesh release. Safe to call repeatedly: patches are reinstalled when options
		/// change, and a second subscription would only bump the epoch twice.
		/// </summary>
		public static void Install()
		{
			if (_hooked)
				return;
			_hooked = true;
			Mesh.ReleaseRequested += OnMeshReleased;
		}

		/// <summary>
		/// Drops every entry. Called when a mesh or material is released: the cached geometry would
		/// reference freed GPU buffers, and the cached binding would reference released textures.
		/// </summary>
		/// <remarks>
		/// The epoch bump already makes every entry a miss; the slot references are cleared lazily by
		/// <see cref="EnsureCleared"/> on the next table access. Clearing here would race with the
		/// producer thread reading and writing the same entries (a release can arrive on another
		/// thread), and one clear per release notification would redo the work for every material
		/// disposed in a row.
		/// </remarks>
		public static void Invalidate()
		{
			Interlocked.Increment(ref _epoch);
			Volatile.Write(ref _clearPending, 1);
		}

		/// <summary>
		/// Clears every slot now. Used when no table access may follow to run the lazy clear, such as
		/// <see cref="UpdateCallbackHelper.ClearCache"/> or the option being turned off and unpatched.
		/// Must be called on the thread that owns the tables (the main thread); other threads signal
		/// through <see cref="Invalidate"/> only.
		/// </summary>
		public static void Clear()
		{
			Interlocked.Increment(ref _epoch);
			Volatile.Write(ref _clearPending, 1);
			EnsureCleared();
		}

		/// <summary>
		/// Drops the stale slot references left behind by an earlier <see cref="Invalidate"/>. Runs on
		/// the thread that owns the tables, so the clear can never tear an entry a lookup is reading.
		/// </summary>
		private static void EnsureCleared()
		{
			if (Volatile.Read(ref _clearPending) == 0)
				return;
			if (Interlocked.Exchange(ref _clearPending, 0) == 0)
				return;

			Array.Clear(_geometryEntries);
			Array.Clear(_bindingEntries);
			Array.Clear(_fusedEntries);
		}

		private static void OnMeshReleased(Mesh mesh)
		{
			Invalidate();
		}

		public static bool TryGetGeometry(Mesh mesh, int submeshIndex, out MeshDrawGeometry geometry)
		{
			EnsureCleared();
			var hit = TryGetGeometryCore(mesh, submeshIndex, out geometry);
			if (Counting)
			{
				if (hit)
					GeometryHits++;
				else
					GeometryMisses++;
			}
			return hit;
		}

		private static bool TryGetGeometryCore(Mesh mesh, int submeshIndex,
			out MeshDrawGeometry geometry)
		{
			geometry = null;
			if (mesh == null)
				return false;

			ref var entry = ref _geometryEntries[RuntimeHelpers.GetHashCode(mesh) & GeometryMask];
			if (entry.Epoch != Volatile.Read(ref _epoch) || !ReferenceEquals(entry.Mesh, mesh) ||
				entry.SubmeshIndex != submeshIndex)
				return false;

			if (entry.MeshVersion != mesh.Version ||
				!ReferenceEquals(entry.IndexBuffer, mesh.GpuResource.IndexBuffer))
				return false;

			geometry = entry.Geometry;
			return geometry != null;
		}

		public static void StoreGeometry(Mesh mesh, int submeshIndex, MeshDrawGeometry geometry)
		{
			EnsureCleared();
			if (mesh == null || geometry == null)
				return;

			ref var entry = ref _geometryEntries[RuntimeHelpers.GetHashCode(mesh) & GeometryMask];
			entry.Epoch = Volatile.Read(ref _epoch);
			entry.Mesh = mesh;
			entry.SubmeshIndex = submeshIndex;
			entry.MeshVersion = mesh.Version;
			entry.IndexBuffer = mesh.GpuResource.IndexBuffer;
			entry.Geometry = geometry;
		}

		public static bool TryGetBinding(Material material, string globalKeywordKey,
			out MaterialBinding binding)
		{
			EnsureCleared();
			var hit = TryGetBindingCore(material, globalKeywordKey, out binding);
			if (Counting)
			{
				if (hit)
					BindingHits++;
				else
					BindingMisses++;
			}
			return hit;
		}

		private static bool TryGetBindingCore(Material material, string globalKeywordKey,
			out MaterialBinding binding)
		{
			binding = null;
			if (material == null)
				return false;

			ref var entry = ref _bindingEntries[RuntimeHelpers.GetHashCode(material) & BindingMask];
			if (entry.Epoch != Volatile.Read(ref _epoch) || !ReferenceEquals(entry.Material, material) ||
				!ReferenceEquals(entry.KeywordKey, globalKeywordKey))
				return false;

			var candidate = entry.Binding;
			if (candidate == null)
				return false;

			// Exactly the conditions MaterialBindingCache.TryGetOrCreate uses to decide that the
			// existing binding needs no update. Material.Version covers property sets, keyword
			// changes, RenderQueue changes and deferred-base merges.
			if (candidate.MaterialVersion != material.Version)
				return false;
			if (candidate.GlobalRegistrationVersion != GlobalShaderState.RegistrationVersion)
				return false;
			if (candidate.UsesGlobals && candidate.GlobalVersion != GlobalShaderState.Version)
				return false;
			if (!ReferenceEquals(candidate.Shader, material.Shader))
				return false;

			binding = candidate;
			return true;
		}

		public static void StoreBinding(Material material, string globalKeywordKey, MaterialBinding binding)
		{
			EnsureCleared();
			if (material == null || binding == null)
				return;

			ref var entry = ref _bindingEntries[RuntimeHelpers.GetHashCode(material) & BindingMask];
			entry.Epoch = Volatile.Read(ref _epoch);
			entry.Material = material;
			entry.KeywordKey = globalKeywordKey;
			entry.Binding = binding;
		}

		/// <summary>
		/// The fast path's single lookup: everything <c>DrawItemFactory.TryMake</c> would have
		/// resolved for this command, addressed by command index.
		/// </summary>
		/// <returns>
		/// False means "run the original method"; the hashed tables above then answer exactly as
		/// they do today, so a miss costs nothing extra and a cold frame behaves as before.
		/// </returns>
		public static bool TryGetFused(in MeshDrawCommand command, string globalKeywordKey, int index,
			out MeshDrawGeometry geometry, out MaterialBinding binding, out int renderQueue)
		{
			EnsureCleared();
			geometry = null;
			binding = null;
			renderQueue = 0;
			var mesh = command.Mesh;
			var material = command.Material;
			if (mesh == null || material == null || index < 0 || index >= FusedLimit)
				return false;

			var entries = _fusedEntries;
			if (index >= entries.Length)
			{
				entries = GrowFused(index + 1);
			}

			ref var entry = ref entries[index];
			if (entry.Epoch != Volatile.Read(ref _epoch) ||
				!ReferenceEquals(entry.Mesh, mesh) ||
				entry.SubmeshIndex != command.SubmeshIndex ||
				!ReferenceEquals(entry.Material, material) ||
				!ReferenceEquals(entry.KeywordKey, globalKeywordKey))
			{
				if (Counting)
				{
					FusedMisses++;
					FusedKeyMisses++;
				}
				return false;
			}

			var candidate = entry.Binding;
			if (candidate == null || entry.Geometry == null)
			{
				if (Counting)
				{
					FusedMisses++;
					FusedKeyMisses++;
				}
				return false;
			}

			// Everything below reads only the entry and the command's own objects, both of which
			// are already in cache. The binding is not touched unless the entry is accepted.
			if (entry.MeshVersion != mesh.Version)
			{
				// The mesh was rewritten, but that alone does not invalidate the resolved
				// geometry. TryResolveMesh decides that by buffer identity, never by version:
				// a mesh whose vertices are updated in place keeps the same buffers and the same
				// geometry, which is exactly the case a per-frame ribbon or a SetVertices call
				// produces. Applying the version test here was rejecting those commands, and they
				// were the majority of all misses.
				if (Counting)
					NoteRewrittenMesh(mesh);

				if (!GeometryStillValid(entry.Geometry, mesh))
				{
					if (Counting)
					{
						FusedMisses++;
						FusedStaleMisses++;
						FusedStaleMesh++;
					}
					return false;
				}

				entry.MeshVersion = mesh.Version;
				if (Counting)
					FusedRecoveredMesh++;
			}

			if (entry.MaterialVersion != material.Version ||
				entry.GlobalRegistrationVersion != GlobalShaderState.RegistrationVersion ||
				(entry.UsesGlobals && entry.GlobalVersion != GlobalShaderState.Version) ||
				!ReferenceEquals(entry.Shader, material.Shader))
			{
				if (Counting)
				{
					FusedMisses++;
					FusedStaleMisses++;
					AttributeStaleMiss(in entry, material);
				}
				return false;
			}

			geometry = entry.Geometry;
			binding = candidate;
			renderQueue = entry.RenderQueue;
			if (Counting)
				FusedHits++;
			return true;
		}

		/// <summary>
		/// Names the first few meshes whose version moved, once per session.
		/// </summary>
		/// <remarks>
		/// <c>MarkCpuStorageChanged</c> is the only place that bumps a mesh version, and it also
		/// queues a GPU upload. A few hundred distinct meshes doing that every frame explains both
		/// the fast-path misses and the upload-queue swings, so knowing which ones they are is worth
		/// five log lines. Sampling stops after the fifth; the guard is one bool.
		/// </remarks>
		private static void NoteRewrittenMesh(Mesh mesh)
		{
			if (_churnSampled)
				return;

			for (var i = 0; i < _churnSeenCount; i++)
			{
				if (ReferenceEquals(_churnSeen[i], mesh))
					return;
			}

			_churnSeen[_churnSeenCount++] = mesh;
			YaOptMod.Log("[MRF churn] rewritten mesh: '" + (mesh.DebugName ?? "<unnamed>") +
				"' id=" + mesh.Id + " version=" + mesh.Version);

			if (_churnSeenCount >= _churnSeen.Length)
				_churnSampled = true;
		}

		/// <summary>
		/// The test <c>DrawItemFactory.ReferencesCurrentBuffers</c> applies before it hands back a
		/// cached geometry, reproduced against the mesh's current GPU resource.
		/// </summary>
		private static bool GeometryStillValid(MeshDrawGeometry geometry, Mesh mesh)
		{
			if (geometry == null)
				return false;

			var gpu = mesh.GpuResource;
			if (gpu == null)
				return false;

			if (!ReferenceEquals(geometry.IndexStream, gpu.IndexBuffer))
				return false;

			var cached = geometry.VertexStreams;
			var current = gpu.VertexStreams;
			if (cached.Length != current.Length)
				return false;

			for (var i = 0; i < cached.Length; i++)
			{
				if (!ReferenceEquals(cached[i], current[i]))
					return false;
			}

			return true;
		}

		/// <summary>
		/// Re-tests the remaining conditions one at a time, on the miss path only. The first
		/// failing condition wins, so the counters sum to the misses they describe.
		/// </summary>
		private static void AttributeStaleMiss(in FusedEntry entry, Material material)
		{
			if (entry.MaterialVersion != material.Version)
				FusedStaleMaterial++;
			else if (entry.GlobalRegistrationVersion != GlobalShaderState.RegistrationVersion)
				FusedStaleRegistration++;
			else if (entry.UsesGlobals && entry.GlobalVersion != GlobalShaderState.Version)
				FusedStaleGlobals++;
			else
				FusedStaleShader++;
		}

		/// <summary>
		/// Fills the fused slot from a completed <c>TryMake</c>. The result carries the very
		/// geometry and binding the engine resolved, so nothing is re-derived here.
		/// </summary>
		public static void StoreFused(in MeshDrawCommand command, string globalKeywordKey, int index,
			MeshDrawGeometry geometry, MaterialBinding binding)
		{
			EnsureCleared();
			var mesh = command.Mesh;
			var material = command.Material;
			if (mesh == null || material == null || geometry == null || binding == null ||
				index < 0 || index >= FusedLimit)
				return;

			var entries = _fusedEntries;
			if (index >= entries.Length)
			{
				entries = GrowFused(index + 1);
			}

			ref var entry = ref entries[index];
			entry.Epoch = Volatile.Read(ref _epoch);
			entry.Mesh = mesh;
			entry.Material = material;
			entry.KeywordKey = globalKeywordKey;
			entry.Geometry = geometry;
			entry.Binding = binding;
			entry.Shader = binding.Shader;
			entry.MeshVersion = mesh.Version;
			entry.MaterialVersion = binding.MaterialVersion;
			entry.GlobalRegistrationVersion = binding.GlobalRegistrationVersion;
			entry.GlobalVersion = binding.GlobalVersion;
			entry.UsesGlobals = binding.UsesGlobals;
			entry.SubmeshIndex = command.SubmeshIndex;
			entry.RenderQueue = binding.RenderQueue;
		}

		private static FusedEntry[] GrowFused(int required)
		{
			var next = _fusedEntries.Length;
			while (next < required)
				next *= 2;
			// Resize keeps the existing entries; a growing command list only ever appends.
			Array.Resize(ref _fusedEntries, next);
			return _fusedEntries;
		}
	}
}
