using System;
using System.Collections.Generic;
using HarmonyLib;
using YaOpt.Helpers;

namespace YaOpt.Patches.Early
{
	/// <summary>
	/// Serves Harmony's type table from a session cache. This is a global fix: any mod that calls
	/// <c>AccessTools.TypeByName</c> (or <c>TypeSearch</c>) benefits, including mods that probe
	/// optional dependencies with a guaranteed miss.
	/// </summary>
	/// <remarks>
	/// The patch replaces the body of <c>AccessTools.AllTypes()</c>, not <c>TypeByName</c> itself,
	/// so the original full-name, nested-name, short-name and non-public type semantics are
	/// preserved verbatim. Only the expensive part - materialising every type of every loaded
	/// assembly - is shared across calls.
	/// <para>
	/// Applied as an early patch so the cache is in place before other mods' static constructors
	/// run their type probes. The cache is still built lazily on the first table access, so it
	/// also covers assemblies loaded after this patch is applied.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptFastTypeLookup" />
	/// <seealso cref="AllTypesCache" />
	[HarmonyPatch(typeof(AccessTools), nameof(AccessTools.AllTypes))]
	[HarmonyPriority(Priority.First)]
	[EarlyPatch]
	internal static class HarmonyLib_AccessTools_AllTypes
	{
		private static bool Prepare()
		{
			return YaOptGlobal.Settings.OptFastTypeLookup.Enabled;
		}

		private static bool Prefix(ref IEnumerable<Type> __result)
		{
			__result = AllTypesCache.GetTypes();
			return false;
		}
	}
}
