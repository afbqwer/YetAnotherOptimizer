#if YAOPT_ATLAS_PROBE
// Atlas page probe: attributes the VRAM held by GlobalTextureAtlasManager static atlas pages to
// the mods and source textures packed into each page. Compiled only when the YAOPT_ATLAS_PROBE
// symbol is set:
//
//   dotnet build Source/YaOpt.sln -c Release -p:YaOptAtlasProbe=true
//
// A normal build leaves this file empty; keep the probe out of shipped assemblies.
//
// Why this exists: the in-game VRAM profiler shows GpuMemoryCategory.Atlas as a lump sum (or the
// page labels with dimensions), but not what fills those pages. StaticTextureAtlas keeps its
// packing map private, so there is no way to tell from the game which mod or texture is
// responsible for the atlas VRAM.
//
// What is reported:
//
//   - After GlobalTextureAtlasManager.BakeStaticAtlases, one section per atlas: group, mask
//     presence, page dimensions, mip count, format (BC7 vs uncompressed RGBA32), VMA allocation
//     bytes, tile count, packing utilisation and the unused remainder.
//   - Every colour tile's page footprint (uvRect size + TexturePadding) is charged a share of its
//     page's allocated bytes, with the mask page included when the atlas has one. Shares are summed
//     per content source (a loaded mod, the base game's RimWorld_Data, or generated/unmatched) and
//     the largest tiles are ranked, so both a mod that swells the pages with many small tiles and
//     one oversized texture show up.
//   - Per-source detail: each source's share broken down by atlas group and page, plus its textures
//     (aggregated by path, with the pages each texture appears on).
//   - A cross-check against GpuMemoryTracker's Atlas category lists every tracked Atlas allocation
//     and flags any that is not a page in the static atlas list (an orphaned page keeps its
//     allocation after RecreatePages, so this is where a leak would surface).
//   - PawnTextureAtlas pages (2048x2048 RenderTargets) are summarised at bake time and again
//     whenever their page count changes in GlobalTextureAtlasManagerUpdate.
//
// The concise report goes to the log; the same report plus the complete per-tile listing (every
// tile on every page) is written to AtlasPageReport_<timestamp>.txt next to Player.log (the
// game's Logs folder).
// The probe only reads engine and mod state and changes nothing.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using HarmonyLib;
using UnityEngine;
using Verse;
using Waylith.Graphics;
using Waylith.Graphics.Textures;
using YaOpt.Patches.Early;

namespace YaOpt.Helpers
{
	internal static class AtlasPageProbe
	{
		private const string Prefix = "[YaOpt-AtlasProbe] ";
		private const int MaxSourceRowsInLog = 80;
		private const int MaxTileRowsInLog = 80;
		private const int MaxTrackedRowsInLog = 48;
		private const int TopSourcesPerPage = 4;
		private const int TopTilesPerPage = 4;
		private const int MaxSourceDetailInLog = 12;
		private const int MaxTexturesPerSourceInLog = 6;
		private const int MaxRelPathLength = 110;

		private static readonly double _perMs = Stopwatch.Frequency / 1000.0;
		private static int _lastPawnAtlasCount = -1;

		private sealed class SourceBucket
		{
			public string Key;
			public string Display;
			public long Bytes;
			public long AreaPx;
			public long FootprintPx;
			public long Tiles;
			public int PageCount;
		}

		private sealed class TileRow
		{
			public string PageLabel;
			public string Group;
			public string SourceKey;
			public string SourceDisplay;
			public string RelativePath;
			public int Width;
			public int Height;
			public long AreaPx;
			public long FootprintPx;
			public long Bytes;
		}

		private sealed class TextureBucket
		{
			public string RelativePath;
			public int Width;
			public int Height;
			public long Bytes;
			public long AreaPx;
			public long Tiles;
			public HashSet<string> Pages = new HashSet<string>(StringComparer.Ordinal);
		}

		private struct PageDesc
		{
			public bool Present;
			public string Name;
			public int Width;
			public int Height;
			public int Mips;
			public string Format;
			public string VkFormat;
			public long Allocated;
			public long Estimated;
			public bool Resident;
			public bool HostResident;

			public long Cost => Resident ? Allocated : Estimated;
		}

		private struct ModRoot
		{
			public string Prefix;
			public string Key;
			public string Display;
		}

		/// <summary>Called from the BakeStaticAtlases postfix once static pages are built.</summary>
		internal static void OnStaticAtlasesBaked(long bakeTicks)
		{
			try
			{
				DumpStaticAtlases(bakeTicks);
			}
			catch (Exception ex)
			{
				YaOptMod.Warning(Prefix + "dump failed: " + ex);
			}
		}

		/// <summary>Called every frame from GlobalTextureAtlasManagerUpdate; logs when pawn pages grow.</summary>
		internal static void OnAtlasManagerUpdate()
		{
			try
			{
				var list = GlobalTextureAtlasManager.pawnTextureAtlases;
				var count = list?.Count ?? 0;
				if (count == _lastPawnAtlasCount)
					return;

				_lastPawnAtlasCount = count;
				YaOptMod.Log(Prefix + "pawn atlases changed: " + DescribePawnAtlases());
			}
			catch (Exception ex)
			{
				YaOptMod.Warning(Prefix + "pawn atlas update failed: " + ex.GetType().Name + ": " + ex.Message);
			}
		}

