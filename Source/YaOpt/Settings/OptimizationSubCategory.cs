using System;

namespace YaOpt.Settings
{
	/// <summary>
	/// The vanilla system an option spends its time in, printed as the group header inside a page.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The two levels answer different questions on purpose: <see cref="OptimizationCategory"/> says
	/// where the time is spent (frame, tick, load), this says which vanilla code spends it. Risk,
	/// compatibility, thread safety and restart requirements are cross-cutting and stay on the row as
	/// markers, so a group never means "the dangerous ones".
	/// </para>
	/// <para>
	/// Declaration order is the display order. The list is sorted by category and then by this value,
	/// so a group cannot reach the top of a page merely because its key sorts first alphabetically. A
	/// group that genuinely costs time in both a frame and a tick (<see cref="Flecks"/>) simply appears
	/// on both pages; the header text is the same because it is the same system.
	/// </para>
	/// </remarks>
	public enum OptimizationSubCategory : byte
	{
		/// <summary>
		/// No group. Only a locked-off legacy switch is allowed to stay here, and it is never drawn.
		/// </summary>
		None = 0,

		Graphics,
		Interface,
		Audio,
		WorldMap,
		Pathfinding,
		PawnJobs,
		NeedsAndMood,
		StatsAndCaches,
		ThingsAndRooms,
		Flecks,
		Combat,
		MapAndWorld,
		ItemGeneration,
		PawnGeneration,
		Quests,
		ModIntegration,
		Startup,
		Stability,
		Diagnostics
	}
}
