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
	/// <c>null</c> and is remembered as unavailable, so the patch leaves the vanilla call in place
	/// without retrying the lookup on every job start. The compiled delegate invokes the
	/// constructor directly, so a constructor that throws propagates its own exception instead of
	/// <see cref="System.Reflection.TargetInvocationException"/> from <c>Activator</c>; the
	/// missing-constructor path is otherwise identical to unpatched behaviour.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptMakeDriverFactory"/>
	internal static class JobDriverFactory
	{
		private static readonly Dictionary<Type, Func<JobDriver>> Factories =
			new Dictionary<Type, Func<JobDriver>>();

		private static readonly HashSet<Type> Unavailable = new HashSet<Type>();

		static JobDriverFactory()
		{
			UpdateCallbackHelper.RegisterClearCacheCallback(Clear);
		}

		internal static void Clear()
		{
			Factories.Clear();
			Unavailable.Clear();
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
			if (Unavailable.Contains(driverType))
				return null;

			try
			{
				var ctor = driverType.GetConstructor(Type.EmptyTypes);
				if (ctor == null)
				{
					Unavailable.Add(driverType);
					return null;
				}
				factory = Expression.Lambda<Func<JobDriver>>(Expression.New(ctor)).Compile();
			}
			catch (Exception e)
			{
				// Remember the failure so a broken driver type does not pay the reflection and
				// exception cost on every job start. The vanilla call still runs, so behaviour is
				// preserved; this is only an optimization miss.
				Unavailable.Add(driverType);
				YaOptMod.Warning($"Could not compile a job-driver factory for {driverType.FullName}; " +
					$"falling back to Activator: {e.GetType().Name}: {e.Message}");
				return null;
			}

			Factories[driverType] = factory;
			return factory;
		}
	}
}