		private static void DumpStaticAtlases(long bakeTicks)
		{
			var probeStart = Stopwatch.GetTimestamp();
			var captureAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
			var atlases = GlobalTextureAtlasManager.staticTextureAtlases;
			var modRoots = BuildModRoots();
			var bySource = new Dictionary<string, SourceBucket>(StringComparer.Ordinal);
			var tilesBySource = new Dictionary<string, List<TileRow>>(StringComparer.Ordinal);
			var tileRows = new List<TileRow>();
			var pageRows = new List<List<TileRow>>();
			var pageNames = new HashSet<string>(StringComparer.Ordinal);

			var log = new StringBuilder(32768);
			var full = new StringBuilder(65536);
			long totalAlloc = 0, totalBilled = 0, totalTiles = 0, totalTileArea = 0, totalFootprint = 0, totalPixels = 0;
			int colorPages = 0, maskPages = 0, skippedTextures = 0, missingRects = 0;

			AppendEnvironment(log);
			log.AppendLine(Prefix + "static atlas bake: " + (atlases?.Count ?? 0) + " StaticTextureAtlas entries");

			if (atlases != null)
			{
				for (var ai = 0; ai < atlases.Count; ai++)
				{
					var rows = new List<TileRow>();
					pageRows.Add(rows);

					var atlas = atlases[ai];
					if (atlas == null)
						continue;

					var colorTex = atlas.ColorTexture;
					if (colorTex == null)
					{
						skippedTextures++;
						continue;
					}

					var maskTex = atlas.MaskTexture;
					var color = Describe(colorTex);
					var mask = Describe(maskTex);
					colorPages++;
					if (!string.IsNullOrEmpty(color.Name))
						pageNames.Add(color.Name);
					if (mask.Present)
					{
						maskPages++;
						if (!string.IsNullOrEmpty(mask.Name))
							pageNames.Add(mask.Name);
					}

					if (color.Width <= 0 || color.Height <= 0)
					{
						skippedTextures++;
						continue;
					}

					var pagePixels = (long)color.Width * color.Height;
					var pageCost = color.Cost + (mask.Present ? mask.Cost : 0);
					totalPixels += pagePixels;
					totalAlloc += (color.Resident ? color.Allocated : 0) + (mask.Present && mask.Resident ? mask.Allocated : 0);
					totalBilled += pageCost;

					var groupName = atlas.groupKey.ToString();
					var pageLabel = "#" + ai + " " + groupName;
					var pageSources = new Dictionary<string, SourceBucket>(StringComparer.Ordinal);
					long pageFootprint = 0, pageTileArea = 0, pageAttributed = 0;

					var textures = atlas.textures;
					var tiles = atlas.tiles;
					if (textures != null)
					{
						for (var ti = 0; ti < textures.Count; ti++)
						{
							var tex = textures[ti];
							if (tex == null)
							{
								skippedTextures++;
								continue;
							}

							StaticTextureAtlasTile tile = null;
							if (tiles != null)
								tiles.TryGetValue(tex, out tile);

							long fw, fh;
							if (tile != null)
							{
								var uv = tile.uvRect;
								fw = Math.Max(1L, (long)Math.Round(uv.width * color.Width)) + StaticTextureAtlas.TexturePadding;
								fh = Math.Max(1L, (long)Math.Round(uv.height * color.Height)) + StaticTextureAtlas.TexturePadding;
							}
							else
							{
								missingRects++;
								fw = Math.Max(1, tex.width) + StaticTextureAtlas.TexturePadding;
								fh = Math.Max(1, tex.height) + StaticTextureAtlas.TexturePadding;
							}

							var footprint = fw * fh;
							var width = Math.Max(0, tex.width);
							var height = Math.Max(0, tex.height);
							var area = (long)Math.Max(1, width) * Math.Max(1, height);
							var bytes = pageCost > 0 ? (long)Math.Round(pageCost * ((double)footprint / pagePixels)) : 0;

							ResolveSource(tex, modRoots, out var sourceKey, out var sourceDisplay, out var relativePath);

							pageFootprint += footprint;
							pageTileArea += area;
							pageAttributed += bytes;
							AddToBucket(bySource, sourceKey, sourceDisplay, bytes, area, footprint);
							AddToBucket(pageSources, sourceKey, sourceDisplay, bytes, area, footprint);

							var row = new TileRow
							{
								PageLabel = pageLabel,
								Group = groupName,
								SourceKey = sourceKey,
								SourceDisplay = sourceDisplay,
								RelativePath = relativePath,
								Width = width,
								Height = height,
								AreaPx = area,
								FootprintPx = footprint,
								Bytes = bytes
							};
							rows.Add(row);
							tileRows.Add(row);
							if (!tilesBySource.TryGetValue(sourceKey, out var sourceRows))
							{
								sourceRows = new List<TileRow>();
								tilesBySource[sourceKey] = sourceRows;
							}
							sourceRows.Add(row);
						}
					}

					foreach (var key in pageSources.Keys)
					{
						if (bySource.TryGetValue(key, out var bucket))
							bucket.PageCount++;
					}

					totalTiles += rows.Count;
					totalTileArea += pageTileArea;
					totalFootprint += pageFootprint;

					AppendPage(log, ai, atlas, color, mask, rows.Count, pagePixels, pageCost, pageFootprint, pageAttributed, pageSources, rows);
				}
			}

			log.AppendLine(Prefix + "===== totals =====");
			log.AppendLine(Prefix + "pages: color=" + colorPages + ", mask=" + maskPages +
				", billed=" + FormatBytes(totalBilled) +
				", resident alloc=" + FormatBytes(totalAlloc) +
				", tiles=" + totalTiles +
				", skippedTextures=" + skippedTextures +
				", missingTileRects=" + missingRects +
				", adoptedFromCache=" + CountAdopted(atlases));
			log.AppendLine(Prefix + "packing: tileArea=" + Mpx(totalTileArea) +
				", footprint=" + Mpx(totalFootprint) +
				", pagePixels=" + Mpx(totalPixels) +
				", utilisation=" + Percent(totalFootprint, totalPixels));
			AppendGpuCategorySnapshot(log);

			var sortedSources = new List<SourceBucket>(bySource.Values);
			sortedSources.Sort((a, b) =>
			{
				var c = b.Bytes.CompareTo(a.Bytes);
				return c != 0 ? c : string.CompareOrdinal(a.Display, b.Display);
			});
			AppendSources(log, "===== VRAM by source (tile footprint share of each page's allocated bytes) =====", sortedSources, totalBilled, MaxSourceRowsInLog);
			AppendPerSourceDetail(log, "===== per-source detail (top " + MaxSourceDetailInLog + " sources, top " + MaxTexturesPerSourceInLog + " textures each) =====",
				sortedSources, tilesBySource, totalBilled, MaxSourceDetailInLog, MaxTexturesPerSourceInLog);

			var sortedTiles = new List<TileRow>(tileRows);
			sortedTiles.Sort(CompareTiles);
			AppendTopTiles(log, sortedTiles, totalBilled, MaxTileRowsInLog);

			var atlasAllocs = CollectAtlasAllocations();
			AppendTracker(log, atlasAllocs, pageNames, totalAlloc, colorPages + maskPages, MaxTrackedRowsInLog);

			log.AppendLine(Prefix + "pawn atlases: " + DescribePawnAtlases());
			log.AppendLine(Prefix + "note: per-tile bytes are the tile footprint share of its page's allocated bytes; page slack is padding and unused space.");

			full.Append(log);
			full.AppendLine();
			full.AppendLine("===== full tile listing (every colour tile per page, sorted by page footprint) =====");
			for (var ai = 0; ai < pageRows.Count; ai++)
			{
				var rows = pageRows[ai];
				if (rows.Count == 0)
					continue;
				var sortedRows = new List<TileRow>(rows);
				sortedRows.Sort(CompareTiles);
				full.AppendLine("--- page " + sortedRows[0].PageLabel + " (" + rows.Count + " tiles) ---");
				for (var i = 0; i < sortedRows.Count; i++)
				{
					var row = sortedRows[i];
					full.AppendLine("  " + row.Width + "x" + row.Height +
						"\tfootprint=" + row.FootprintPx +
						"\tbytes=" + FormatBytes(row.Bytes) +
						"\tsource=" + row.SourceDisplay +
						"\t" + row.RelativePath);
				}
			}

			full.AppendLine();
			AppendSources(full, "===== full source table (all sources) =====", sortedSources, totalBilled, int.MaxValue);
			full.AppendLine();
			AppendPerSourceDetail(full, "===== per-source detail (all sources, all textures) =====",
				sortedSources, tilesBySource, totalBilled, int.MaxValue, int.MaxValue);
			full.AppendLine();
			AppendTracker(full, atlasAllocs, pageNames, totalAlloc, colorPages + maskPages, int.MaxValue);
			full.AppendLine();
			full.AppendLine(Prefix + "pawn atlases: " + DescribePawnAtlases());
			var buildTicks = Stopwatch.GetTimestamp() - probeStart;
			full.AppendLine(Prefix + "timing: captureAt=" + captureAt + ", bake=" + Ms(bakeTicks) + " ms, totalTiles=" + totalTiles);

			var writeStart = Stopwatch.GetTimestamp();
			var path = WriteReportFile(full);
			var writeTicks = Stopwatch.GetTimestamp() - writeStart;
			if (!string.IsNullOrEmpty(path))
				log.AppendLine(Prefix + "full per-tile report: " + path);
			log.AppendLine(Prefix + "timing: captureAt=" + captureAt + ", bake=" + Ms(bakeTicks) + " ms, probe=" + Ms(buildTicks) + " ms, write=" + Ms(writeTicks) + " ms (no gameplay impact, runs once after BakeStaticAtlases)");

			YaOptMod.Log(log.ToString());
		}

