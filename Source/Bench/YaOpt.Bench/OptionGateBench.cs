using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace YaOpt.Bench
{
	/// <summary>
	/// Prices one read of <c>OptimizationOption.Enabled</c>: the getter runs a flags test, a multiplayer
	/// test, a required-mod test and a <c>HashSet&lt;string&gt;.Contains</c> before it reaches the field.
	/// Run with <c>--optgate</c>.
	/// </summary>
	/// <remarks>
	/// Everything here is <see cref="MethodImplOptions.NoInlining"/> so each row measures the call, not
	/// what the JIT could fold out of it. In the real prefix the getter is inlined, which removes the call
	/// overhead but not the string hash.
	/// </remarks>
	internal static class OptionGateBench
	{
		private const int Samples = 15;
		private const int Ops = 5_000_000;

		private const string SettingId = "OptMoveSpeedStatCache";

		private static readonly HashSet<string> BannedEmpty = new HashSet<string>();

		private static readonly HashSet<string> BannedFew =
			new HashSet<string> { "OptFoo", "OptBar", "OptBaz" };

		private static readonly Dictionary<string, string> Mods =
			new Dictionary<string, string> { { "foo.bar", "1" }, { "baz.qux", "2" } };

		private static bool _enabled = true;
		private static bool _mirror = true;
		private static bool _lockedOff;
		private static bool _multiplayer;
		private const bool MultiplayerCompatibility = true;
		private const string RequiredMod = "";

		private static long _sink;

		internal static void Run()
		{
			Console.WriteLine("OptimizationOption.Enabled: one read (ns)");
			Console.WriteLine("  field read (Enabled's last line)      " + Measure(FieldRead).ToString("0.00"));
			Console.WriteLine("  static bool mirror                    " + Measure(Mirror).ToString("0.00"));
			Console.WriteLine("  HashSet<string>.Contains, empty set   " + Measure(BanLookupEmpty).ToString("0.00"));
			Console.WriteLine("  HashSet<string>.Contains, 3 entries   " + Measure(BanLookupFew).ToString("0.00"));
			Console.WriteLine("  full Enabled getter                   " + Measure(EnabledGetter).ToString("0.00"));
			Console.WriteLine("  full getter, required-mod test fails  " + Measure(EnabledWithRequiredMod).ToString("0.00"));
			Console.WriteLine();
			Console.WriteLine("  a stat prefix read 2-3 of these per call;");
			Console.WriteLine("  multiply the full-getter row by that count.");
			Console.WriteLine("  (sink " + _sink + ")");
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool FieldRead()
		{
			return _enabled;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool Mirror()
		{
			return _mirror;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool BanLookupEmpty()
		{
			return BannedEmpty.Contains(SettingId);
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool BanLookupFew()
		{
			return BannedFew.Contains(SettingId);
		}

		/// <summary>Mirrors the real getter, including the string field on the option.</summary>
		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool EnabledGetter()
		{
			if (_lockedOff)
				return false;
			if (!MultiplayerCompatibility && _multiplayer)
				return false;
			if (!string.IsNullOrWhiteSpace(RequiredMod) && !Mods.ContainsKey(RequiredMod))
				return false;
			if (BannedEmpty.Contains(SettingId))
				return false;
			return _enabled;
		}

		/// <summary>The same getter for an option that names a required mod, as several do.</summary>
		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool EnabledWithRequiredMod()
		{
			if (_lockedOff)
				return false;
			if (!MultiplayerCompatibility && _multiplayer)
				return false;
			if (!string.IsNullOrWhiteSpace("foo.bar") && !Mods.ContainsKey("foo.bar"))
				return false;
			if (BannedEmpty.Contains(SettingId))
				return false;
			return _enabled;
		}

		private static double Measure(Func<bool> body)
		{
			var results = new double[Samples];
			for (var sample = 0; sample < Samples; sample++)
			{
				var start = System.Diagnostics.Stopwatch.GetTimestamp();
				var hits = 0;
				for (var i = 0; i < Ops; i++)
				{
					if (body())
						hits++;
				}

				var end = System.Diagnostics.Stopwatch.GetTimestamp();
				_sink += hits;
				results[sample] = (end - start) * 1e9 / System.Diagnostics.Stopwatch.Frequency / Ops;
			}

			Array.Sort(results);
			return results[Samples / 2];
		}
	}
}
