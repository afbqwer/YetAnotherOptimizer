using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using Verse.AI;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Caches a compiled parameterless constructor per job-driver type.
	/// </summary>
	/// <remarks>
	/// <c>Job.MakeDriver</c> calls <c>Activator.CreateInstance(def.driverClass)</c> for every job
	/// start. <c>Expression.New</c> compiles down to the same constructor call without the
	/// reflection lookup. A type without a usable public parameterless constructor returns
	/// <c>null</c>, and the patch leaves the vanilla call in place, so error behaviour is unchanged.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMakeDriverFactory"/>
	internal static class JobDriverFactory
	{
		private static readonly Dictionary<Type, Func<JobDriver>> Factories =
			new Dictionary<Type, Func<JobDriver>>();

		static JobDriverFactory()
		{
			UpdateCallbackHelper.RegisterClearCacheCallback(Clear);
		}

		internal static void Clear()
		{
			Factories.Clear();
		}

		/// <summary>
		/// Returns a compiled factory, or <c>null</c> when the type must use the vanilla call.
		/// </summary>
		internal static Func<JobDriver> Get(Type driverType)
		{
			if (driverType == null)
				return null;
			if (Factories.TryGetValue(driverType, out var factory))
				return factory;

			try
			{
				var ctor = driverType.GetConstructor(Type.EmptyTypes);
				if (ctor == null)
					return null;
				factory = Expression.Lambda<Func<JobDriver>>(Expression.New(ctor)).Compile();
			}
			catch
			{
				return null;
			}

			Factories[driverType] = factory;
			return factory;
		}
	}
}
