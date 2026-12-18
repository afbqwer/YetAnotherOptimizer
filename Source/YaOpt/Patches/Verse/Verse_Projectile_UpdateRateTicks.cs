using HarmonyLib;
using Verse;

namespace YaOpt.Patches
{
	/// <summary>
	/// Steps projectiles one tick at a time even while they are off screen.
	/// </summary>
	/// <remarks>
	/// <c>Thing.DoTick</c> derives the interval from <c>UpdateRateTicks</c> and clamps it to
	/// <c>MinTickIntervalRate</c>..<c>MaxTickIntervalRate</c> (1..15), so pinning the getter to 1
	/// makes every <c>TickInterval</c> call use <c>delta == 1</c>: exactly the sequence the in-view
	/// path has always used.
	///
	/// <c>Projectile.TickInterval</c> is not a delta invariant implementation of the interval
	/// contract. It resolves <c>ticksToImpact</c> only at interval boundaries, so an impact lands at
	/// the first boundary after the flight should have ended. It runs the free intercept test before
	/// <c>Position</c> is moved, so <c>Impact</c> - and <c>Projectile_Explosive.Explode</c>, which
	/// reads <c>Position</c> as its blast centre - sees the cell the interval started from. And it
	/// samples every cell of the interval against the world state of that single tick, so a pawn that
	/// would have stepped out of the line still blocks the shot. With the vanilla 15 tick interval
	/// all three grow to up to 15 ticks of flight, which for a grenade or a rocket is the launcher's
	/// own cell.
	///
	/// The getter is declared on <see cref="Projectile"/> and none of the vanilla subclasses
	/// re-declares it, so one patch covers all of them; <c>Thing.DoTick</c> reaches it through the
	/// virtual slot. The prefix skips the vanilla body rather than wrapping it, so a spawned
	/// projectile also stops paying its per-tick <c>CameraDriver.InViewOf</c> call.
	/// </remarks>
	/// <seealso cref="YaOptSettings.OptProjectileFullUpdate"/>
	[HarmonyPatch(typeof(Projectile))]
	[HarmonyPatch(nameof(Projectile.UpdateRateTicks), MethodType.Getter)]
	internal static class Verse_Projectile_UpdateRateTicks
	{
		static bool Prepare()
		{
			return YaOptGlobal.Settings.OptProjectileFullUpdate.Enabled;
		}

		static bool Prefix(ref int __result)
		{
			__result = 1;
			return false;
		}

		// Harmony still runs postfixes after a prefix has skipped the body, so a postfix from another
		// mod could put the vanilla answer back; pin the result again.
		static void Postfix(ref int __result)
		{
			__result = 1;
		}
	}
}
