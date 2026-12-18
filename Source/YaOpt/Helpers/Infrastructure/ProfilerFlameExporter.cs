using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using RimWorld;
using Verse;
using Verse.ProfilerUI;
using Waylith.Profiling;

namespace YaOpt.Helpers
{
	/// <summary>
	/// Exports the vanilla frame profiler's flamegraph to a speedscope evented profile.
	/// </summary>
	/// <remarks>
	/// The vanilla window can draw the captured zones but has no export path. This reads the same
	/// snapshots and zone chunks the flamechart draws, so the exported stack shape matches the
	/// on-screen flamegraph. Output uses speedscope's evented format (one open/close event stream
	/// per thread), which speedscope.app and the external sampling reports in the perf workspace
	/// can both load.
	/// </remarks>
	internal static class ProfilerFlameExporter
	{
		// Safety valve against an accidental multi-GB export (the whole 10 000-frame ring with
		// ~12 k zones per frame would be tens of millions of events). At ~12 k zones/frame this
		// covers roughly a minute of gameplay, so a 30 s window fits comfortably.
		private const int MaxFrames = 2000;

		private const long MaxZones = 10000000L;

		private const string SchemaUrl = "https://www.speedscope.app/file-format-schema.json";

		private const string ExporterName = "YetAnotherOptimizer";

		private const string LogFolderName = "Logs";

		private const int ChunkOrderShift = 20;

		private readonly struct Interval
		{
			public readonly long Start;

			public readonly long End;

			public readonly int PathId;

			public readonly long Order;

			public Interval(long start, long end, int pathId, long order)
			{
				Start = start;
				End = end;
				PathId = pathId;
				Order = order;
			}
		}

		private readonly struct Event
		{
			public readonly int Frame;

			public readonly long At;

			public readonly bool Open;

			public Event(int frame, long at, bool open)
			{
				Frame = frame;
				At = at;
				Open = open;
			}
		}

		private sealed class ProfileBuilder
		{
			public int ThreadId;

			public string Name;

			public bool IsMain;

			public readonly List<Event> Events = new List<Event>();

			public long LastAt;

			public long EndAt;
		}

		private static readonly List<ZoneChunk> ChunkScratch = new List<ZoneChunk>();

		private static readonly List<Interval> IntervalScratch = new List<Interval>();

		private static readonly List<Interval> StackScratch = new List<Interval>();

		private static readonly List<int> StackFrameScratch = new List<int>();

		private static readonly List<ProfileBuilder> Profiles = new List<ProfileBuilder>();

		private static readonly Dictionary<int, ProfileBuilder> ProfilesByThread = new Dictionary<int, ProfileBuilder>();

		private static readonly Dictionary<string, int> FrameIds = new Dictionary<string, int>(StringComparer.Ordinal);

		private static readonly List<string> FrameNames = new List<string>();

		private static readonly Dictionary<int, int> LabelFrameIds = new Dictionary<int, int>();

