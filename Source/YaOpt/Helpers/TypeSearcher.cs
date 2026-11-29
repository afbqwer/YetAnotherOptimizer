using System;
using System.Collections.Generic;
using Verse;

namespace YaOpt.Helpers
{
	public static class TypeSearcher
	{
		private static readonly Dictionary<Type, Action<Type>> searchingTypeAndCallbacks = new Dictionary<Type, Action<Type>>();

		public static void Init()
		{
			LongEventHandler.QueueLongEvent(Process, "YaOpt.Loading.SearchingTypes".Translate(), false, ex =>
			{
				YaOptMod.Error($"Error while searching types: {ex}");
			});
		}

		public static void Process()
		{
			if (searchingTypeAndCallbacks.Count == 0)
				return;

			var start = StartupTiming.Now();
			var types = new Type[searchingTypeAndCallbacks.Count];
			searchingTypeAndCallbacks.Keys.CopyTo(types, 0);
			var count = types.Length;

			Type[] allTypes;
			try
			{
				// Reuses the table behind OptFastTypeLookup so enabling that option does not force a
				// second full type dump. Registration stays unconditional: the tracked options can be
				// enabled at runtime, and this one-time scan must already have collected the guards.
				allTypes = AllTypesCache.GetTypes();
			}
			catch (Exception ex)
			{
				YaOptMod.Warning($"Type scan failed; derived-class checks are incomplete:\n{ex}");
				StartupTiming.Report("TypeSearcher.Process", start);
				return;
			}

			for (var t = 0; t < allTypes.Length; t++)
			{
				var type = allTypes[t];
				if (type == null)
					continue;

				for (var i = 0; i < count; i++)
				{
					var searchingType = types[i];
					if (searchingType.IsAssignableFrom(type))
					{
						YaOptMod.Debug($"Found a derived class of {searchingType.Name}: {type.FullName}");
						searchingTypeAndCallbacks[searchingType].Invoke(type);
					}
				}
			}

			StartupTiming.Report("TypeSearcher.Process", start);
		}

		public static void RegisterSearchingType(Type type, Action<Type> callback)
		{
			searchingTypeAndCallbacks[type] = callback;
		}
	}
}