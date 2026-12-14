using System;
using System.Linq;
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

        /// <summary>GLB downloads running at the same time.</summary>
        public int MaxConcurrent { get; set; } = 5;

        // Core implementation. Downloads run in parallel (MaxConcurrent); results keep plan order.
        // Progress is reported on the calling thread, about 5 times a second: (doneCount, totalCount, bytes, currentFile).
        private List<TileDownloadResult> EnsureImpl(List<PlannedTile> plan, bool download, out long totalBytes, out int skippedForCap, Action<int, int, long, string> progress)
        {
            if (plan == null) plan = new List<PlannedTile>();
            var items = plan.Where(t => !string.IsNullOrWhiteSpace(t?.ContentUri)).ToList();
            int totalPlan = plan.Count;
            var slots = new TileDownloadResult[items.Count];

            long bytesSoFar = 0;
            int done = 0, skipped = 0, failedCount = 0, capHit = 0;
            Exception firstError = null;
            string firstErrorUri = null;
            const long HeadMargin = 64L * 1024 * 1024; // only ask for sizes (HEAD) when close to the cap

            var work = System.Threading.Tasks.Task.Run(() =>
            {
                System.Threading.Tasks.Parallel.For(0, items.Count,
                    new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, MaxConcurrent) }, i =>
                {
                    var t = items[i];
                    var uri = t.ContentUri;
                    if (System.Threading.Volatile.Read(ref capHit) != 0) { System.Threading.Interlocked.Increment(ref skipped); return; }
                    try
                    {
                        // Size check before downloading, only near the cap and only for tiles not on disk.
                        if (download && _capBytes != long.MaxValue &&
                            System.Threading.Interlocked.Read(ref bytesSoFar) + HeadMargin > _capBytes &&
                            !_api.IsGlbCached(uri, t.StableKey))
                        {
                            long est = _api.HeadContentLength(uri);
                            if (est > 0 && System.Threading.Interlocked.Read(ref bytesSoFar) + est > _capBytes)
                            {
                                System.Threading.Interlocked.Exchange(ref capHit, 1);
                                System.Threading.Interlocked.Increment(ref skipped);
                                return;
                            }
                        }

                        var f = _api.EnsureGlb(uri, t.StableKey, download, out long bytes, out bool fromCache, out TileCacheMetadata meta);
                        long after = System.Threading.Interlocked.Add(ref bytesSoFar, bytes);
                        if (after > _capBytes)
                        {
                            // Over the cap: drop this tile (delete it if just downloaded so a larger cap can fetch it later)
                            System.Threading.Interlocked.Add(ref bytesSoFar, -bytes);
                            System.Threading.Interlocked.Exchange(ref capHit, 1);
                            System.Threading.Interlocked.Increment(ref skipped);
                            try { if (!fromCache && System.IO.File.Exists(f)) System.IO.File.Delete(f); } catch { }
                            return;
                        }
                        slots[i] = new TileDownloadResult
                        {
                            FilePath = f, Bytes = bytes, CacheMetadata = meta, FromCache = fromCache,
                            ContentUri = uri, StableKey = t.StableKey
                        };
                        System.Threading.Interlocked.Increment(ref done);
                    }
                    catch (Exception ex)
                    {
                        System.Threading.Interlocked.Increment(ref failedCount);
                        if (System.Threading.Interlocked.CompareExchange(ref firstError, ex, null) == null) firstErrorUri = uri;
                    }
                });
            });

            // Report progress from this (calling) thread while the downloads run.
            while (!work.Wait(200))
            {
                try { progress?.Invoke(System.Threading.Volatile.Read(ref done), totalPlan, System.Threading.Interlocked.Read(ref bytesSoFar), string.Empty); } catch { }
            }
            work.Wait();

            var results = slots.Where(r => r != null).ToList();
            totalBytes = System.Threading.Interlocked.Read(ref bytesSoFar);
            skippedForCap = skipped;
            try { progress?.Invoke(results.Count, totalPlan, totalBytes, results.Count > 0 ? results[results.Count - 1].FilePath : string.Empty); } catch { }

            // If nothing obtained AND we did not skip for cap -> real failure; else allow empty (cap too small / partial allowed)
            if (results.Count == 0 && skippedForCap == 0)
            {
                if (firstError != null)
                {
                    throw new Exception(
                        "Failed to obtain any tile content (" + plan.Count + " planned). " +
                        "This often indicates malformed content URIs, missing required session token, or API access issues. " +
                        "Sample URI: '" + (firstErrorUri ?? "<null>") + "'. Error: " + firstError.Message
                    );
                }
                throw new Exception("No tiles available: plan was empty or all tiles were invalid.");
            }
            return results;
        }
    }
}