		/// <summary>
		/// Exports the frames the profiler window currently displays and reports the result.
		/// </summary>
		public static void ExportDisplayed(ProfilerSession session)
		{
			if (session == null || !session.HasData)
			{
				Messages.Message("YaOpt.Profiler.ExportNoData".Translate(), MessageTypeDefOf.RejectInput, false);
				return;
			}

			try
			{
				bool spikes = session.IsSpikes;
				int count = spikes ? FrameProfiler.SpikeCount : FrameProfiler.HistoryCount;
				if (count <= 0)
				{
					Messages.Message("YaOpt.Profiler.ExportNoData".Translate(), MessageTypeDefOf.RejectInput, false);
					return;
				}

				int newestOffset;
				int requestedCount;
				if (!spikes && session.FollowingNewest)
				{
					// Following the newest frame displays the whole ring; the size budget below
					// keeps the export to the newest frames that fit.
					newestOffset = 0;
					requestedCount = count;
				}
				else
				{
					newestOffset = Clamp(session.DisplayOffset, 0, count - 1);
					int oldestOffset = Clamp(session.DisplayOffsetOldest, newestOffset, count - 1);
					requestedCount = oldestOffset - newestOffset + 1;
				}
				requestedCount = Math.Min(requestedCount, count - newestOffset);

				var newestFirst = new List<FrameProfiler.FrameSnapshot>(Math.Min(requestedCount, MaxFrames));
				var snapshots = new List<FrameProfiler.FrameSnapshot>(Math.Min(requestedCount, MaxFrames));
				using (FrameProfiler.BeginRead())
				{
					int limit = Math.Min(requestedCount, MaxFrames);
					long zoneCount = 0L;
					for (int i = 0; i < limit; i++)
					{
						if (!TryGetSnapshot(spikes, newestOffset + i, out FrameProfiler.FrameSnapshot snapshot))
							continue;
						long zones = Math.Max(1, snapshot.publishedNodeCount);
						if (newestFirst.Count > 0 && zoneCount + zones > MaxZones)
							break;
						newestFirst.Add(snapshot);
						zoneCount += zones;
					}

					if (newestFirst.Count == 0)
					{
						Messages.Message("YaOpt.Profiler.ExportNoData".Translate(), MessageTypeDefOf.RejectInput, false);
						return;
					}

					for (int i = newestFirst.Count - 1; i >= 0; i--)
						snapshots.Add(newestFirst[i]);

					BuildProfiles(snapshots);
				}

				if (!HasAnyEvents())
				{
					Messages.Message("YaOpt.Profiler.ExportNoData".Translate(), MessageTypeDefOf.RejectInput, false);
					return;
				}

				bool truncated = newestFirst.Count < requestedCount;
				string path = WriteSpeedscope();
				YaOptMod.Log($"Profiler flamegraph exported: {path} ({snapshots.Count} frames)");
				if (truncated)
				{
					Messages.Message("YaOpt.Profiler.ExportDoneTruncated".Translate(snapshots.Count, requestedCount, path),
						MessageTypeDefOf.TaskCompletion, false);
				}
				else
				{
					Messages.Message("YaOpt.Profiler.ExportDone".Translate(snapshots.Count, path),
						MessageTypeDefOf.TaskCompletion, false);
				}
			}
			catch (Exception ex)
			{
				YaOptMod.Error("Profiler flamegraph export failed: " + ex);
				Messages.Message("YaOpt.Profiler.ExportFailed".Translate(ex.Message),
					MessageTypeDefOf.NegativeEvent, false);
			}
		}

		private static int Clamp(int value, int min, int max)
		{
			if (value < min)
				return min;
			if (value > max)
				return max;
			return value;
		}

		private static bool HasAnyEvents()
		{
			for (int i = 0; i < Profiles.Count; i++)
			{
				if (Profiles[i].Events.Count > 0)
					return true;
			}
			return false;
		}

		private static bool TryGetSnapshot(bool spikes, int newestOffset, out FrameProfiler.FrameSnapshot snapshot)
		{
			if (spikes)
				return FrameProfiler.TryGetSpikeSnapshot(newestOffset, out snapshot);
			return FrameProfiler.TryGetHistorySnapshot(newestOffset, out snapshot);
		}

		private static void BuildProfiles(List<FrameProfiler.FrameSnapshot> snapshots)
		{
			ResetScratch();

			long origin = long.MaxValue;
			for (int i = 0; i < snapshots.Count; i++)
			{
				long begin = snapshots[i].beginTimeNanoseconds;
				if (begin < origin)
					origin = begin;
			}
			if (origin == long.MaxValue)
				origin = 0L;

			for (int i = 0; i < snapshots.Count; i++)
				AddFrame(snapshots[i], origin);

			AddPauseProfile(snapshots, origin);

			Profiles.Sort(CompareProfiles);
		}

		private static void ResetScratch()
		{
			ChunkScratch.Clear();
			IntervalScratch.Clear();
			StackScratch.Clear();
			StackFrameScratch.Clear();
			Profiles.Clear();
			ProfilesByThread.Clear();
			FrameIds.Clear();
			FrameNames.Clear();
			LabelFrameIds.Clear();
		}

