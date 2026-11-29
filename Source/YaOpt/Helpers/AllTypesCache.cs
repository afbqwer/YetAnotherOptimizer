using System;
using System.Collections.Generic;
using HarmonyLib;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Cached replacement for the type table that Harmony's <c>AccessTools.AllTypes()</c> builds.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>AccessTools.TypeByName</c> ends with two <c>FirstOrDefault</c> passes over
	/// <c>AllTypes().ToArray()</c> whenever the fast per-assembly probes miss. On a large mod list
	/// that line materialises every type of every loaded assembly on every miss, which is what makes
	/// optional-dependency probes so expensive during startup. <c>AccessTools.TypeSearch</c> also
	/// builds the same table once.
	/// </para>
	/// <para>
	/// The table is immutable for a given set of loaded assemblies, so it is built once and reused.
	/// The loaded-assembly count is the invalidation signal: a new assembly can contribute new types,
	/// while def reloads and save loading never replace an existing assembly. The cache is built
	/// lazily on first use, so a session that never misses pays nothing.
	/// </para>
	/// <para>
	/// The table is assembled from <see cref="AccessTools.AllAssemblies" /> and
	/// <see cref="AccessTools.GetTypesFromAssembly" /> rather than by calling
	/// <c>AccessTools.AllTypes()</c>, because the patch on that method would otherwise recurse.
	/// Using the same two Harmony helpers also preserves the exact contents and ordering of the
	/// original table, including its filtering and <c>ReflectionTypeLoadException</c> handling.
	/// </para>
	/// </remarks>
	/// <seealso cref="Patches.Early.HarmonyLib_AccessTools_AllTypes" />
	internal static class AllTypesCache
	{
		private static readonly object Gate = new object();
		private static Type[] _cached;
		private static int _cachedAssemblyCount = -1;

		internal static Type[] GetTypes()
		{
			lock (Gate)
			{
				var assemblyCount = AppDomain.CurrentDomain.GetAssemblies().Length;
				var cached = _cached;
				if (cached != null && _cachedAssemblyCount == assemblyCount)
					return cached;

				var types = new List<Type>();
				foreach (var assembly in AccessTools.AllAssemblies())
					types.AddRange(AccessTools.GetTypesFromAssembly(assembly));

				cached = types.ToArray();
				_cached = cached;
				_cachedAssemblyCount = assemblyCount;
				return cached;
			}
		}

		/// <summary>
		/// Drops the cached table so the next lookup reflects the current assembly set.
		/// </summary>
		internal static void Invalidate()
		{
			lock (Gate)
			{
				_cached = null;
				_cachedAssemblyCount = -1;
			}
		}
	}
}