		private static void AppendEnvironment(StringBuilder sb)
		{
			sb.AppendLine(Prefix + "environment: compression=" + GlobalTextureAtlasManager.AtlasCompressionEnabled +
				" (target=" + TextureCompressionSettings.Target + ", quality=" + TextureCompressionSettings.Quality.ToString("F2") + ")" +
				", residency=" + Waylith.Rendering.TextureResidency.Policy +
				", deviceLocalHeap=" + FormatBytes(Waylith.Rendering.TextureResidency.DeviceLocalHeapBytes) +
				", offloaded=" + FormatBytes(Waylith.Rendering.TextureResidency.OffloadedBytes) + "/" + Waylith.Rendering.TextureResidency.OffloadedCount +
				", maxAtlasSize=" + StaticTextureAtlas.MaxAtlasSize +
				", maxPagePixels=" + Mpx(StaticTextureAtlas.MaxPagePixels) +
				", maxPixelsPerAtlas=" + Mpx(StaticTextureAtlas.MaxPixelsPerAtlas) +
				", noEvictAtlasSources=" + GenCommandLine.CommandLineArgPassed("noEvictAtlasSources"));
		}

		private static PageDesc Describe(UnityEngine.Texture2D tex)
		{
			var desc = new PageDesc();
			if (tex == null)
				return desc;

			desc.Present = true;
			desc.Name = tex.name ?? string.Empty;
			desc.Width = tex.width;
			desc.Height = tex.height;
			desc.Mips = tex.mipmapCount;

			var core = tex.CoreTexture;
			var format = core?.CpuData?.Format ?? Waylith.Rendering.LoadedTextureFormat.Rgba32;
			desc.Format = format.ToString();

			var gpu = core?.GpuResource;
			if (gpu != null && !gpu.IsDisposed)
			{
				desc.Resident = true;
				desc.Allocated = gpu.AllocatedBytes;
				desc.HostResident = gpu.IsHostResident;
				desc.VkFormat = gpu.Format.ToString();
			}

			desc.Estimated = EstimateBytes(desc.Width, desc.Height, desc.Mips, format);
			return desc;
		}

