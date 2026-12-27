using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Single entry point for the BCL collection <c>_version</c> counters used as cache invalidation keys.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>Krafs.Publicizer</c> covers Assembly-CSharp, not System.Private.CoreLib, so the private
	/// <see cref="List{T}"/> and <see cref="HashSet{T}"/> <c>_version</c> fields cannot be read through the
	/// publicized reference. <see cref="UnsafeAccessorAttribute"/> compiles a field read into the same direct
	/// field access a publicized field gets, without a delegate hop, but a missing field only fails when the
	/// accessor is first called. Every caller therefore gates on <see cref="ResolveList"/> or
	/// <see cref="ResolveSet"/> before reading.
	/// </para>
	/// <para>
	/// The probes are cached and never throw. A false answer means the runtime layout did not match, and the
	/// caller must keep its vanilla path instead of serving stale cached data. All <c>_version</c> users in
	/// the mod share this one probe, so they agree on one answer for the session.
	/// </para>
	/// </remarks>
	internal static class CollectionVersion
	{
		private static bool _listProbed;

		private static bool _listSupported;

		private static bool _setProbed;

		private static bool _setSupported;

		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
		internal static extern ref int ListVersion<T>(List<T> list);

		[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
		internal static extern ref int SetVersion<T>(HashSet<T> set);

		/// <summary>
		/// Proves <c>List&lt;T&gt;._version</c> is readable and advances on mutation.
		/// </summary>
		internal static bool ResolveList()
		{
			if (_listProbed)
				return _listSupported;
			_listProbed = true;

			try
			{
				var list = new List<object>();
				var before = ListVersion(list);
				list.Add(null);
				_listSupported = ListVersion(list) != before;
			}
			catch (Exception)
			{
				_listSupported = false;
			}
			return _listSupported;
		}

		/// <summary>
		/// Proves <c>HashSet&lt;T&gt;._version</c> is readable and advances on insertion.
		/// </summary>
		internal static bool ResolveSet()
		{
			if (_setProbed)
				return _setSupported;
			_setProbed = true;

			try
			{
				var set = new HashSet<object>();
				var before = SetVersion(set);
				set.Add(null);
				_setSupported = SetVersion(set) != before;
			}
			catch (Exception)
			{
				_setSupported = false;
			}
			return _setSupported;
		}
	}
}