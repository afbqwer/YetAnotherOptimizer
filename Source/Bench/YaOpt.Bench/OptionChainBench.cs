using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace YaOpt.Bench
{
	/// <summary>
	/// Prices the exact call-site shape <c>if (YaOptGlobal.Settings?.OptX.Enabled != true) return;</c>
	/// against the alternatives a prefix could use instead.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <see cref="OptionGateBench"/> prices the getter through a <see cref="Func{TResult}"/>, so every
	/// row carries the delegate dispatch. Here all variants go through the same dispatch and one row
	/// is a pure <c>return true</c>, so subtracting that row leaves the marginal cost of the check
	/// itself - which is what a call site actually pays, because the getter is inlined there.
	/// </para>
	/// <para>
	/// The option model mirrors <c>OptimizationOption.Enabled</c> line for line: a flags test, a
	/// multiplayer test, an optional required-mod dictionary probe and a <c>HashSet&lt;string&gt;</c>
	/// probe on <c>SettingId</c>, then the field. <c>YaOptGlobal.Settings</c> is modelled as a static
	/// field plus an instance field, which is what the real two property getters compile to.
	/// </para>
	/// </remarks>
	internal static class OptionChainBench
	{
		private const int Samples = 15;
		private const int Ops = 5_000_000;

		[Flags]
		private enum Flags
		{
			None = 0,
			LockedOff = 1,
			MultiplayerIncompatible = 2,
		}

		private sealed class Option
		{
			internal bool _enabled = true;
			internal Flags Flags;
			internal string SettingId = "OptMoveSpeedStatCache";
			internal string RequiredMod = string.Empty;
			internal HashSet<string> BannedSet = Banned;

			public bool Enabled
			{
				get
				{
					if ((Flags & Flags.LockedOff) != 0)
						return false;
					if ((Flags & Flags.MultiplayerIncompatible) != 0 && _multiplayer)
						return false;
					if (!string.IsNullOrWhiteSpace(RequiredMod) && !Mods.ContainsKey(RequiredMod))
						return false;
					if (BannedSet.Contains(SettingId))
						return false;
					return _enabled;
				}
			}
		}

		private sealed class Settings
		{
			internal Option OptMoveSpeedStatCache = new Option();
			internal Option OptParallelMaterialUpdate = new Option { SettingId = "OptParallelMaterialUpdate" };
		}

		/// <summary>
		/// Candidate shape: skip the set probe entirely while nothing is banned.
		/// </summary>
		private sealed class GuardedOption
		{
			internal bool _enabled = true;
			internal string SettingId = "OptMoveSpeedStatCache";
			internal HashSet<string> BannedSet = Banned;

			public bool Enabled
			{
				get
				{
					if (BannedSet.Count != 0 && BannedSet.Contains(SettingId))
						return false;
					return _enabled;
				}
			}
		}

		/// <summary>
		/// Candidate shape: the set probe result is cached per option and refreshed on the marker
		/// revision, and the whole cache is bypassed while nothing is banned.
		/// </summary>
		private sealed class StampedOption
		{
			internal bool _enabled = true;
			internal string SettingId = "OptMoveSpeedStatCache";
			internal HashSet<string> BannedSet = Banned;

			private int _stamp = -1;
			private bool _banned;

			public bool Enabled
			{
				get
				{
					if (BannedSet.Count != 0)
					{
						if (_stamp != _revision)
						{
							_stamp = _revision;
							_banned = BannedSet.Contains(SettingId);
						}
						if (_banned)
							return false;
					}
					return _enabled;
				}
			}
		}

		private sealed class GuardedSettings
		{
			internal GuardedOption Opt = new GuardedOption();
		}

		private sealed class StampedSettings
		{
			internal StampedOption Opt = new StampedOption();
		}

		private static int _revision;

		private static readonly Dictionary<string, string> Mods =
			new Dictionary<string, string> { { "foo.bar", "1" }, { "baz.qux", "2" } };

		private static readonly HashSet<string> Banned = new HashSet<string>();

		private static readonly HashSet<string> BannedFew =
			new HashSet<string> { "OptFoo", "OptBar", "OptBaz" };

		private static readonly HashSet<string> BannedOne =
			new HashSet<string> { "OptFoo" };

		private static Settings _settings = new Settings();
		private static bool _multiplayer;
		private static bool _cached = true;
		private static long _sink;

		internal static void Run()
		{
			Console.WriteLine("Call-site gate shape: ns per call");
			Console.WriteLine("  baseline (return true)                " + Fmt(Measure(Baseline)));
			Console.WriteLine("  settings != null                      " + Fmt(Measure(NullOnly)));
			Console.WriteLine("  settings + _enabled field             " + Fmt(Measure(FieldOnly)));
			Console.WriteLine("  settings + Enabled, empty ban set     " + Fmt(Measure(FullGate)));
			Console.WriteLine("  settings + Enabled, 1 ban             " + Fmt(Measure(FullGateOneBan)));
			Console.WriteLine("  settings + Enabled, 3 bans            " + Fmt(Measure(FullGateBanned)));
			Console.WriteLine("  settings + Enabled, required mod hit   " + Fmt(Measure(FullGateRequiredMod)));
			Console.WriteLine("  cached static bool                    " + Fmt(Measure(CachedGate)));
			Console.WriteLine();

			var baseline = Measure(Baseline);
			Console.WriteLine("Marginal over the baseline call:");
			Console.WriteLine("  Enabled, empty ban set                " + Fmt(Measure(FullGate) - baseline));
			Console.WriteLine("  Enabled, 3 bans                       " + Fmt(Measure(FullGateBanned) - baseline));
			Console.WriteLine("  Enabled, required mod hit             " + Fmt(Measure(FullGateRequiredMod) - baseline));
			Console.WriteLine("  cached static bool                    " + Fmt(Measure(CachedGate) - baseline));
			Console.WriteLine("  Count-guard, empty ban set            " + Fmt(Measure(GuardedEmpty) - baseline));
			Console.WriteLine("  Count-guard, 1 ban                    " + Fmt(Measure(GuardedBanned) - baseline));
			Console.WriteLine("  stamp + Count-guard, empty ban set    " + Fmt(Measure(StampedEmpty) - baseline));
			Console.WriteLine("  stamp + Count-guard, 1 ban            " + Fmt(Measure(StampedBanned) - baseline));
			Console.WriteLine("  -- components --");
			Console.WriteLine("  HashSet.Count != 0 only               " + Fmt(Measure(SetCountOnly) - baseline));
			Console.WriteLine("  static int != 0 only                  " + Fmt(Measure(IntCountOnly) - baseline));
			Console.WriteLine("  (sink " + _sink + ")");
		}

		private static string Fmt(double ns) => ns.ToString("0.00");

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool Baseline() => true;

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool NullOnly() => _settings != null;

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool FieldOnly() => _settings != null && _settings.OptMoveSpeedStatCache._enabled;

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool FullGate()
		{
			var settings = _settings;
			if (settings == null || !settings.OptMoveSpeedStatCache.Enabled)
				return false;
			return true;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool FullGateBanned()
		{
			var settings = _bannedSettings;
			if (settings == null || !settings.OptMoveSpeedStatCache.Enabled)
				return false;
			return true;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool FullGateOneBan()
		{
			var settings = _oneBanSettings;
			if (settings == null || !settings.OptMoveSpeedStatCache.Enabled)
				return false;
			return true;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool FullGateRequiredMod()
		{
			var settings = _requiredModSettings;
			if (settings == null || !settings.OptMoveSpeedStatCache.Enabled)
				return false;
			return true;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool CachedGate() => _cached;

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool SetCountOnly() => _guardedEmpty.Opt.BannedSet.Count != 0;

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool IntCountOnly() => _banCount != 0;

		private static int _banCount;

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool GuardedEmpty()
		{
			var settings = _guardedEmpty;
			if (settings == null || !settings.Opt.Enabled)
				return false;
			return true;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool GuardedBanned()
		{
			var settings = _guardedOneBan;
			if (settings == null || !settings.Opt.Enabled)
				return false;
			return true;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool StampedEmpty()
		{
			var settings = _stampedEmpty;
			if (settings == null || !settings.Opt.Enabled)
				return false;
			return true;
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static bool StampedBanned()
		{
			var settings = _stampedOneBan;
			if (settings == null || !settings.Opt.Enabled)
				return false;
			return true;
		}

		private static readonly GuardedSettings _guardedEmpty = new GuardedSettings();

		private static readonly GuardedSettings _guardedOneBan = new GuardedSettings
		{
			Opt = new GuardedOption { BannedSet = BannedOne },
		};

		private static readonly StampedSettings _stampedEmpty = new StampedSettings();

		private static readonly StampedSettings _stampedOneBan = new StampedSettings
		{
			Opt = new StampedOption { BannedSet = BannedOne },
		};

		private static readonly Settings _bannedSettings = new Settings
		{
			OptMoveSpeedStatCache = new Option
			{
				SettingId = "OptMoveSpeedStatCache",
				BannedSet = BannedFew,
			},
		};

		private static readonly Settings _oneBanSettings = new Settings
		{
			OptMoveSpeedStatCache = new Option
			{
				SettingId = "OptMoveSpeedStatCache",
				BannedSet = BannedOne,
			},
		};

		private static readonly Settings _requiredModSettings = new Settings
		{
			OptMoveSpeedStatCache = new Option
			{
				SettingId = "OptMoveSpeedStatCache",
				RequiredMod = "foo.bar",
			},
		};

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
