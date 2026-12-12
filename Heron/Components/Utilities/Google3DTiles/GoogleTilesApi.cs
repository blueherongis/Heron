using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace Heron.Utilities.Google3DTiles
{
    public class GoogleTilesApi
    {
        private readonly string _apiKey;
        private readonly string _cacheFolder;
        private static readonly HttpClient _http = new HttpClient();
        private string _session; // captured from first root/child link

        public GoogleTilesApi(string apiKey, string cacheFolder)
        {
            _apiKey = apiKey ?? throw new ArgumentNullException(nameof(apiKey));
            _cacheFolder = cacheFolder ?? throw new ArgumentNullException(nameof(cacheFolder));
        }

        // ------------------------------------------------------------------
        // Process-wide root tileset cache.
        // Every request to root.json is a billable event. The root response
        // carries a session token (in its child URIs) that stays valid for
        // ~3 hours, so we keep one root response per API key and reuse it
        // across solves and components for up to RootCacheLifetime.
        // ------------------------------------------------------------------
        private sealed class RootCacheEntry
        {
            public string Json;
            public string Session;
            public DateTime FetchedUtc;
        }

        private static readonly TimeSpan RootCacheLifetime = TimeSpan.FromHours(2.5);
        private static readonly Dictionary<string, RootCacheEntry> _rootCache = new Dictionary<string, RootCacheEntry>(StringComparer.Ordinal);
        private static readonly object _rootCacheLock = new object();
        private static int _rootNetworkFetchCount;

        /// <summary>
        /// Number of real network requests made to root.json in this process (Rhino session).
        /// </summary>
        public static int RootNetworkFetchCount => System.Threading.Volatile.Read(ref _rootNetworkFetchCount);

        /// <summary>
        /// Clears the cached root tileset for every API key. The next GetRootTileset() call fetches from the network.
        /// </summary>
        public static void InvalidateRootCache()
        {
            lock (_rootCacheLock) { _rootCache.Clear(); }
        }

        /// <summary>
        /// Clears the cached root tileset for one API key.
        /// </summary>
        public static void InvalidateRootCache(string apiKey)
        {
            if (string.IsNullOrEmpty(apiKey)) return;
            lock (_rootCacheLock) { _rootCache.Remove(apiKey); }
        }

        /// <summary>
        /// Returns the root tileset JSON for an API key, from the process-wide cache when it is
        /// younger than RootCacheLifetime, otherwise from the network (billable).
        /// The lock is held across the fetch so concurrent callers never trigger duplicate root requests.
        /// </summary>
        public static string GetRootTilesetJson(string apiKey, out string session, out bool fromCache)
        {
            if (string.IsNullOrEmpty(apiKey)) throw new ArgumentNullException(nameof(apiKey));

            lock (_rootCacheLock)
            {
                if (_rootCache.TryGetValue(apiKey, out var entry) &&
                    DateTime.UtcNow - entry.FetchedUtc < RootCacheLifetime)
                {
                    session = entry.Session;
                    fromCache = true;
                    return entry.Json;
                }

                var rootUrl = $"https://tile.googleapis.com/v1/3dtiles/root.json?key={apiKey}";
                string json;
                using (var resp = _http.GetAsync(rootUrl).GetAwaiter().GetResult())
                {
                    // Count every request that reached Google, successful or not.
                    System.Threading.Interlocked.Increment(ref _rootNetworkFetchCount);
                    if (!resp.IsSuccessStatusCode)
                        throw new Exception($"HTTP {(int)resp.StatusCode} when fetching root tileset.");
                    json = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                }

                session = ExtractSessionFromJson(json);
                _rootCache[apiKey] = new RootCacheEntry { Json = json, Session = session, FetchedUtc = DateTime.UtcNow };
                fromCache = false;
                return json;
            }
        }

        /// <summary>
        /// True if the last GetRootTileset() call on this instance was served from the in-memory cache (no billable request).
        /// </summary>
        public bool LastRootFromCache { get; private set; }

        public Tileset GetRootTileset()
        {
            var json = GetRootTilesetJson(_apiKey, out var session, out var fromCache);
            LastRootFromCache = fromCache;

            Tileset ts;
            try
            {
                ts = JsonConvert.DeserializeObject<Tileset>(json);
            }
            catch
            {
                InvalidateRootCache(_apiKey);
                throw;
            }
            if (ts == null)
            {
                InvalidateRootCache(_apiKey);
                throw new Exception("Failed to parse root tileset.");
            }

            // Seed the session so BuildUrl appends it to child requests that lack one.
            if (!string.IsNullOrEmpty(session)) _session = session;
            return ts;
        }

        public Tileset GetChildTileset(string relativeJsonUri)
        {
            // child.content.uri can be relative ('/v1/3dtiles/...json') — BuildUrl handles host + key + session
            var url = BuildUrl(relativeJsonUri);
            var json = GetString(url);
            var ts = JsonConvert.DeserializeObject<Tileset>(json) ?? throw new Exception("Failed to parse child tileset.");
            TryCaptureSessionFromUri(relativeJsonUri);
            return ts;
        }

        public string EnsureGlb(string relativeGlbUri, bool download, out long bytes, out bool fromCache, out TileCacheMetadata cacheMetadata)
        {
            // IMPORTANT: Only GLB content should reach here; TilesetWalker avoids queuing .json
            var url = BuildUrl(relativeGlbUri);
            var hashName = Sha1(url) + ".glb"; // cache key based on full request (includes key/session)
            var local = Path.Combine(_cacheFolder, hashName);
            fromCache = File.Exists(local);
            bytes = 0;
            cacheMetadata = null;

            if (!download && fromCache)
            {
                bytes = new FileInfo(local).Length;
                return local;
            }
            if (!download && !fromCache) throw new Exception("Tile not in cache and Download=false.");

            if (fromCache)
            {
                bytes = new FileInfo(local).Length;
                return local;
            }

            // Fetch tile content and validate it is a GLB
            using (var resp = _http.GetAsync(url).GetAwaiter().GetResult())
            {
                if (!resp.IsSuccessStatusCode)
                {
                    InvalidateRootIfSessionRejected(resp.StatusCode);
                    throw new Exception($"HTTP {(int)resp.StatusCode} when fetching tile content.");
                }

                var data = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();

                // Validate GLB magic: 'glTF' (0x67 0x6C 0x54 0x46)
                bool looksGlb = data != null && data.Length >= 4 &&
                                data[0] == 0x67 && data[1] == 0x6C && data[2] == 0x54 && data[3] == 0x46;

                if (!looksGlb)
                {
                    // Helpful error to catch JSON replies or redirects without session
                    if (data != null && data.Length > 0 && (data[0] == (byte)'{' || data[0] == (byte)'['))
                    {
                        throw new Exception($"Expected GLB but received JSON for URI '{relativeGlbUri}'. " +
                                            $"This usually means the content URI points to a tileset (.json) " +
                                            $"or the request missed a required session parameter.");
                    }
                    throw new Exception($"Downloaded content is not a GLB (bad magic) for URI '{relativeGlbUri}'.");
                }

                File.WriteAllBytes(local, data);
                bytes = data.LongLength;

                // Extract and return cache metadata for manifest storage
                cacheMetadata = ExtractCacheMetadata(resp);
            }

            // Capture session token from the original relative URI if present
            TryCaptureSessionFromUri(relativeGlbUri);
            return local;
        }

        public long HeadContentLength(string relativeGlbUri)
        {
            try
            {
                var url = BuildUrl(relativeGlbUri);
                using (var req = new HttpRequestMessage(HttpMethod.Head, url))
                using (var resp = _http.SendAsync(req).GetAwaiter().GetResult())
                {
                    if (!resp.IsSuccessStatusCode) return -1;
                    if (resp.Content.Headers.ContentLength.HasValue)
                        return resp.Content.Headers.ContentLength.Value;
                }
            }
            catch { /* ignore */ }
            return -1;
        }

        private TileCacheMetadata ExtractCacheMetadata(HttpResponseMessage response)
        {
            try
            {
                var meta = new TileCacheMetadata
                {
                    DownloadedUtc = DateTime.UtcNow,
                    CacheControl = response.Headers.CacheControl?.ToString(),
                    Expires = response.Content.Headers.Expires,
                    LastModified = response.Content.Headers.LastModified,
                    ETag = response.Headers.ETag?.Tag
                };

                // Parse Cache-Control for max-age
                if (response.Headers.CacheControl != null)
                {
                    meta.MaxAgeSeconds = response.Headers.CacheControl.MaxAge?.TotalSeconds;
                    meta.MustRevalidate = response.Headers.CacheControl.MustRevalidate;
                    meta.NoCache = response.Headers.CacheControl.NoCache;
                }

                return meta;
            }
            catch
            {
                // Non-critical - return null if extraction fails
                return null;
            }
        }

        /// <summary>
        /// Checks if a tile has expired based on its cache metadata.
        /// Public static method for use by components validating manifest data.
        /// </summary>
        public static bool IsTileExpired(TileCacheMetadata meta)
        {
            if (meta == null)
            {
                // No metadata = assume valid (legacy tiles or download mode)
                return false;
            }

            try
            {
                var now = DateTime.UtcNow;

                // Check no-cache directive (tile must be revalidated)
                if (meta.NoCache)
                {
                    return true; // Treat as expired to force revalidation
                }

                // Check explicit Expires header
                if (meta.Expires.HasValue && meta.Expires.Value.UtcDateTime < now)
                {
                    return true;
                }

                // Check max-age from Cache-Control
                if (meta.MaxAgeSeconds.HasValue && meta.DownloadedUtc != default(DateTime))
                {
                    var expirationTime = meta.DownloadedUtc.AddSeconds(meta.MaxAgeSeconds.Value);
                    if (expirationTime < now)
                    {
                        return true;
                    }
                }

                return false;
            }
            catch
            {
                // If we can't parse metadata, assume valid
                return false;
            }
        }

        private int _rootInvalidated; // 0/1: invalidate at most once per instance (one solve)

        /// <summary>
        /// A 400/401/403 on a child tileset or GLB usually means the cached session expired or was rejected.
        /// Drop the cached root once so the next solve fetches a fresh one. No retry here.
        /// </summary>
        private void InvalidateRootIfSessionRejected(System.Net.HttpStatusCode status)
        {
            int code = (int)status;
            if (code != 400 && code != 401 && code != 403) return;
            if (System.Threading.Interlocked.Exchange(ref _rootInvalidated, 1) != 0) return;
            InvalidateRootCache(_apiKey);
        }

        /// <summary>
        /// Finds the first "session=" value in the raw root JSON (it appears in child content URIs).
        /// </summary>
        private static string ExtractSessionFromJson(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            var idx = json.IndexOf("session=", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;
            int start = idx + "session=".Length;
            int end = start;
            while (end < json.Length)
            {
                char c = json[end];
                if (c == '&' || c == '"' || c == '\'' || c == '\\' || c == '#' || char.IsWhiteSpace(c)) break;
                end++;
            }
            if (end <= start) return null;
            try { return Uri.UnescapeDataString(json.Substring(start, end - start)); }
            catch { return json.Substring(start, end - start); }
        }

        private string BuildUrl(string relative)
        {
            // relative like: /v1/3dtiles/....glb?session=abc... or .../tileset.json?session=...
            string url = relative;
            if (relative.StartsWith("/")) url = "https://tile.googleapis.com" + relative;

            var delimiter = url.Contains("?") ? "&" : "?";
            url = $"{url}{delimiter}key={_apiKey}";

            // If we have a cached session but it's not on the URL, append it
            if (!string.IsNullOrEmpty(_session) && url.IndexOf("session=", StringComparison.OrdinalIgnoreCase) < 0)
                url += $"&session={_session}";

            return url;
        }

        private string GetString(string url)
        {
            string s;
            using (var resp = _http.GetAsync(url).GetAwaiter().GetResult())
            {
                if (!resp.IsSuccessStatusCode)
                {
                    InvalidateRootIfSessionRejected(resp.StatusCode);
                    throw new Exception($"HTTP {(int)resp.StatusCode} when fetching tileset.");
                }
                s = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            }
            // Session can be present in returned URLs we later follow; also parse here for safety
            TryCaptureSessionFromUri(url);
            return s;
        }

        private void TryCaptureSessionFromUri(string uri)
        {
            if (string.IsNullOrEmpty(uri)) return;

            // Ensure we have a query to parse
            string query = null;
            try
            {
                var u = uri.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? new Uri(uri)
                    : new Uri("https://dummy.local" + (uri.StartsWith("/") ? uri : "/" + uri));
                query = u.Query; // includes leading '?'
            }
            catch
            {
                // Fallback: try to locate query manually
                var qIndex = uri.IndexOf('?');
                if (qIndex >= 0) query = uri.Substring(qIndex);
            }

            if (string.IsNullOrEmpty(query)) return;

            var ses = GetQueryParam(query, "session");
            if (!string.IsNullOrEmpty(ses)) _session = ses;
        }

        // Minimal querystring parser (avoids System.Web dependency)
        private static string GetQueryParam(string queryWithQuestion, string key)
        {
            if (string.IsNullOrEmpty(queryWithQuestion) || string.IsNullOrEmpty(key)) return null;
            var q = queryWithQuestion[0] == '?' ? queryWithQuestion.Substring(1) : queryWithQuestion;
            var parts = q.Split('&');
            for (int i = 0; i < parts.Length; i++)
            {
                if (string.IsNullOrEmpty(parts[i])) continue;
                var kv = parts[i].Split(new[] { '=' }, 2);
                var k = Uri.UnescapeDataString(kv[0] ?? "");
                if (!k.Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
                var v = kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : "";
                return v;
            }
            return null;
        }

        private static string Sha1(string s)
        {
            using (var sha = System.Security.Cryptography.SHA1.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(s));
                var sb = new StringBuilder();
                foreach (var b in bytes) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }
    }

    /// <summary>
    /// Metadata stored for each cached tile for cache control.
    /// Stored directly in the manifest JSON under each tile entry.
    /// </summary>
    public class TileCacheMetadata
    {
        public DateTime DownloadedUtc { get; set; }
        public string CacheControl { get; set; }
        public DateTimeOffset? Expires { get; set; }
        public DateTimeOffset? LastModified { get; set; }
        public string ETag { get; set; }
        public double? MaxAgeSeconds { get; set; }
        public bool MustRevalidate { get; set; }
        public bool NoCache { get; set; }
    }

    /// <summary>
    /// Custom exception thrown when cached tiles have expired.
    /// </summary>
    public class CacheExpiredException : Exception
    {
        public CacheExpiredException(string message) : base(message) { }
    }
}
