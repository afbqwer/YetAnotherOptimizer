using System;
using System.Collections.Generic;

namespace YaOpt.Helpers
{
	/// <summary>
	/// The foreign mod's parallel ticking, as a session-level fact.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The rule this exists for: when the player runs the other mod's parallel ticks, the other mod keeps
	/// those capabilities. Its implementations were written for its own concurrency model; ours assume the
	/// serial single-threaded tick this project is built on (AGENTS.md section 6), so switching its side off
	/// to run ours would leave its workers accessing caches that are not protected for them.
	/// </para>
	/// <para>
	/// Only three booleans and one list length are read, all on the main thread, and only when the patch pass
	/// or a dialog asks. Values are re-read every pass because the other mod's settings window can change
	/// them in the middle of a session.
	/// </para>
	/// </remarks>
	internal static class GppParallel
	{
		/// <summary>Parallel pawn/thing/comp ticking (<c>parPawnTick</c>).</summary>
		internal static bool PawnTick { get; private set; }

		/// <summary>Their own parallel pawn comp ticking (<c>parPawnComps</c>), a separate switch.</summary>
		internal static bool PawnComp { get; private set; }

		/// <summary>Parallel map post-processing (<c>parMapPost</c>).</summary>
		internal static bool MapPost { get; private set; }

		/// <summary>Parallel work scanning (<c>parWork</c>).</summary>
		internal static bool WorkScan { get; private set; }

		/// <summary>
		/// Their guarded parallel tick for resting pawns (<c>tickGuardParallel</c>). Reported only: it
		/// defaults to on and is inert unless their own guard attached, so it is not used as a trigger on
		/// its own.
		/// </summary>
		internal static bool Guard { get; private set; }

		/// <summary>How many of their own parallel paths they have demoted, for the report line.</summary>
		internal static int Demoted { get; private set; }

		/// <summary>True when any axis that spawns workers is on.</summary>
		internal static bool AnyActive => PawnTick || PawnComp || MapPost || WorkScan;

		/// <summary>
		/// Reads the four inputs. Cheap enough for the patch pass; no reflection allocation beyond the field
		/// lookups the adapter already caches.
		/// </summary>
		internal static void Refresh(IForeignToggle toggle)
		{
			PawnTick = toggle != null && toggle.TryReadOn("parPawnTick", out var pawnTick) && pawnTick;
			PawnComp = toggle != null && toggle.TryReadOn("parPawnComps", out var pawnComp) && pawnComp;
			MapPost = toggle != null && toggle.TryReadOn("parMapPost", out var mapPost) && mapPost;
			WorkScan = toggle != null && toggle.TryReadOn("parWork", out var work) && work;
			Guard = toggle != null && toggle.TryReadOn("tickGuardParallel", out var guard) && guard;
			Demoted = toggle != null && toggle.TryReadListCount("parWorkDemoted", out var demoted)
				? demoted
				: 0;
		}

		/// <summary>
		/// Whether this axis currently puts our implementation on a worker thread. A capability with no axis
		/// is never affected, which is what keeps row-level reports out of this rule.
		/// </summary>
		internal static bool Blocks(GppParallelAxis axis)
		{
			switch (axis)
			{
				case GppParallelAxis.PawnTick:
					return PawnTick;
				case GppParallelAxis.PawnComp:
					// Comp ticking is reached from both pools: their pawn workers call CompTick, and their
					// comp workers call it directly, so either switch makes our loop unsafe.
					return PawnComp || PawnTick;
				case GppParallelAxis.MapPost:
					return MapPost;
				case GppParallelAxis.WorkScan:
					return WorkScan;
				case GppParallelAxis.Render:
					// Render-side caches are written from ticked code (hediff, comps, portraits), so the
					// pawn axis is what makes them unsafe; the work axis never touches render state.
					return PawnTick;
				default:
					return false;
			}
		}

		/// <summary>
		/// Turns both worker-spawning axes off, so the player can hand the capability back to us. Returns
		/// true when at least one write landed; the caller persists and then re-runs the conflict check.
		/// </summary>
		internal static bool TryDisable(IForeignToggle toggle, out bool anyWasOn)
		{
			anyWasOn = false;
			if (toggle == null)
				return false;

			Refresh(toggle);
			var changed = false;
			if (PawnTick)
			{
				anyWasOn = true;
				changed |= toggle.TrySetOff("parPawnTick");
			}
			if (PawnComp)
			{
				anyWasOn = true;
				changed |= toggle.TrySetOff("parPawnComps");
			}
			if (MapPost)
			{
				anyWasOn = true;
				changed |= toggle.TrySetOff("parMapPost");
			}
			if (WorkScan)
			{
				anyWasOn = true;
				changed |= toggle.TrySetOff("parWork");
			}

			if (changed)
				Refresh(toggle);
			return changed;
		}

		/// <summary>
		/// One-line description for logs and the settings row. Empty when nothing parallel is running.
		/// </summary>
		internal static string Describe()
		{
			if (!AnyActive)
				return string.Empty;

			try
			{
				var parts = new List<string>(4);
				if (PawnTick)
					parts.Add("parPawnTick");
				if (PawnComp)
					parts.Add("parPawnComps");
				if (MapPost)
					parts.Add("parMapPost");
				if (WorkScan)
					parts.Add("parWork");
				if (parts.Count == 0)
					return string.Empty;
				var axes = string.Join("+", parts);
				return Demoted > 0 ? axes + " (" + Demoted + " demoted)" : axes;
			}
			catch (Exception)
			{
				return string.Empty;
			}
		}
	}
}