		private static void AppendPage(StringBuilder sb, int index, StaticTextureAtlas atlas, PageDesc color, PageDesc mask,
			int tileCount, long pagePixels, long pageCost, long pageFootprint, long pageAttributed,
			Dictionary<string, SourceBucket> pageSources, List<TileRow> rows)
		{
			sb.AppendLine(Prefix + "PAGE " + index + " [" + atlas.groupKey + "] billed=" + FormatBytes(pageCost) +
				", tiles=" + tileCount + ", util=" + Percent(pageFootprint, pagePixels) +
				", slack=" + FormatBytes(Math.Max(0L, pageCost - pageAttributed)) +
				", adoptedFromCache=" + atlas.AdoptedFromCache);
			AppendPageTexture(sb, "  color", color, atlas.CacheKey(mask: false));
			if (mask.Present)
				AppendPageTexture(sb, "  mask ", mask, atlas.CacheKey(mask: true));

			if (pageSources.Count > 0)
			{
				var list = new List<SourceBucket>(pageSources.Values);
				list.Sort((a, b) =>
				{
					var c = b.Bytes.CompareTo(a.Bytes);
					return c != 0 ? c : string.CompareOrdinal(a.Display, b.Display);
				});
				var line = new StringBuilder();
				line.Append(Prefix).Append("    top sources: ");
				var shown = Math.Min(list.Count, TopSourcesPerPage);
				for (var i = 0; i < shown; i++)
				{
					if (i > 0)
						line.Append("; ");
					line.Append(list[i].Display).Append(' ').Append(FormatBytes(list[i].Bytes))
						.Append(" (").Append(Percent(list[i].Bytes, pageCost)).Append(", ").Append(list[i].Tiles).Append(" tiles)");
				}
				if (list.Count > shown)
					line.Append("; +").Append(list.Count - shown).Append(" more");
				sb.AppendLine(line.ToString());
			}

			if (rows.Count > 0)
			{
				var sorted = new List<TileRow>(rows);
				sorted.Sort(CompareTiles);
				var line = new StringBuilder();
				line.Append(Prefix).Append("    top tiles: ");
				var shown = Math.Min(sorted.Count, TopTilesPerPage);
				for (var i = 0; i < shown; i++)
				{
					if (i > 0)
						line.Append("; ");
					var row = sorted[i];
					line.Append(row.Width).Append('x').Append(row.Height).Append(' ')
						.Append(FormatBytes(row.Bytes)).Append(" \"").Append(Truncate(row.RelativePath, 70)).Append('"');
				}
				if (sorted.Count > shown)
					line.Append("; +").Append(sorted.Count - shown).Append(" more");
				sb.AppendLine(line.ToString());
			}
		}

		private static void AppendPageTexture(StringBuilder sb, string label, PageDesc page, string cacheKey)
		{
			if (!page.Present)
				return;
			sb.AppendLine(Prefix + label + ": \"" + page.Name + "\" " + page.Width + "x" + page.Height +
				" mips=" + page.Mips + " fmt=" + page.Format + " vk=" + page.VkFormat +
				" resident=" + page.Resident + (page.Resident ? (page.HostResident ? " (host/system memory)" : "") : " (not uploaded; est)") +
				" alloc=" + FormatBytes(page.Resident ? page.Allocated : 0) +
				" est=" + FormatBytes(page.Estimated) +
				" cache=" + CacheTag(cacheKey));
		}

