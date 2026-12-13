using System;
using System.Collections.Generic;

namespace Heron.Utilities.Google3DTiles
{
    public class TileDownloadResult
    {
        public string FilePath { get; set; }
        public long Bytes { get; set; }
        public TileCacheMetadata CacheMetadata { get; set; }
        /// <summary>True if the tile was read from the disk cache rather than downloaded.</summary>
        public bool FromCache { get; set; }
        /// <summary>The tile content URI as given by the tileset (for diagnostics).</summary>
        public string ContentUri { get; set; }
        /// <summary>Session-independent tile identity used for the cache file name (for diagnostics).</summary>
        public string StableKey { get; set; }
        /// <summary>Coarse-to-fine: coarse group of the tile (see PlannedTile.CoarseKey).</summary>
        public string CoarseKey { get; set; }
        /// <summary>Coarse-to-fine: a coarse preview tile.</summary>
        public bool IsCoarse { get; set; }
        /// <summary>Set by callers that read the GLB on the download thread (e.g. GlbReader's RawTile).</summary>
        public object Parsed { get; set; }
        /// <summary>Why a background read was not possible (fallback reason), if any.</summary>
        public string ParseNote { get; set; }
    }

    public class TileDownloader
    {
        private readonly GoogleTilesApi _api;
        private readonly long _capBytes;

        public TileDownloader(GoogleTilesApi api, long capBytes)
        {
            _api = api;
            _capBytes = capBytes <= 0 ? long.MaxValue : capBytes;
        }

        // Backwards compatible Ensure (no progress)
        public List<TileDownloadResult> Ensure(List<PlannedTile> plan, bool download, out long totalBytes, out int skippedForCap)
        {
            return EnsureImpl(plan, download, out totalBytes, out skippedForCap, null);
        }

        // New overload expected by Google3DTilesPoi: progress callback as last parameter
        // Signature matches attempt in Google3DTilesPoi: Ensure(plan, download, out totalBytes, out skippedForCap, progress)
        public List<TileDownloadResult> Ensure(List<PlannedTile> plan, bool download, out long totalBytes, out int skippedForCap, Action<int, int, long, string> progress)
        {
            return EnsureImpl(plan, download, out totalBytes, out skippedForCap, progress);
        }

        // Core implementation. Reports progress via optional Action(doneCount, totalCount, bytesDownloaded, currentFile).
        private List<TileDownloadResult> EnsureImpl(List<PlannedTile> plan, bool download, out long totalBytes, out int skippedForCap, Action<int, int, long, string> progress)
        {
            var results = new List<TileDownloadResult>();
            totalBytes = 0;
            skippedForCap = 0;

            int failedCount = 0;
            Exception firstError = null;
            string firstErrorUri = null;

            if (plan == null) plan = new List<PlannedTile>();
            int totalPlan = plan.Count;

            foreach (var t in plan)
            {
                var uri = t.ContentUri;
                if (string.IsNullOrWhiteSpace(uri)) continue;

                bool fromCache = false;
                long bytes = 0;
                TileCacheMetadata cacheMetadata = null;

                try
                {
                    // Pre-cap check BEFORE downloading
                    // 1. If tile already cached we know precise size after EnsureGlb (fast path) but we can also HEAD first.
                    // 2. If not cached attempt HEAD to estimate size; if estimate available and would exceed cap, stop (partial download).

                    // Try HEAD first for uncached tiles when downloading (cheap) to avoid overshoot.
                    long estSize = -1;
                    // Skip the HEAD request when the tile is already on disk (no network call needed).
                    if (download && !_api.IsGlbCached(uri, t.StableKey))
                    {
                        estSize = _api.HeadContentLength(uri);
                        if (estSize > 0)
                        {
                            if (totalBytes + estSize > _capBytes)
                            {
                                // Would exceed cap; do not download, mark partial and break (desired behavior: stop here)
                                skippedForCap++;
                                break;
                            }
                        }
                    }

                    // Now actually ensure the file (may download or pull from cache)
                    var f = _api.EnsureGlb(uri, t.StableKey, download, out bytes, out fromCache, out cacheMetadata);

                    // If HEAD failed (estSize==-1) and we now know the real size after download; enforce cap.
                    if (totalBytes + bytes > _capBytes)
                    {
                        // Exceeds cap after obtaining tile.
                        // Remove file if we just downloaded it (avoid counting partial tile). If from cache we simply don't include it.
                        skippedForCap++;
                        try
                        {
                            if (!fromCache && System.IO.File.Exists(f))
                            {
                                // Delete the freshly downloaded file so that reruns can attempt again after raising cap.
                                System.IO.File.Delete(f);
                            }
                        }
                        catch { }
                        break; // Stop further downloads.
                    }

                    results.Add(new TileDownloadResult
                    {
                        FilePath = f,
                        Bytes = bytes,
                        CacheMetadata = cacheMetadata,
                        FromCache = fromCache,
                        ContentUri = uri,
                        StableKey = t.StableKey
                    });
                    totalBytes += bytes;

                    // Report progress: doneCount = number of tiles successfully added to results
                    try
                    {
                        progress?.Invoke(results.Count, totalPlan, totalBytes, results.Count > 0 ? results[results.Count - 1].FilePath : string.Empty);
                    }
                    catch
                    {
                        // Swallow progress callback exceptions so downloads are not disrupted
                    }
                }
                catch (Exception ex)
                {
                    failedCount++;
                    if (firstError == null)
                    {
                        firstError = ex;
                        firstErrorUri = uri;
                    }
                    continue;
                }
            }

            // If nothing obtained AND we did not skip for cap -> real failure; else allow empty (cap too small / partial allowed)
            if (results.Count == 0 && skippedForCap == 0)
            {
                if (firstError != null)
                {
                    throw new Exception(
                        "Failed to obtain any tile content (" + (plan != null ? plan.Count : 0) + " planned). " +
                        "This often indicates malformed content URIs, missing required session token, or API access issues. " +
                        "Sample URI: '" + (firstErrorUri ?? "<null>") + "'. Error: " + firstError.Message
                    );
                }
                else
                {
                    throw new Exception("No tiles available: plan was empty or all tiles were invalid.");
                }
            }

            return results;
        }
    }
}
