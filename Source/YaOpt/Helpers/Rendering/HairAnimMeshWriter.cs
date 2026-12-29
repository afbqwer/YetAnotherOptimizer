using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Waylith.Graphics.Meshes;

namespace YaOpt.Helpers
{
	using WaylithMesh = Waylith.Graphics.Meshes.Mesh;

	/// <summary>
	/// Allocation-free direct <c>CpuStorage</c> writes for HairAnim's dynamic hair meshes.
	/// </summary>
	/// <remarks>
	/// The compatibility wrapper's <c>SetVertices</c>/<c>SetUVs</c> clone the managed array and mark the
	/// mesh dirty, so the next flush rebuilds the whole native buffer, submeshes and bounds. These
	/// helpers instead write straight into the existing vertex streams through the engine mesh, matching
	/// the direct-write pattern the compatibility layer itself uses for skinned meshes.
	/// <para>
	/// Every validation failure (null mesh/array, missing attribute, non-Float32 layout, dimension or
	/// vertex-count mismatch) falls back to the original wrapper call, so an unexpected HairAnim layout
	/// keeps vanilla behavior instead of corrupting a mesh.
	/// </para>
	/// <para>
	/// A direct write bypasses the wrapper's compat array cache, so after a successful write the cache is
	/// invalidated the same way the internal skinned-mesh writer does: otherwise a later wrapper getter
	/// would decode stale arrays, and a later single-channel setter could rebuild the engine storage from
	/// those stale arrays and clobber the direct write. The reset is reached through reflection because
	/// the wrapper's cache method is private; if the member is missing on a newer game build the reset is
	/// skipped silently and the direct write proceeds in the degraded state this patch started from.
	/// </para>
	/// </remarks>
	internal static class HairAnimMeshWriter
	{
		/// <summary>
		/// The wrapper's private cache reset, resolved once. Null if the current game build exposes no
		/// such member; the writers then keep running without invalidating the compat cache.
		/// </summary>
		private static readonly MethodInfo _resetCompatCache =
			AccessTools.Method(typeof(UnityEngine.Mesh), "ResetCompatCache", Type.EmptyTypes);

		/// <summary>
		/// Writes every vertex position, replacing <c>SetVertices(Vector3[])</c>.
		/// </summary>
		internal static void WritePositionsAll(UnityEngine.Mesh mesh, Vector3[] positions)
		{
			if (mesh == null || positions == null)
				return;

			if (!TryBegin(mesh, out var engine, out var storage, out var layout) ||
				!layout.TryGetAttribute(VertexAttributeSemantic.Position, out var position) ||
				!IsFloat32(position, 3) ||
				storage.VertexCount != positions.Length)
			{
				mesh.SetVertices(positions);
				return;
			}

			WritePositions(storage, layout, position, positions, 0, positions.Length);
			storage.Bounds = ComputeBounds(positions, 0, positions.Length);
			InvalidateCompatCache(mesh);
			Finish(engine);
		}

		/// <summary>
		/// Writes the first <paramref name="count"/> vertex positions, replacing
		/// <c>SetVertices(First(verts, gridVerts))</c> without allocating the sliced array.
		/// </summary>
		internal static void WritePositionsRange(UnityEngine.Mesh mesh, Vector3[] positions, int count)
		{
			if (mesh == null || positions == null)
				return;

			if (!TryBegin(mesh, out var engine, out var storage, out var layout) ||
				count <= 0 ||
				count > positions.Length ||
				!layout.TryGetAttribute(VertexAttributeSemantic.Position, out var position) ||
				!IsFloat32(position, 3) ||
				storage.VertexCount != count)
			{
				mesh.SetVertices(FirstOrEmpty(positions, count));
				return;
			}

			WritePositions(storage, layout, position, positions, 0, count);
			storage.Bounds = ComputeBounds(positions, 0, count);
			InvalidateCompatCache(mesh);
			Finish(engine);
		}

		/// <summary>
		/// Writes UV channel 1 (the lock-mask IDs), replacing <c>SetUVs(1, Vector2[])</c>. Bounds are
		/// unchanged by a UV write.
		/// </summary>
		internal static void WriteUv1(UnityEngine.Mesh mesh, int channel, Vector2[] uvs)
		{
			if (mesh == null || uvs == null)
				return;

			if (!TryBegin(mesh, out var engine, out var storage, out var layout) ||
				!layout.TryGetAttribute(VertexAttributeSemantic.TexCoord1, out var uv) ||
				!IsFloat32(uv, 2) ||
				storage.VertexCount != uvs.Length)
			{
				mesh.SetUVs(channel, uvs);
				return;
			}

			WriteUv(storage, layout, uv, uvs);
			InvalidateCompatCache(mesh);
			Finish(engine);
		}