		private static void AppendGpuCategorySnapshot(StringBuilder sb)
		{
			GpuMemoryTracker.CategoryStat[] stats;
			try
			{
				stats = GpuMemoryTracker.Snapshot();
			}
			catch (Exception ex)
			{
				sb.AppendLine(Prefix + "GPU categories: unavailable (" + ex.GetType().Name + ")");
				return;
			}

			var list = new List<GpuMemoryTracker.CategoryStat>();
			for (var i = 0; i < stats.Length; i++)
			{
				if (stats[i].Bytes > 0 || stats[i].Count > 0)
					list.Add(stats[i]);
			}
			list.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
			var line = new StringBuilder();
			line.Append(Prefix).Append("GPU tracked categories: ");
			for (var i = 0; i < list.Count; i++)
			{
				if (i > 0)
					line.Append(", ");
				line.Append(list[i].Category).Append(' ').Append(FormatBytes(list[i].Bytes)).Append(" (").Append(list[i].Count).Append(')');
			}
			sb.AppendLine(line.ToString());
		}

		private static List<GpuMemoryTracker.TrackedAllocation> CollectAtlasAllocations()
		{
			var result = new List<GpuMemoryTracker.TrackedAllocation>();
			try
			{
				var categories = new[] { GpuMemoryCategory.Atlas };
				GpuMemoryTracker.CollectAllocationsByCategory(categories, result);
				result.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
			}
			catch (Exception ex)
			{
				YaOptMod.Warning(Prefix + "tracker snapshot failed: " + ex.GetType().Name + ": " + ex.Message);
				result.Clear();
			}
			return result;
		}

		private static void AppendTracker(StringBuilder sb, List<GpuMemoryTracker.TrackedAllocation> allocs,
			HashSet<string> pageNames, long pageAllocSum, int pageCount, int maxRows)
		{
			long tracked = 0, unmatchedBytes = 0;
			int unmatched = 0;
			for (var i = 0; i < allocs.Count; i++)
			{
				tracked += allocs[i].Bytes;
				var name = allocs[i].Name ?? string.Empty;
				if (!pageNames.Contains(name))
				{
					unmatched++;
					unmatchedBytes += allocs[i].Bytes;
				}
			}

			sb.AppendLine(Prefix + "===== GpuMemoryTracker category=Atlas" + (maxRows == int.MaxValue ? " (all allocations)" : string.Empty) + " =====");
			sb.AppendLine(Prefix + "tracked=" + FormatBytes(tracked) + " in " + allocs.Count + " allocation(s)" +
				"; static page list=" + FormatBytes(pageAllocSum) + " in " + pageCount + " page(s)" +
				"; not in page list=" + unmatched + " (" + FormatBytes(unmatchedBytes) + ")");

			var shown = Math.Min(allocs.Count, maxRows);
			for (var i = 0; i < shown; i++)
			{
				var alloc = allocs[i];
				var name = alloc.Name ?? "(unnamed)";
				var matched = pageNames.Contains(alloc.Name ?? string.Empty);
				sb.AppendLine(Prefix + "  " + (i + 1) + ". " + FormatBytes(alloc.Bytes) + " \"" + name + "\"" +
					(matched ? string.Empty : "  <-- NOT IN PAGE LIST") +
					(string.IsNullOrEmpty(alloc.Detail) ? string.Empty : "  [" + alloc.Detail + "]"));
			}
			if (allocs.Count > shown)
			{
				long restBytes = 0;
				for (var i = shown; i < allocs.Count; i++)
					restBytes += allocs[i].Bytes;
				sb.AppendLine(Prefix + "  ... and " + (allocs.Count - shown) + " more allocation(s): " + FormatBytes(restBytes));
			}
		}

		private static void AppendSources(StringBuilder sb, string title, List<SourceBucket> sortedSources, long totalBilled, int maxRows)
		{
			sb.AppendLine(Prefix + title);
			if (sortedSources.Count == 0)
			{
				sb.AppendLine(Prefix + "  (no tiles)");
				return;
			}

			var shown = Math.Min(sortedSources.Count, maxRows);
			for (var i = 0; i < shown; i++)
			{
				var bucket = sortedSources[i];
				sb.AppendLine(Prefix + "  " + (i + 1) + ". " + bucket.Display + ": " + FormatBytes(bucket.Bytes) +
					" (" + Percent(bucket.Bytes, totalBilled) + ")" +
					", tiles=" + bucket.Tiles +
					", area=" + Mpx(bucket.AreaPx) +
					", pages=" + bucket.PageCount);
			}

			if (sortedSources.Count > shown)
			{
				long restBytes = 0, restTiles = 0;
				for (var i = shown; i < sortedSources.Count; i++)
				{
					restBytes += sortedSources[i].Bytes;
					restTiles += sortedSources[i].Tiles;
				}
				sb.AppendLine(Prefix + "  ... and " + (sortedSources.Count - shown) + " more source(s): " +
					FormatBytes(restBytes) + ", tiles=" + restTiles);
			}
		}

