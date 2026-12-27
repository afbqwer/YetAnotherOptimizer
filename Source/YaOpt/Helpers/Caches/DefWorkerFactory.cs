using System;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Compiles and caches the public parameterless constructor of a def worker type.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The vanilla <c>IncidentDef.Worker</c> and <c>WorkGiverDef.Worker</c> getters construct the worker
	/// with <c>Activator.CreateInstance(workerClass)</c> from inside <c>Assembly-CSharp</c>. The load-time
	/// replacement bodies moved that call into this assembly. Some mods install reflection guards keyed on
	/// the calling assembly: SuperSword's temple API guard intercepts <c>Activator.CreateInstance</c> in
	/// foreign assemblies and, when the first frame outside the runtime is not one of the trusted game
	/// assemblies, refuses types declared in its own assembly and returns <c>null</c> instead of
	/// constructing them. The replacement then dereferenced that <c>null</c> and threw
	/// <see cref="NullReferenceException"/> for the mod's own incidents.
	/// </para>
	/// <para>
	/// Compiling the constructor once per type emits a direct constructor call, so the guarded reflection
	/// entry points are never entered, and the hot getter path in Assembly-CSharp keeps calling this
	/// helper only once per def. The contract matches <c>Activator.CreateInstance(Type)</c>: a public
	/// parameterless constructor is required, and an exception thrown by the constructor is reported
	/// through <see cref="TargetInvocationException"/>.
	/// </para>
	/// </remarks>
	internal static class DefWorkerFactory
	{
		// Worker getters normally run on the main thread, but a mod may query them from a background
		// thread; the cache is concurrent so the cold path stays safe either way.
		private static readonly ConcurrentDictionary<Type, Func<object>> Factories =
			new ConcurrentDictionary<Type, Func<object>>();

		internal static object Create(Type type)
		{
			if (type == null)
				throw new ArgumentNullException(nameof(type));

			var factory = Factories.GetOrAdd(type, CompileFactory);

			try
			{
				return factory();
			}
			catch (TargetInvocationException)
			{
				throw;
			}
			catch (Exception exception)
			{
				// Activator reports a throwing constructor through TargetInvocationException; the compiled
				// delegate lets the constructor's exception escape directly. Wrap it to keep the getter's
				// observable failure identical to vanilla.
				throw new TargetInvocationException(exception);
			}
		}

		private static Func<object> CompileFactory(Type type)
		{
			var constructor = type.GetConstructor(Type.EmptyTypes);
			if (constructor == null)
				throw new MissingMethodException(
					$"No parameterless constructor defined for type '{type.FullName}'.");
			return Expression.Lambda<Func<object>>(
				Expression.Convert(Expression.New(constructor), typeof(object))).Compile();
		}
	}
}