		private static bool TryBegin(UnityEngine.Mesh mesh, out WaylithMesh engine, out CpuMeshData storage, out VertexLayout layout)
		{
			// The EngineMesh getter runs FlushCompat: any pending wrapper state is pushed into the
			// engine storage before we touch the native streams.
			engine = mesh.EngineMesh;
			if (engine == null || !engine.IsReadable)
			{
				storage = null;
				layout = null;
				return false;
			}

			storage = engine.CpuStorage;
			layout = storage.Layout;
			return true;
		}

		private static bool IsFloat32(VertexAttribute attribute, int minDimension)
		{
			return attribute.Format == VertexAttributeFormat.Float32 && attribute.Dimension >= minDimension;
		}

		private static unsafe void WritePositions(CpuMeshData storage, VertexLayout layout, VertexAttribute attribute,
			Vector3[] positions, int start, int count)
		{
			byte* pointer = (byte*)storage.GetVertexStream(attribute.Stream).Pointer;
			int stride = layout.GetStreamStride(attribute.Stream);
			int offset = attribute.OffsetBytes;

			for (int i = 0; i < count; i++)
			{
				byte* vertex = pointer + (start + i) * stride + offset;
				var position = positions[start + i];
				*(float*)vertex = position.x;
				*(float*)(vertex + 4) = position.y;
				if (attribute.Dimension > 2)
				{
					*(float*)(vertex + 8) = position.z;
				}
			}
		}

		private static unsafe void WriteUv(CpuMeshData storage, VertexLayout layout, VertexAttribute attribute, Vector2[] uvs)
		{
			byte* pointer = (byte*)storage.GetVertexStream(attribute.Stream).Pointer;
			int stride = layout.GetStreamStride(attribute.Stream);
			int offset = attribute.OffsetBytes;

			for (int i = 0; i < uvs.Length; i++)
			{
				byte* vertex = pointer + i * stride + offset;
				*(float*)vertex = uvs[i].x;
				*(float*)(vertex + 4) = uvs[i].y;

				// The wrapper packs a Vector2 into a Vector4 attribute with z = w = 0; keep the unused
				// components at zero instead of leaving the previous frame's values behind.
				if (attribute.Dimension > 2)
				{
					*(float*)(vertex + 8) = 0f;
				}
				if (attribute.Dimension > 3)
				{
					*(float*)(vertex + 12) = 0f;
				}
			}
		}

		private static MeshBounds ComputeBounds(Vector3[] positions, int start, int count)
		{
			if (count == 0)
				return MeshBounds.Empty;

			float minX = float.PositiveInfinity;
			float minY = float.PositiveInfinity;
			float minZ = float.PositiveInfinity;
			float maxX = float.NegativeInfinity;
			float maxY = float.NegativeInfinity;
			float maxZ = float.NegativeInfinity;

			for (int i = 0; i < count; i++)
			{
				var position = positions[start + i];
				if (position.x < minX)
					minX = position.x;
				if (position.y < minY)
					minY = position.y;
				if (position.z < minZ)
					minZ = position.z;
				if (position.x > maxX)
					maxX = position.x;
				if (position.y > maxY)
					maxY = position.y;
				if (position.z > maxZ)
					maxZ = position.z;
			}

			return new MeshBounds(minX, minY, minZ, maxX, maxY, maxZ);
		}

		private static void Finish(WaylithMesh engine)
		{
			engine.MarkCpuStorageChanged();
		}

		/// <summary>
		/// Drops the wrapper's decoded compat arrays so the next getter decodes from the updated
		/// CpuStorage. Never throws: a missing or mismatched member leaves the cache as-is.
		/// </summary>
		private static void InvalidateCompatCache(UnityEngine.Mesh mesh)
		{
			var method = _resetCompatCache;
			if (method == null)
				return;

			try
			{
				method.Invoke(mesh, null);
			}
			catch
			{
				// The direct write is already in place; losing the cache reset is the pre-patch state.
			}
		}

		private static Vector3[] FirstOrEmpty(Vector3[] positions, int count)
		{
			if (positions == null || count <= 0)
				return Array.Empty<Vector3>();

			int length = Math.Min(count, positions.Length);
			var slice = new Vector3[length];
			Array.Copy(positions, slice, length);
			return slice;
		}
	}
}