		private static void AppendPerSourceDetail(StringBuilder sb, string title, List<SourceBucket> sortedSources,
			Dictionary<string, List<TileRow>> tilesBySource, long totalBilled, int maxSources, int maxTextures)
		{
			sb.AppendLine(Prefix + title);
			if (sortedSources.Count == 0)
			{
				sb.AppendLine(Prefix + "  (no tiles)");
				return;
			}

			var shown = Math.Min(sortedSources.Count, maxSources);
			for (var i = 0; i < shown; i++)
			{
				var bucket = sortedSources[i];
				if (!tilesBySource.TryGetValue(bucket.Key, out var rows) || rows.Count == 0)
					continue;

				sb.AppendLine(Prefix + "--- " + (i + 1) + ". " + bucket.Display + ": " + FormatBytes(bucket.Bytes) +
					" (" + Percent(bucket.Bytes, totalBilled) + "), tiles=" + bucket.Tiles +
					", area=" + Mpx(bucket.AreaPx) + ", pages=" + bucket.PageCount + " ---");

				var byGroup = new Dictionary<string, SourceBucket>(StringComparer.Ordinal);
				var groupPages = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
				var byPage = new Dictionary<string, SourceBucket>(StringComparer.Ordinal);
				var byTexture = new Dictionary<string, TextureBucket>(StringComparer.Ordinal);
				for (var ri = 0; ri < rows.Count; ri++)
				{
					var row = rows[ri];
					AddToBucket(byGroup, row.Group, row.Group, row.Bytes, row.AreaPx, row.FootprintPx);
					if (!groupPages.TryGetValue(row.Group, out var pagesForGroup))
					{
						pagesForGroup = new HashSet<string>(StringComparer.Ordinal);
						groupPages[row.Group] = pagesForGroup;
					}
					pagesForGroup.Add(row.PageLabel);

					AddToBucket(byPage, row.PageLabel, row.PageLabel, row.Bytes, row.AreaPx, row.FootprintPx);

					if (!byTexture.TryGetValue(row.RelativePath, out var tex))
					{
						tex = new TextureBucket
						{
							RelativePath = row.RelativePath,
							Width = row.Width,
							Height = row.Height
						};
						byTexture[row.RelativePath] = tex;
					}
					tex.Bytes += row.Bytes;
					tex.AreaPx += row.AreaPx;
					tex.Tiles++;
					tex.Pages.Add(row.PageLabel);
				}

				var groups = new List<SourceBucket>(byGroup.Values);
				groups.Sort((a, b) =>
				{
					var c = b.Bytes.CompareTo(a.Bytes);
					return c != 0 ? c : string.CompareOrdinal(a.Display, b.Display);
				});
				var line = new StringBuilder();
				line.Append(Prefix).Append("  groups: ");
				for (var gi = 0; gi < groups.Count; gi++)
				{
					if (gi > 0)
						line.Append("; ");
					var g = groups[gi];
					var pageCount = groupPages[g.Key].Count;
					line.Append(g.Display).Append(' ').Append(FormatBytes(g.Bytes))
						.Append(" (").Append(Percent(g.Bytes, bucket.Bytes)).Append(", ")
						.Append(g.Tiles).Append(" tiles, ").Append(pageCount).Append(pageCount == 1 ? " page)" : " pages)");
				}
				sb.AppendLine(line.ToString());

				var pages = new List<SourceBucket>(byPage.Values);
				pages.Sort((a, b) =>
				{
					var c = b.Bytes.CompareTo(a.Bytes);
					return c != 0 ? c : string.CompareOrdinal(a.Display, b.Display);
				});
				line.Clear();
				line.Append(Prefix).Append("  pages: ");
				for (var pi = 0; pi < pages.Count; pi++)
				{
					if (pi > 0)
						line.Append("; ");
					line.Append(pages[pi].Display).Append(' ').Append(FormatBytes(pages[pi].Bytes))
						.Append(" / ").Append(pages[pi].Tiles).Append(" tiles");
				}
				sb.AppendLine(line.ToString());

				var textures = new List<TextureBucket>(byTexture.Values);
				textures.Sort((a, b) =>
				{
					var c = b.Bytes.CompareTo(a.Bytes);
					return c != 0 ? c : string.CompareOrdinal(a.RelativePath, b.RelativePath);
				});
				sb.AppendLine(Prefix + "  textures (" + textures.Count + " unique, " + rows.Count + " tile(s)):");
				var texShown = Math.Min(textures.Count, maxTextures);
				for (var ti = 0; ti < texShown; ti++)
				{
					var tex = textures[ti];
					var suffix = tex.Tiles > 1
						? " x" + tex.Tiles + " on " + DescribePages(tex.Pages)
						: " on " + DescribePages(tex.Pages);
					sb.AppendLine(Prefix + "    " + tex.Width + "x" + tex.Height + " " + FormatBytes(tex.Bytes) + " \"" +
						Truncate(tex.RelativePath, MaxRelPathLength) + "\"" + suffix);
				}
				if (textures.Count > texShown)
				{
					long restBytes = 0;
					for (var ti = texShown; ti < textures.Count; ti++)
						restBytes += textures[ti].Bytes;
					sb.AppendLine(Prefix + "    ... and " + (textures.Count - texShown) + " more texture(s): " + FormatBytes(restBytes));
				}
			}

			if (sortedSources.Count > shown)
			{
				long restBytes = 0, restTiles = 0;
				for (var i = shown; i < sortedSources.Count; i++)
				{
					restBytes += sortedSources[i].Bytes;
					restTiles += sortedSources[i].Tiles;
				}
				sb.AppendLine(Prefix + "  ... and " + (sortedSources.Count - shown) + " more source(s): " +
					FormatBytes(restBytes) + ", tiles=" + restTiles);
			}
		}

		private static string DescribePages(HashSet<string> pages)
		{
			var list = new List<string>(pages);
			list.Sort(StringComparer.Ordinal);
			if (list.Count <= 4)
				return string.Join(", ", list.ToArray());
			return string.Join(", ", list.GetRange(0, 3).ToArray()) + ", +" + (list.Count - 3) + " more";
		}