		private static void AddFrame(FrameProfiler.FrameSnapshot snapshot, long origin)
		{
			long frameBegin = snapshot.beginTimeNanoseconds;
			long frameEnd = snapshot.endTimeNanoseconds;
			if (frameEnd <= frameBegin)
				frameEnd = frameBegin + 1;

			for (int sectionIndex = 0; sectionIndex < snapshot.sectionCount; sectionIndex++)
			{
				FrameProfiler.ThreadSection section = snapshot.sections[sectionIndex];
				bool isMain = sectionIndex == 0;
				long rootStart;
				long rootEnd;
				if (isMain)
				{
					rootStart = frameBegin;
					rootEnd = frameEnd;
				}
				else
				{
					rootStart = Math.Max(frameBegin, frameBegin + section.startNanoseconds);
					rootEnd = frameBegin + section.endNanoseconds;
					if (rootEnd <= rootStart)
						rootEnd = rootStart + 1;
				}

				ProfileBuilder profile = GetProfile(section.threadId, section.nameLabelId, isMain);
				string rootName = isMain
					? "Frame " + snapshot.frameIndex
					: FrameProfiler.GetLabel(section.nameLabelId);
				int rootFrame = GetFrameId(rootName);
				AppendOpen(profile, rootFrame, rootStart - origin);
				AppendZones(profile, snapshot, section.threadId, frameBegin, rootEnd, origin);
				AppendClose(profile, rootFrame, rootEnd - origin);
			}
		}

		private static void AppendZones(ProfileBuilder profile, FrameProfiler.FrameSnapshot snapshot, int threadId,
			long rangeStart, long rangeEnd, long origin)
		{
			CollectIntervals(snapshot, threadId, rangeStart, rangeEnd);

			int stackCount = 0;
			for (int i = 0; i < IntervalScratch.Count; i++)
			{
				Interval interval = IntervalScratch[i];
				while (stackCount > 0)
				{
					Interval top = StackScratch[stackCount - 1];
					if (top.End > interval.Start)
						break;
					stackCount--;
					AppendClose(profile, StackFrameScratch[stackCount], top.End - origin);
				}

				long end = interval.End;
				if (stackCount > 0)
				{
					// Zone data is expected to be properly nested. Clip a malformed crossing interval
					// to its parent so the event stream stays balanced instead of corrupting the file.
					long parentEnd = StackScratch[stackCount - 1].End;
					if (end > parentEnd)
						end = parentEnd;
				}
				if (end <= interval.Start)
					continue;

				int frame = FrameIdForPath(interval.PathId);
				AppendOpen(profile, frame, interval.Start - origin);

				if (stackCount == StackScratch.Count)
				{
					StackScratch.Add(new Interval(interval.Start, end, interval.PathId, interval.Order));
					StackFrameScratch.Add(frame);
				}
				else
				{
					StackScratch[stackCount] = new Interval(interval.Start, end, interval.PathId, interval.Order);
					StackFrameScratch[stackCount] = frame;
				}
				stackCount++;
			}

			while (stackCount > 0)
			{
				stackCount--;
				AppendClose(profile, StackFrameScratch[stackCount], StackScratch[stackCount].End - origin);
			}
		}

		private static void CollectIntervals(FrameProfiler.FrameSnapshot snapshot, int threadId, long rangeStart,
			long rangeEnd)
		{
			IntervalScratch.Clear();
			ChunkScratch.Clear();
			FrameProfiler.CollectChunks(snapshot, threadId, rangeStart, rangeEnd, ChunkScratch);

			for (int chunkIndex = 0; chunkIndex < ChunkScratch.Count; chunkIndex++)
			{
				ZoneChunk chunk = ChunkScratch[chunkIndex];
				int count = Math.Min(chunk.Count, chunk.nodes.Length);
				long chunkOrder = (long)chunkIndex << ChunkOrderShift;
				for (int i = 0; i < count; i++)
				{
					ZoneNode node = chunk.nodes[i];
					long start = chunk.baseNs + node.StartNanoseconds;
					long end = node.IsOpen ? rangeEnd : chunk.baseNs + node.EndNanoseconds;
					if (start >= rangeEnd || end <= rangeStart)
						continue;
					if (start < rangeStart)
						start = rangeStart;
					if (end > rangeEnd)
						end = rangeEnd;
					if (end <= start)
						continue;
					IntervalScratch.Add(new Interval(start, end, node.pathId, chunkOrder + i));
				}
			}

			IntervalScratch.Sort(CompareIntervals);
		}

