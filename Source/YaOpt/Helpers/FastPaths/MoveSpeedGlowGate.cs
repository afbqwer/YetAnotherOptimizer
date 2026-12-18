using System;
using System.Runtime.CompilerServices;
using RimWorld;
using Verse;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Caches the boolean <see cref="StatPart_Glow.ActiveFor"/> computes before the glow curve is
	/// applied to MoveSpeed.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Caching the accumulator already removed the stat's own walk, but the glow part still runs on
	/// every call, and its gate is the most expensive thing left: <c>IsShambler</c> is a hediff list
	/// scan, <c>CapableOf(Sight)</c> a capacity lookup, <c>IdeoPrefersDarkness</c> walks the precepts,
	/// and <c>AffectedByDarkness</c> walks the genes with one virtual <c>Active</c> call each.
	/// </para>
	/// <para>
	/// None of those four can change without an event: a hediff is added or removed, an ideology is
	/// reformed, or a gene changes activation. So the answer is stored per pawn and refilled by calling
	/// vanilla's own <c>ActiveFor</c> on a miss - no term of the gate is reproduced here. What stays
	/// live on every call is the part that actually depends on position:
	/// <c>glowGrid.GroundGlowAt(Position)</c> and the curve over it.
	/// </para>
	/// <para>
	/// The gate is scoped to the <see cref="StatDefOf.MoveSpeed"/> instance of the part. Every other
	/// stat that carries a glow part keeps calling vanilla, because those parts have different flags
	/// and do not share this cache.
	/// </para>
	/// </remarks>
	/// <seealso cref="Patches.RimWorld_StatPart_Glow_ActiveFor"/>
	internal static class MoveSpeedGlowGate
	{
		/// <summary>
		/// How long a gate answer is reused. Matches the accumulator window: both are invalidated by the
		/// same hediff notification, so an early or late expiry only decides who refills first.
		/// </summary>
		internal const int Interval = 120;

		private sealed class State
		{
			internal bool Active;

			internal int ExpiryTick;
		}

		private static readonly ConditionalWeakTable<Pawn, State> Cache =
			new ConditionalWeakTable<Pawn, State>();

		private static StatPart_Glow _part;

		private static bool _warned;

		private static bool _logged;

		static MoveSpeedGlowGate()
		{
			UpdateCallbackHelper.RegisterClearCacheCallback(Clear);
		}

		/// <summary>Drops every entry, e.g. when a game is unloaded.</summary>
		internal static void Clear()
		{
			Cache.Clear();
		}

		/// <summary>
		/// Drops one pawn's gate. A hediff is what can flip the shambler and blindness answers, so this
		/// is called from the same notification that already invalidates the accumulator.
		/// </summary>
		internal static void Invalidate(Pawn pawn)
		{
			if (pawn != null)
				Cache.Remove(pawn);
		}

		/// <summary>
		/// True when <paramref name="part"/> is the glow part sitting on <see cref="StatDefOf.MoveSpeed"/>.
		/// </summary>
		internal static bool IsOurPart(StatPart_Glow part)
		{
			if (_part != null)
				return part == _part;

			var stat = StatDefOf.MoveSpeed;
			if (stat?.parts == null)
				return false;

			for (int i = 0; i < stat.parts.Count; i++)
			{
				if (stat.parts[i] is StatPart_Glow glow)
				{
					_part = glow;
					return part == glow;
				}
			}

			if (!_warned)
			{
				_warned = true;
				YaOptMod.Warning("Move speed glow gate: MoveSpeed has no StatPart_Glow; staying on vanilla.");
			}

			return false;
		}

		/// <summary>Reads a fresh gate answer, or returns false when the caller has to compute it.</summary>
		internal static bool TryGet(Pawn pawn, out bool active)
		{
			if (Cache.TryGetValue(pawn, out var state) && GenTicks.TicksGame < state.ExpiryTick)
			{
				active = state.Active;
				return true;
			}

			active = false;
			return false;
		}

		/// <summary>Stores an answer vanilla just computed.</summary>
		internal static void Store(Pawn pawn, bool active)
		{
			if (!pawn.Spawned)
				return;

			var state = Cache.GetValue(pawn, CreateState);
			state.Active = active;

			// Staggered like the accumulator: a synchronous colony-wide refill every Interval ticks would
			// be a spike instead of a saving.
			state.ExpiryTick = GenTicks.TicksGame + Interval - pawn.thingIDNumber % Interval;

			if (!_logged)
			{
				_logged = true;
				YaOptMod.Debug($"Move speed glow gate is active: shambler, sight, precept and gene checks " +
					$"are reused for {Interval} ticks; ground glow itself is still read per call.");
			}
		}

		private static State CreateState(Pawn pawn)
		{
			return new State();
		}
	}
}