		private static void AppendTopTiles(StringBuilder sb, List<TileRow> sortedTiles, long totalBilled, int maxRows)
		{
			sb.AppendLine(Prefix + "===== largest tiles in static atlas pages =====");
			if (sortedTiles.Count == 0)
			{
				sb.AppendLine(Prefix + "  (no tiles)");
				return;
			}

			var shown = Math.Min(sortedTiles.Count, maxRows);
			for (var i = 0; i < shown; i++)
			{
				var row = sortedTiles[i];
				sb.AppendLine(Prefix + "  " + (i + 1) + ". " + row.Width + "x" + row.Height + " " +
					FormatBytes(row.Bytes) + " (" + Percent(row.Bytes, totalBilled) + ") | " +
					row.SourceDisplay + " | " + Truncate(row.RelativePath, MaxRelPathLength) + " | page " + row.PageLabel);
			}
			if (sortedTiles.Count > shown)
			{
				long restBytes = 0;
				for (var i = shown; i < sortedTiles.Count; i++)
					restBytes += sortedTiles[i].Bytes;
				sb.AppendLine(Prefix + "  ... and " + (sortedTiles.Count - shown) + " more tile(s): " + FormatBytes(restBytes));
			}
		}

		private static int CompareTiles(TileRow a, TileRow b)
		{
			var c = b.Bytes.CompareTo(a.Bytes);
			if (c != 0)
				return c;
			c = b.AreaPx.CompareTo(a.AreaPx);
			if (c != 0)
				return c;
			return string.CompareOrdinal(a.RelativePath, b.RelativePath);
		}

		private static int CountAdopted(List<StaticTextureAtlas> atlases)
		{
			if (atlases == null)
				return 0;
			var count = 0;
			for (var i = 0; i < atlases.Count; i++)
			{
				if (atlases[i] != null && atlases[i].AdoptedFromCache)
					count++;
			}
			return count;
		}

		private static void AddToBucket(Dictionary<string, SourceBucket> table, string key, string display,
			long bytes, long area, long footprint)
		{
			if (!table.TryGetValue(key, out var bucket))
			{
				bucket = new SourceBucket { Key = key, Display = display };
				table[key] = bucket;
			}
			bucket.Bytes += bytes;
			bucket.AreaPx += area;
			bucket.FootprintPx += footprint;
			bucket.Tiles++;
		}

		private static List<ModRoot> BuildModRoots()
		{
			var list = new List<ModRoot>();
			try
			{
				var mods = LoadedModManager.RunningModsListForReading;
				if (mods != null)
				{
					for (var i = 0; i < mods.Count; i++)
					{
						var mod = mods[i];
						if (mod == null)
							continue;
						var root = NormalizePath(mod.RootDir);
						if (root.Length == 0)
							continue;
						var packageId = mod.PackageId ?? string.Empty;
						var name = string.IsNullOrEmpty(mod.Name) ? mod.FolderName : mod.Name;
						list.Add(new ModRoot
						{
							Prefix = root + "/",
							Key = packageId.Length > 0 ? packageId : "root:" + root,
							Display = packageId.Length > 0 ? name + " [" + packageId + "]" : name
						});
					}
				}
			}
			catch (Exception ex)
			{
				YaOptMod.Warning(Prefix + "could not enumerate running mods: " + ex.Message);
			}

			// Unity's data folder (RimWorld_Data) holds the built-in Resources/Textures the base game
			// loads directly; those paths are not under any running mod's RootDir.
			try
			{
				var dataPath = NormalizePath(UnityData.dataPath);
				if (dataPath.Length > 0)
				{
					list.Add(new ModRoot
					{
						Prefix = dataPath + "/",
						Key = "ludeon.rimworld.base",
						Display = "RimWorld (base game)"
					});
				}
			}
			catch (Exception)
			{
			}

			list.Sort((a, b) => b.Prefix.Length.CompareTo(a.Prefix.Length));
			return list;
		}

		private static void ResolveSource(UnityEngine.Texture2D tex, List<ModRoot> modRoots,
			out string key, out string display, out string relativePath)
		{
			var core = tex.CoreTexture;
			var sourcePath = core?.SourcePath;
			if (!string.IsNullOrEmpty(sourcePath))
			{
				var norm = sourcePath.Replace('\\', '/');
				for (var i = 0; i < modRoots.Count; i++)
				{
					var root = modRoots[i];
					if (norm.StartsWith(root.Prefix, StringComparison.OrdinalIgnoreCase))
					{
						key = root.Key;
						display = root.Display;
						relativePath = norm.Substring(root.Prefix.Length);
						return;
					}
				}
				key = "(unmatched path)";
				display = "(unmatched source path)";
				relativePath = norm;
				return;
			}

			key = "(generated)";
			display = "(generated / no source path)";
			var name = core?.TrackerName ?? core?.Name ?? tex.name;
			relativePath = string.IsNullOrEmpty(name) ? "(unnamed)" : name;
		}