		private static int CompareIntervals(Interval a, Interval b)
		{
			if (a.Start != b.Start)
				return a.Start < b.Start ? -1 : 1;
			// Outer intervals have the same start but a later end and must open first.
			if (a.End != b.End)
				return a.End > b.End ? -1 : 1;
			return a.Order.CompareTo(b.Order);
		}

		private static void AddPauseProfile(List<FrameProfiler.FrameSnapshot> snapshots, long origin)
		{
			ProfileBuilder pauses = null;
			for (int i = 0; i < snapshots.Count; i++)
			{
				FrameProfiler.FrameSnapshot snapshot = snapshots[i];
				long frameBegin = snapshot.beginTimeNanoseconds;
				long frameEnd = snapshot.endTimeNanoseconds;
				for (int j = 0; j < snapshot.pauseCount; j++)
				{
					FrameProfiler.PauseSpan pause = snapshot.pauses[j];
					long start = frameBegin + (long)pause.startMicroseconds * 1000L;
					long end = frameBegin + (long)pause.endMicroseconds * 1000L;
					if (end > frameEnd)
						end = frameEnd;
					if (end <= start)
						continue;
					if (pauses == null)
					{
						pauses = new ProfileBuilder
						{
							Name = "GC / runtime pauses"
						};
						Profiles.Add(pauses);
					}
					int frame = GetFrameId(FrameProfiler.DescribePause(pause.reason, pause.condemnedGeneration));
					AppendOpen(pauses, frame, start - origin);
					AppendClose(pauses, frame, end - origin);
				}
			}
		}

		private static ProfileBuilder GetProfile(int threadId, ProfilerLabelId nameLabelId, bool isMain)
		{
			if (ProfilesByThread.TryGetValue(threadId, out ProfileBuilder profile))
			{
				if (isMain)
					profile.IsMain = true;
				return profile;
			}

			string name = FrameProfiler.GetLabel(nameLabelId);
			if (string.IsNullOrEmpty(name) || name == "<unknown>")
				name = "Thread " + threadId;
			profile = new ProfileBuilder
			{
				ThreadId = threadId,
				Name = name,
				IsMain = isMain
			};
			ProfilesByThread.Add(threadId, profile);
			Profiles.Add(profile);
			return profile;
		}

		private static int CompareProfiles(ProfileBuilder a, ProfileBuilder b)
		{
			if (a.IsMain != b.IsMain)
				return a.IsMain ? -1 : 1;
			return string.CompareOrdinal(a.Name, b.Name);
		}

		private static int FrameIdForPath(int pathId)
		{
			ProfilerLabelId labelId = FrameProfiler.PathLabel(pathId);
			if (!labelId.IsValid)
				return GetFrameId("<unknown>");
			if (LabelFrameIds.TryGetValue(labelId.Value, out int frame))
				return frame;
			frame = GetFrameId(FrameProfiler.GetLabel(labelId));
			LabelFrameIds.Add(labelId.Value, frame);
			return frame;
		}

		private static int GetFrameId(string name)
		{
			if (FrameIds.TryGetValue(name, out int frame))
				return frame;
			frame = FrameNames.Count;
			FrameIds.Add(name, frame);
			FrameNames.Add(name);
			return frame;
		}

		private static void AppendOpen(ProfileBuilder profile, int frame, long at)
		{
			if (at < profile.LastAt)
				at = profile.LastAt;
			profile.Events.Add(new Event(frame, at, true));
			profile.LastAt = at;
			if (at > profile.EndAt)
				profile.EndAt = at;
		}

