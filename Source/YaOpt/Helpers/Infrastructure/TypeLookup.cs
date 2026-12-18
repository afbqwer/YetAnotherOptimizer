using System;
using System.Collections.Generic;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Cached soft-dependency type lookup.
	/// </summary>
	/// <remarks>
	/// Every active mod assembly is loaded before any mod code runs, and neither a def reload nor a
	/// save replaces an assembly, so a name resolves to the same answer for the whole session; a
	/// miss is final too.
	/// <para>
	/// The lookup deliberately does not call <c>AccessTools.TypeByName</c>. After its per-assembly
	/// pass that method falls back to <c>AllTypes().ToArray()</c>, which materialises every type of
	/// every loaded assembly and scans the array twice, so a single miss on a large mod list costs a
	/// full type-table dump. Every name passed here is a full name, which the per-assembly
	/// <see cref="Type.GetType(string, bool)" /> pass already resolves, so the fallback would only
	/// ever add cost.
	/// </para>
	/// </remarks>
	internal static class TypeLookup
	{
		private static readonly Dictionary<string, Type> Cache =
			new Dictionary<string, Type>(StringComparer.Ordinal);

		/// <summary>
		/// Resolves <paramref name="fullName" /> once per session. Returns null when no assembly
		/// declares it.
		/// </summary>
		internal static Type Get(string fullName)
		{
			if (Cache.TryGetValue(fullName, out var type))
				return type;

			type = Find(fullName);
			Cache[fullName] = type;
			return type;
		}

		private static Type Find(string fullName)
		{
			var type = Type.GetType(fullName, false);
			if (type != null)
				return type;

			foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
			{
				try
				{
					type = assembly.GetType(fullName, false);
				}
				catch (Exception)
				{
					// A broken or unloaded assembly must not stop the probe for the others.
					continue;
				}

				if (type != null)
					return type;
			}

			return null;
		}
	}
}
