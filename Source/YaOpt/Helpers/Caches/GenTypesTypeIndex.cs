using System;
using System.Collections.Generic;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Full-name lookup index over <see cref="GenTypes.AllTypes" /> for
	/// <see cref="GenTypes.GetTypeInAnyAssembly" />'s raw assembly scan.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The vanilla raw lookup calls <c>Assembly.GetType(name, false, ignoreCase: true)</c> on every
	/// active assembly for each candidate name, and a unique miss walks the whole set up to fifteen
	/// times (the original name, up to thirteen ignored-namespace prefixes, and the mixed-assembly
	/// generic retry). This index answers the same lookup from one cached dictionary built from the
	/// exact type table vanilla itself caches in <see cref="GenTypes.AllTypes" /> - same active
	/// assemblies, same order, same first-wins deduplication - keyed by <see cref="Type.FullName" />
	/// with the same case-insensitive comparison as the runtime call.
	/// </para>
	/// <para>
	/// A miss falls through to the vanilla method, so primitive aliases, ignored-namespace prefix
	/// fallback, mixed-assembly generic construction and the <c>Type.GetType</c> fallback keep their
	/// original semantics. The index is rebuilt when <c>GenTypes.ClearCache()</c> replaces the
	/// <see cref="GenTypes.AllTypes" /> list; comparing the list reference is that invalidation
	/// signal. The list is rebuilt lazily by the vanilla property, so a reload cannot leave a stale
	/// index behind.
	/// </para>
	/// <para>
	/// The index follows the snapshot lifecycle of <see cref="GenTypes.AllTypes" />. If that list was
	/// built before every mod assembly had loaded, the index covers only that snapshot; a miss still
	/// falls through to the vanilla live assembly scan, so correctness does not depend on the
	/// snapshot being complete.
	/// </para>
	/// <para>
	/// The map and its source list are published together through one immutable snapshot reference,
	/// so a concurrent reader can only observe a matching pair or fall through to the locked rebuild.
	/// </para>
	/// </remarks>
	/// <seealso cref="Patches.Early.Verse_GenTypes_GetTypeInAnyAssemblyRaw" />
	internal static class GenTypesTypeIndex
	{
		private sealed class Snapshot
		{
			internal readonly List<Type> Source;
			internal readonly Dictionary<string, Type> Map;

			internal Snapshot(List<Type> source, Dictionary<string, Type> map)
			{
				Source = source;
				Map = map;
			}
		}

		private static readonly object Gate = new object();
		private static Snapshot _snapshot;

		internal static bool TryGet(string typeName, out Type type)
		{
			var snapshot = _snapshot;
			if (snapshot != null && ReferenceEquals(snapshot.Source, GenTypes.AllTypes))
				return snapshot.Map.TryGetValue(typeName, out type);

			return TryGetSlow(typeName, out type);
		}

		private static bool TryGetSlow(string typeName, out Type type)
		{
			lock (Gate)
			{
				var source = GenTypes.AllTypes;
				var snapshot = _snapshot;
				if (snapshot == null || !ReferenceEquals(snapshot.Source, source))
				{
					snapshot = new Snapshot(source, Build(source));
					_snapshot = snapshot;
				}
				return snapshot.Map.TryGetValue(typeName, out type);
			}
		}

		private static Dictionary<string, Type> Build(List<Type> types)
		{
			var map = new Dictionary<string, Type>(types.Count, StringComparer.OrdinalIgnoreCase);
			for (var i = 0; i < types.Count; i++)
			{
				var type = types[i];
				if (type == null)
					continue;

				var fullName = type.FullName;
				if (fullName == null)
					continue;

				// First occurrence wins: GenTypes.AllTypes walks assemblies in AllActiveAssemblies order,
				// which is the same order the vanilla raw lookup probes them.
				map.TryAdd(fullName, type);
			}
			return map;
		}
	}
}