		private static void AppendClose(ProfileBuilder profile, int frame, long at)
		{
			if (at < profile.LastAt)
				at = profile.LastAt;
			profile.Events.Add(new Event(frame, at, false));
			profile.LastAt = at;
			if (at > profile.EndAt)
				profile.EndAt = at;
		}

		private static string WriteSpeedscope()
		{
			string directory = GetExportDirectory();
			Directory.CreateDirectory(directory);
			string fileName = "YaOpt-Flame-" +
				DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) +
				".speedscope.json";
			string path = Path.Combine(directory, fileName);

			using (var writer = new StreamWriter(path, false, new UTF8Encoding(false), 1 << 20))
			{
				writer.Write("{\"$schema\":");
				WriteJsonString(writer, SchemaUrl);
				writer.Write(",\"name\":");
				WriteJsonString(writer, "YaOpt profiler flamegraph");
				writer.Write(",\"exporter\":");
				WriteJsonString(writer, ExporterName);
				writer.Write(",\"activeProfileIndex\":0,\"shared\":{\"frames\":[");
				for (int i = 0; i < FrameNames.Count; i++)
				{
					if (i > 0)
						writer.Write(',');
					writer.Write("{\"name\":");
					WriteJsonString(writer, FrameNames[i]);
					writer.Write('}');
				}
				writer.Write("]},\"profiles\":[");

				bool firstProfile = true;
				for (int i = 0; i < Profiles.Count; i++)
				{
					ProfileBuilder profile = Profiles[i];
					if (profile.Events.Count == 0)
						continue;
					if (!firstProfile)
						writer.Write(',');
					firstProfile = false;

					writer.Write("{\"type\":\"evented\",\"name\":");
					WriteJsonString(writer, profile.Name);
					writer.Write(",\"unit\":\"milliseconds\",\"startValue\":0,\"endValue\":");
					writer.Write(FormatMilliseconds(profile.EndAt));
					writer.Write(",\"events\":[");
					for (int j = 0; j < profile.Events.Count; j++)
					{
						if (j > 0)
							writer.Write(',');
						Event evt = profile.Events[j];
						writer.Write("{\"type\":\"");
						writer.Write(evt.Open ? 'O' : 'C');
						writer.Write("\",\"frame\":");
						writer.Write(evt.Frame);
						writer.Write(",\"at\":");
						writer.Write(FormatMilliseconds(evt.At));
						writer.Write('}');
					}
					writer.Write("]}");
				}

				writer.Write("]}");
			}

			return path;
		}

		private static string GetExportDirectory()
		{
			// Next to Player.log, in the Logs subfolder of the save data folder. Falls back to the
			// folder root when the subfolder cannot be created, so the export never fails silently.
			var root = GenFilePaths.SaveDataFolderPath;
			try
			{
				var dir = Path.Combine(root, LogFolderName);
				Directory.CreateDirectory(dir);
				return dir;
			}
			catch (Exception)
			{
				return root;
			}
		}

		private static string FormatMilliseconds(long nanoseconds)
		{
			return (nanoseconds / 1000000.0).ToString("0.######", CultureInfo.InvariantCulture);
		}

		private static void WriteJsonString(TextWriter writer, string value)
		{
			writer.Write('"');
			for (int i = 0; i < value.Length; i++)
			{
				char c = value[i];
				switch (c)
				{
					case '"':
						writer.Write("\\\"");
						break;
					case '\\':
						writer.Write("\\\\");
						break;
					case '\n':
						writer.Write("\\n");
						break;
					case '\r':
						writer.Write("\\r");
						break;
					case '\t':
						writer.Write("\\t");
						break;
					case '\b':
						writer.Write("\\b");
						break;
					case '\f':
						writer.Write("\\f");
						break;
					default:
						if (c < 0x20)
						{
							writer.Write("\\u");
							writer.Write(((int)c).ToString("x4", CultureInfo.InvariantCulture));
						}
						else
						{
							writer.Write(c);
						}
						break;
				}
			}
			writer.Write('"');
		}
	}
}
