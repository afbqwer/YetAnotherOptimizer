using System;
using HarmonyLib;
using Verse;

namespace YaOpt.Patches.Early
{
	/// <summary>
	/// Answers <see cref="GenTypes" />'s raw type lookup from <see cref="GenTypesTypeIndex" />
	/// instead of probing every active assembly with a case-insensitive <c>Assembly.GetType</c>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The prefix only short-circuits on a full-name index hit. Primitive aliases keep priority over
	/// the index by returning to the original body, and every index miss falls through unchanged, so
	/// the ignored-namespace prefix scans, mixed-assembly generic construction and <c>Type.GetType</c>
	/// fallback behave exactly like vanilla. Applied as an early patch so mods probing types from
	/// their static constructors already hit the index.
	/// </para>
	/// <para>
	/// Failure is contained to this patch: a missing target skips the install, and a runtime
	/// exception disables the index for the session and returns to the vanilla body. The reason is
	/// written to this option's <c>RuntimeSkipReason</c> for display only. The option is separate
	/// from the Harmony type table cache, so a failure, ban or conflict here cannot disable or alter
	/// that cache.
	/// </para>
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptFastGenTypesTypeIndex" />
	/// <seealso cref="GenTypesTypeIndex" />
	[HarmonyPatch(typeof(GenTypes), nameof(GenTypes.GetTypeInAnyAssemblyRaw))]
	[HarmonyPriority(Priority.First)]
	[EarlyPatch]
	internal static class Verse_GenTypes_GetTypeInAnyAssemblyRaw
	{
		private const string SkippedKey = "YaOpt.Setting.Option.FastGenTypesTypeIndex.Skip";

		private static bool _disabled;

		private static bool Prepare()
		{
			if (!YaOptGlobal.Settings.OptFastGenTypesTypeIndex.Enabled)
				return false;

			if (AccessTools.Method(typeof(GenTypes), nameof(GenTypes.GetTypeInAnyAssemblyRaw)) == null)
			{
				YaOptMod.Warning("OptFastGenTypesTypeIndex: GenTypes.GetTypeInAnyAssemblyRaw was not found; the GenTypes type index is skipped and vanilla lookup is kept.");
				ReportSkip();
				return false;
			}
			return true;
		}

		private static bool Prefix(string typeName, ref Type __result)
		{
			if (_disabled)
				return true;

			// The vanilla body would throw ArgumentNullException from Assembly.GetType; let it keep
			// that behavior instead of recording an index failure for a caller-side bad argument.
			if (typeName == null)
				return true;

			if (IsPrimitiveAlias(typeName))
				return true;

			try
			{
				if (GenTypesTypeIndex.TryGet(typeName, out var type))
				{
					__result = type;
					return false;
				}
			}
			catch (Exception ex)
			{
				_disabled = true;
				YaOptMod.Warning("OptFastGenTypesTypeIndex: the GenTypes type index failed and is disabled for this session; vanilla lookup is kept. " + ex);
				ReportSkip();
			}

			return true;
		}

		/// <summary>
		/// Mirrors this patch's install/fallback into its own settings row without touching the
		/// option switch, so the Harmony type table cache under its separate option is unaffected.
		/// </summary>
		private static void ReportSkip()
		{
			var option = YaOptGlobal.Settings?.OptFastGenTypesTypeIndex;
			if (option == null)
				return;

			// Prepare runs during mod construction, before language metadata loads; keep a plain
			// fallback text for that window so the report never asks the translator for a key it
			// cannot resolve yet.
			var text = LanguageDatabase.activeLanguage != null
				? SkippedKey.Translate().ToString()
				: "GenTypes type-name index skipped; vanilla type lookup is kept.";
			if (option.RuntimeSkipReason == text)
				return;

			option.RuntimeSkipReason = text;
			YaOptGlobal.InvalidateMarkers();
		}

		// The vanilla body resolves these before touching any assembly. A loaded type whose full name
		// happens to collide with an alias must not win over the built-in mapping. Keep this list in
		// sync with the primitive alias switch in GenTypes.GetTypeInAnyAssemblyRaw.
		private static bool IsPrimitiveAlias(string typeName)
		{
			switch (typeName)
			{
				case "int":
				case "uint":
				case "short":
				case "ushort":
				case "float":
				case "double":
				case "long":
				case "ulong":
				case "byte":
				case "sbyte":
				case "char":
				case "bool":
				case "decimal":
				case "string":
				case "int?":
				case "uint?":
				case "short?":
				case "ushort?":
				case "float?":
				case "double?":
				case "long?":
				case "ulong?":
				case "byte?":
				case "sbyte?":
				case "char?":
				case "bool?":
				case "decimal?":
					return true;
				default:
					return false;
			}
		}
	}
}