		private static string DescribePawnAtlases()
		{
			var list = GlobalTextureAtlasManager.pawnTextureAtlases;
			if (list == null || list.Count == 0)
				return "0 pages";

			long bytes = 0;
			int assigned = 0, free = 0;
			for (var i = 0; i < list.Count; i++)
			{
				var atlas = list[i];
				if (atlas == null)
					continue;
				try
				{
					var rt = atlas.RawTexture;
					var gpu = rt?.GpuTexture;
					if (gpu != null && !gpu.IsDisposed)
						bytes += gpu.AllocatedBytes;
					else if (rt != null)
						bytes += (long)rt.width * rt.height * 4;
					assigned += atlas.frameAssignments?.Count ?? 0;
					free += atlas.FreeCount;
				}
				catch (Exception)
				{
				}
			}
			return list.Count + " page(s), " + FormatBytes(bytes) +
				" color buffers, assignedPawns=" + assigned + ", freeFrameSets=" + free +
				" (2048x2048 ARGB32 RenderTarget each, depth buffer not included)";
		}

		private static long EstimateBytes(int width, int height, int mips, Waylith.Rendering.LoadedTextureFormat format)
		{
			if (width <= 0 || height <= 0)
				return 0;
			var block = TexturePixelData.BlockBytes(format);
			var bpp = TexturePixelData.BytesPerPixel(format);
			long total = 0;
			var levels = Math.Max(1, mips);
			for (var mip = 0; mip < levels; mip++)
			{
				var w = Math.Max(1, width >> mip);
				var h = Math.Max(1, height >> mip);
				if (block > 0)
					total += (long)((w + 3) / 4) * ((h + 3) / 4) * block;
				else
					total += (long)w * h * bpp;
			}
			return total;
		}

		private static string WriteReportFile(StringBuilder content)
		{
			try
			{
				var logPath = Application.consoleLogPath;
				var dir = string.IsNullOrEmpty(logPath) ? null : Path.GetDirectoryName(logPath);
				if (string.IsNullOrEmpty(dir))
					dir = Path.Combine(GenFilePaths.SaveDataFolderPath, "Logs");
				if (string.IsNullOrEmpty(dir))
					return null;
				Directory.CreateDirectory(dir);
				var path = Path.Combine(dir, "AtlasPageReport_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt");
				File.WriteAllText(path, content.ToString());
				return path;
			}
			catch (Exception ex)
			{
				YaOptMod.Warning(Prefix + "could not write report file: " + ex.Message);
				return null;
			}
		}

		private static string NormalizePath(string path)
		{
			return path == null ? string.Empty : path.Replace('\\', '/').TrimEnd('/');
		}

		private static string Ms(long ticks)
		{
			return (ticks / _perMs).ToString("F1");
		}

		private static string FormatBytes(long bytes)
		{
			return GpuMemoryReport.FormatBytes(bytes);
		}

		private static string Percent(long part, long total)
		{
			if (total <= 0)
				return "0.0%";
			return ((double)part * 100.0 / total).ToString("F1") + "%";
		}

		private static string Mpx(long pixels)
		{
			return (pixels / 1048576.0).ToString(pixels >= 104857600 ? "F0" : "F1") + " Mpx";
		}

		private static string Truncate(string value, int max)
		{
			if (string.IsNullOrEmpty(value))
				return string.Empty;
			if (value.Length <= max)
				return value;
			return "…" + value.Substring(value.Length - max + 1);
		}

		private static string CacheTag(string key)
		{
			if (string.IsNullOrEmpty(key))
				return "-";
			return key.Length <= 12 ? key : key.Substring(0, 12) + "…";
		}
	}

	/// <summary>
	/// Dumps the static atlas breakdown once the pages are built. Marked [EarlyPatch] because
	/// PlayDataLoader.DoPlayLoad bakes static atlases from its ExecuteWhenFinished callback, which
	/// runs right after StaticConstructorOnStartupUtility.CallAll and therefore before the regular
	/// PatchOnStartup pass (queued by YaOpt's own [StaticConstructorOnStartup]) installs any patches.
	/// </summary>
	[HarmonyPatch(typeof(GlobalTextureAtlasManager), nameof(GlobalTextureAtlasManager.BakeStaticAtlases))]
	[EarlyPatch]
	internal static class Probe_GlobalTextureAtlasManager_BakeStaticAtlases
	{
		private static bool _installedLogged;

		private static bool Prepare()
		{
			if (!_installedLogged)
			{
				_installedLogged = true;
				YaOptMod.Log("[YaOpt-AtlasProbe] installed early (before play data load); the report is dumped after BakeStaticAtlases during startup");
			}
			return true;
		}

		private static void Prefix(out long __state)
		{
			__state = Stopwatch.GetTimestamp();
		}

		private static void Postfix(long __state)
		{
			var bakeTicks = __state == 0 ? 0L : Stopwatch.GetTimestamp() - __state;
			AtlasPageProbe.OnStaticAtlasesBaked(bakeTicks);
		}
	}

	/// <summary>Reports pawn atlas pages whenever their page count changes.</summary>
	[HarmonyPatch(typeof(GlobalTextureAtlasManager), nameof(GlobalTextureAtlasManager.GlobalTextureAtlasManagerUpdate))]
	[EarlyPatch]
	internal static class Probe_GlobalTextureAtlasManager_Update
	{
		private static void Postfix()
		{
			AtlasPageProbe.OnAtlasManagerUpdate();
		}
	}
}
#endif