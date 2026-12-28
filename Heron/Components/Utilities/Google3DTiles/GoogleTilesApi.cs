// Google 3D Tiles, step 2: all communication with Google, plus the disk cache.
// (See TilesetModels.cs for how the files fit together.)
//
// Three kinds of files are requested:
//   - root.json       the top of the tile tree. Each request is billed, so it is kept in memory and shared.
//   - child tilesets  more JSON that continues the tree (used by TilesetWalker).
//   - GLB files       the actual meshes with textures (used by TileDownloader and the async components).
//
// Session token: Google puts a temporary code ("session") in the links inside root.json. It has to be sent
// along with every later request and stops working after about 3 hours.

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
    /// <summary>
    /// Fetches tilesets and tiles from Google, using cached copies when they are still allowed to be used.
    /// The components create a new one for each solve or job; the root cache below is static, so it is shared by all of them.
    /// Other 3D Tiles servers (Cesium ion) use a subclass that replaces the "virtual" parts: where the root comes from,
    /// how a request is sent, and what is done with a downloaded tile.
    /// </summary>
    public class GoogleTilesApi
    {
        private readonly string _apiKey;
        private readonly string _cacheFolder;
        // One HttpClient for everything: it is made to be shared between threads and re-uses connections.
        private static readonly HttpClient _http = new HttpClient();
        private string _session; // session token, taken from root.json or a child link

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

        // 2.5 hours: safely below the ~3 hours the session token lasts, so a job does not start with one about to expire.
        private static readonly TimeSpan RootCacheLifetime = TimeSpan.FromHours(2.5);
        private static readonly Dictionary<string, RootCacheEntry> _rootCache = new Dictionary<string, RootCacheEntry>(StringComparer.Ordinal);
        private static readonly object _rootCacheLock = new object();
        // Counts the billable requests, shown in the Info output.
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
                // "lock" lets one thread in at a time; others wait here and then find the cached copy.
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
                        {
                        var why = WebErrors.FromStatus((int)resp.StatusCode, resp.Content.ReadAsStringAsync().GetAwaiter().GetResult(), apiKey);
                        throw new Exception("Google's 3D Tiles couldn't be opened.  " + why.Message, why);
                    }
                    json = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                }

                session = ExtractSessionFromJson(json);
                _rootCache[apiKey] = new RootCacheEntry { Json = json, Session = session, FetchedUtc = DateTime.UtcNow };
                fromCache = false;
                return json;
            }
        }

        /// <summary>Who sends the tiles, for the Info output.</summary>
        public virtual string ServerName => "Google";

        /// <summary>Lines for the Info output about where the last GetRootTileset() came from.</summary>
        public virtual IEnumerable<string> RootInfo()
        {
            yield return LastRootFromCache
                ? "Root tileset reused from memory (no billable root request)."
                : "Root tileset fetched from Google (billable root request).";
            yield return "Root tileset network fetches this Rhino session: " + RootNetworkFetchCount;
        }

        /// <summary>
        /// True if the last GetRootTileset() call on this instance was served from the in-memory cache (no billable request).
        /// </summary>
        public bool LastRootFromCache { get; protected set; }

        /// <summary>Returns the top of the tile tree, from memory if possible (see GetRootTilesetJson).</summary>
        public virtual Tileset GetRootTileset()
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

        // Child tileset cache counters for this instance (one solve).
        // "Volatile.Read" and "Interlocked" (used in these files) are safe ways to read and change a number that several threads share.
        private int _childFromDisk;
        private int _childFromNetwork;
        /// <summary>Child tilesets served from the disk cache by this instance.</summary>
        public int ChildTilesetsFromDisk => System.Threading.Volatile.Read(ref _childFromDisk);
        /// <summary>Child tilesets fetched from Google by this instance.</summary>
        public int ChildTilesetsFromNetwork => System.Threading.Volatile.Read(ref _childFromNetwork);

        /// <summary>Sub-folder of the cache folder holding child tileset JSON.</summary>
        public const string ChildTilesetFolderName = "tilesets";

        /// <summary>Saved next to each cached child tileset: which session it came from and how long it may be used.</summary>
        private sealed class ChildTilesetMeta
        {
            public string Session { get; set; }
            public TileCacheMetadata Cache { get; set; }
        }

        /// <summary>Same as below, without a stable key.</summary>
        public Tileset GetChildTileset(string relativeJsonUri)
        {
            return GetChildTileset(relativeJsonUri, null);
        }

        /// <summary>
        /// Returns a child tileset, from the disk cache when possible.
        /// The URIs inside a child tileset carry session-specific file IDs (they change every session and,
        /// as far as we can tell, only work with the session they were issued under), so a cached copy is
        /// reused only when it was fetched under the current session and its Cache-Control / Expires
        /// metadata says it is still fresh. stableKey (TileIdentity of the referencing node) names the file;
        /// without it the URI minus key/session is used.
        /// </summary>
        public Tileset GetChildTileset(string relativeJsonUri, string stableKey)
        {
            string cachePath = null;
            try { cachePath = GetChildTilesetCachePath(relativeJsonUri, stableKey); } catch { cachePath = null; }
            if (cachePath == null) return GetChildTilesetUnlocked(relativeJsonUri, cachePath);
            // Several walkers (one per boundary) can ask for the same child tileset at the same moment. Only one
            // fetches it; the others wait here and then read the copy it saved in the disk cache.
            lock (_childLocks.GetOrAdd(cachePath, _ => new object()))
                return GetChildTilesetUnlocked(relativeJsonUri, cachePath);
        }

        /// <summary>One lock per child tileset file (see GetChildTileset).</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> _childLocks =
            new System.Collections.Concurrent.ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        private Tileset GetChildTilesetUnlocked(string relativeJsonUri, string cachePath)
        {

            // 1. Disk cache (same session + fresh only)
            if (cachePath != null && !string.IsNullOrEmpty(_session) && File.Exists(cachePath))
            {
                var meta = ReadChildMeta(cachePath);
                if (meta != null &&
                    string.Equals(meta.Session, _session, StringComparison.Ordinal) &&
                    !IsTileExpired(meta.Cache))
                {
                    try
                    {
                        var cachedTs = ParseTileset(File.ReadAllText(cachePath), relativeJsonUri);
                        if (cachedTs != null)
                        {
                            System.Threading.Interlocked.Increment(ref _childFromDisk);
                            return cachedTs;
                        }
                    }
                    catch { /* corrupt cache file: fall through to network */ }
                }
            }

            // 2. Network. child.content.uri can be relative ('/v1/3dtiles/...json') — BuildUrl handles host + key + session
            var url = BuildUrl(relativeJsonUri);
            var json = GetString(url, out var cacheMetadata);
            var ts = ParseTileset(json, relativeJsonUri) ?? throw new Exception("Failed to parse child tileset.");
            System.Threading.Interlocked.Increment(ref _childFromNetwork);
            // Remember the session token if the link carries one.
            TryCaptureSessionFromUri(relativeJsonUri);

            if (cachePath != null)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(cachePath));
                    // Save the JSON, plus a ".meta" file with its session and expiry, for next time.
                    File.WriteAllText(cachePath, json);
                    var usedSession = GetQueryParam(new Uri(url).Query, "session");
                    File.WriteAllText(cachePath + ".meta", JsonConvert.SerializeObject(new ChildTilesetMeta { Session = usedSession, Cache = cacheMetadata }));
                }
                catch { /* non-critical */ }
            }
            return ts;
        }

        /// <summary>Reads a child tileset. jsonUri is where it came from, for servers whose links are relative to it.</summary>
        protected virtual Tileset ParseTileset(string json, string jsonUri) => JsonConvert.DeserializeObject<Tileset>(json);

        /// <summary>
        /// Put in front of every cache file name, so tiles of different servers or datasets sharing a cache folder never
        /// get the same name. Empty for Google, so Google tiles keep the names they already have.
        /// </summary>
        protected virtual string CacheKeyPrefix => string.Empty;

        /// <summary>Cache path for a child tileset: {cache}/tilesets/{sha1}.json.</summary>
        public string GetChildTilesetCachePath(string jsonUri, string stableKey)
        {
            string basis = CacheKeyPrefix + (!string.IsNullOrEmpty(stableKey)
                ? "tileset|" + stableKey
                : NormalizeTileUriForCache(jsonUri));
            return Path.Combine(_cacheFolder, ChildTilesetFolderName, Sha1(basis) + ".json");
        }

        private static ChildTilesetMeta ReadChildMeta(string jsonPath)
        {
            try
            {
                var metaPath = jsonPath + ".meta";
                if (!File.Exists(metaPath)) return null;
                return JsonConvert.DeserializeObject<ChildTilesetMeta>(File.ReadAllText(metaPath));
            }
            catch { return null; }
        }

        /// <summary>Same as below, without a stable key.</summary>
        public string EnsureGlb(string relativeGlbUri, bool download, out long bytes, out bool fromCache, out TileCacheMetadata cacheMetadata)
        {
            return EnsureGlb(relativeGlbUri, null, download, out bytes, out fromCache, out cacheMetadata);
        }

        /// <summary>
        /// Returns a local GLB for the tile, downloading it if needed.
        /// stableKey (from TileIdentity) names the cache file so the same tile is found again across sessions;
        /// Google's GLB URLs are session-specific and cannot be used for that. Without a stableKey the
        /// URL (minus key/session) is used. A cached file is reused only while its saved Cache-Control /
        /// Expires metadata says it is fresh; otherwise it is downloaded again (Download=true).
        /// </summary>
        public string EnsureGlb(string relativeGlbUri, string stableKey, bool download, out long bytes, out bool fromCache, out TileCacheMetadata cacheMetadata)
        {
            // IMPORTANT: Only GLB content should reach here; TilesetWalker avoids queuing .json
            var url = BuildUrl(relativeGlbUri);
            // Files written under older naming schemes are left alone; manifests still point at them.
            var local = GetGlbCachePath(relativeGlbUri, stableKey);
            bool exists = File.Exists(local);
            bytes = 0;
            cacheMetadata = null;

            if (!download)
            {
                if (!exists) throw new Exception("Tile not in cache and Download=false.");
                // Download disabled: use whatever is on disk (expiry is reported by the manifest validation).
                fromCache = true;
                cacheMetadata = ReadGlbMeta(local);
                bytes = new FileInfo(local).Length;
                return local;
            }

            if (exists && IsCachedGlbFresh(local, stableKey, out var savedMeta))
            {
                fromCache = true;
                cacheMetadata = savedMeta;
                bytes = new FileInfo(local).Length;
                return local;
            }
            fromCache = false;

            try { bytes = DownloadGlb(relativeGlbUri, url, local, exists, out cacheMetadata); }
            catch (Exception) when (exists)
            {
                // Could not refresh an expired tile: an old tile is better than a hole. Its expiry stays as it was, so
                // the next solve tries again.
                System.Threading.Interlocked.Increment(ref _expiredTilesKept);
                fromCache = true;
                cacheMetadata = ReadGlbMeta(local);
                bytes = new FileInfo(local).Length;
            }
            return local;
        }

        private int _expiredTilesKept;
        /// <summary>Expired tiles this instance could not download again, so the old copy was used.</summary>
        public int ExpiredTilesKept => System.Threading.Volatile.Read(ref _expiredTilesKept);

        /// <summary>Downloads a tile to a file in the cache folder and returns its size. Throws if that fails.</summary>
        private long DownloadGlb(string relativeGlbUri, string url, string local, bool exists, out TileCacheMetadata cacheMetadata)
        {
            long bytes;
            // Fetch tile content and validate it is a GLB
            using (var resp = Send(HttpMethod.Get, url))
            {
                if (!resp.IsSuccessStatusCode)
                {
                    InvalidateRootIfSessionRejected(resp.StatusCode);
                    throw new Exception($"HTTP {(int)resp.StatusCode} when fetching tile content.");
                }

                var data = PrepareContent(resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult(), relativeGlbUri, local);

                // A newer version of a tile we already had: meshes in memory were made from the old one.
                // (If the content is the same, they can still be used.)
                if (exists && !SameContent(local, data)) TileMemoryCache.MarkOutdated(local);
                File.WriteAllBytes(local, data);
                bytes = data.LongLength;

                // Keep the expiry information: in a ".meta" file next to the GLB, and in the manifest (written by the component)
                cacheMetadata = ExtractCacheMetadata(resp);
                WriteGlbMeta(local, cacheMetadata);
            }

            // Capture session token from the original relative URI if present
            TryCaptureSessionFromUri(relativeGlbUri);
            return bytes;
        }

        /// <summary>
        /// Checks a downloaded tile and returns the bytes to save as the .glb file. Google sends GLB files only;
        /// other servers may send other tile formats, which a subclass turns into GLB here. Throws if it is not a tile.
        /// </summary>
        /// <param name="local">Where the GLB will be saved, for files that go with it.</param>
        protected virtual byte[] PrepareContent(byte[] data, string uri, string local)
        {
            // "Magic" = the fixed first bytes that identify a file type.
            // Validate GLB magic: 'glTF' (0x67 0x6C 0x54 0x46)
            bool looksGlb = data != null && data.Length >= 4 &&
                            data[0] == 0x67 && data[1] == 0x6C && data[2] == 0x54 && data[3] == 0x46;
            if (looksGlb) return data;

            // Helpful error to catch JSON replies or redirects without session
            if (data != null && data.Length > 0 && (data[0] == (byte)'{' || data[0] == (byte)'['))
            {
                throw new Exception($"Expected GLB but received JSON for URI '{uri}'. " +
                                    $"This usually means the content URI points to a tileset (.json) " +
                                    $"or the request missed a required session parameter.");
            }
            throw new Exception($"Downloaded content is not a GLB (bad magic) for URI '{uri}'.");
        }

        /// <summary>Sends one request and waits for the answer. Subclasses add their sign-in here.</summary>
        protected virtual HttpResponseMessage Send(HttpMethod method, string url)
        {
            using (var req = new HttpRequestMessage(method, url))
                return _http.SendAsync(req).GetAwaiter().GetResult();
        }

        /// <summary>True if the file holds exactly these bytes.</summary>
        internal static bool SameContent(string path, byte[] data)
        {
            try { return new FileInfo(path).Length == data.LongLength && File.ReadAllBytes(path).SequenceEqual(data); }
            catch { return false; }
        }

        /// <summary>
        /// Local cache path for a GLB tile URI. Based only on the tile's path and its query
        /// parameters other than key and session, so it is stable across sessions and API keys.
        /// </summary>
        public string GetGlbCachePath(string glbUri)
        {
            return GetGlbCachePath(glbUri, null);
        }

        /// <summary>
        /// Local cache path for a GLB tile. Uses the stable tile identity when given (see TileIdentity),
        /// otherwise the URI without key/session.
        /// </summary>
        public string GetGlbCachePath(string glbUri, string stableKey)
        {
            string basis = CacheKeyPrefix + (!string.IsNullOrEmpty(stableKey)
                // The SHA-1 hash turns the long identity text into a short, valid file name.
                ? "tile|" + stableKey
                : NormalizeTileUriForCache(glbUri));
            return Path.Combine(_cacheFolder, Sha1(basis) + ".glb");
        }

        /// <summary>Sidecar file holding the Cache-Control/Expires metadata for a cached GLB.</summary>
        public static string GetGlbMetaPath(string glbPath) => glbPath + ".meta";

        private static TileCacheMetadata ReadGlbMeta(string glbPath)
        {
            try
            {
                var metaPath = GetGlbMetaPath(glbPath);
                if (!File.Exists(metaPath)) return null;
                return JsonConvert.DeserializeObject<TileCacheMetadata>(File.ReadAllText(metaPath));
            }
            catch { return null; }
        }

        private static void WriteGlbMeta(string glbPath, TileCacheMetadata meta)
        {
            try
            {
                var metaPath = GetGlbMetaPath(glbPath);
                if (meta == null) { if (File.Exists(metaPath)) File.Delete(metaPath); return; }
                File.WriteAllText(metaPath, JsonConvert.SerializeObject(meta));
            }
            catch { /* non-critical */ }
        }

        /// <summary>
        /// A stable-key file is fresh only with a sidecar that says so (no sidecar = unknown age = refetch).
        /// URL-keyed files keep the old behaviour: no sidecar means reuse.
        /// </summary>
        private static bool IsCachedGlbFresh(string glbPath, string stableKey, out TileCacheMetadata meta)
        {
            meta = ReadGlbMeta(glbPath);
            if (meta == null) return string.IsNullOrEmpty(stableKey);
            return !IsTileExpired(meta);
        }

        /// <summary>True if a fresh copy of the GLB for this URI is on disk (URI-based name).</summary>
        public bool IsGlbCached(string glbUri)
        {
            return IsGlbCached(glbUri, null);
        }

        /// <summary>True if a fresh (not expired) copy of this tile is on disk.</summary>
        public bool IsGlbCached(string glbUri, string stableKey)
        {
            try
            {
                var path = GetGlbCachePath(glbUri, stableKey);
                return File.Exists(path) && IsCachedGlbFresh(path, stableKey, out _);
            }
            catch { return false; }
        }

        /// <summary>
        /// Lowercased host + path, plus query parameters except key/session, sorted.
        /// Relative URIs ('/v1/3dtiles/...') resolve against https://tile.googleapis.com.
        /// </summary>
        internal static string NormalizeTileUriForCache(string uri)
        {
            if (uri == null) uri = string.Empty;
            string abs = uri.StartsWith("/") ? "https://tile.googleapis.com" + uri : uri;

            string hostAndPath;
            string query;
            try
            {
                var u = new Uri(abs);
                hostAndPath = u.Host.ToLowerInvariant() + u.AbsolutePath;
                query = u.Query;
            }
            catch
            {
                int q = abs.IndexOf('?');
                hostAndPath = q >= 0 ? abs.Substring(0, q) : abs;
                query = q >= 0 ? abs.Substring(q) : string.Empty;
            }

            var kept = new List<KeyValuePair<string, string>>();
            if (!string.IsNullOrEmpty(query))
            {
                var qs = query[0] == '?' ? query.Substring(1) : query;
                foreach (var part in qs.Split('&'))
                {
                    if (string.IsNullOrEmpty(part)) continue;
                    var kv = part.Split(new[] { '=' }, 2);
                    string k, v;
                    try
                    {
                        k = Uri.UnescapeDataString(kv[0]);
                        v = kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : string.Empty;
                    }
                    catch
                    {
                        k = kv[0];
                        v = kv.Length > 1 ? kv[1] : string.Empty;
                    }
                    if (k.Equals("key", StringComparison.OrdinalIgnoreCase) ||
                        k.Equals("session", StringComparison.OrdinalIgnoreCase)) continue;
                    kept.Add(new KeyValuePair<string, string>(k, v));
                }
            }

            var sorted = kept.OrderBy(p => p.Key, StringComparer.Ordinal).ThenBy(p => p.Value, StringComparer.Ordinal);
            var sb = new StringBuilder(hostAndPath);
            bool first = true;
            foreach (var p in sorted)
            {
                sb.Append(first ? '?' : '&');
                first = false;
                sb.Append(Uri.EscapeDataString(p.Key)).Append('=').Append(Uri.EscapeDataString(p.Value));
            }
            return sb.ToString();
        }

        /// <summary>Asks Google for the size of a tile without downloading it (an HTTP "HEAD" request). -1 if unknown.</summary>
        public long HeadContentLength(string relativeGlbUri)
        {
            try
            {
                var url = BuildUrl(relativeGlbUri);
                using (var resp = Send(HttpMethod.Head, url))
                {
                    if (!resp.IsSuccessStatusCode) return -1;
                    if (resp.Content.Headers.ContentLength.HasValue)
                        return resp.Content.Headers.ContentLength.Value;
                }
            }
            catch { /* ignore */ }
            return -1;
        }

        /// <summary>
        /// Reads how long Google allows a file to be cached, from the response headers. Tiles currently come
        /// with "Cache-Control: max-age=14400", i.e. 4 hours.
        /// </summary>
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
        /// True if a tile on disk is older than Google allows. Uses the ".meta" file next to it, because another
        /// boundary may have refreshed the tile since this manifest was written; else what the manifest says.
        /// </summary>
        public static bool IsCachedTileExpired(string glbPath, TileCacheMetadata fromManifest)
        {
            return IsTileExpired(ReadGlbMeta(glbPath) ?? fromManifest);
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
            OnSessionRejected();
        }

        /// <summary>The server turned down a request (expired session or sign-in): forget the cached root so the next solve starts fresh.</summary>
        protected virtual void OnSessionRejected() => InvalidateRootCache(_apiKey);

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

        /// <summary>Turns a link from a tileset into a full URL with the API key and session token.</summary>
        protected virtual string BuildUrl(string relative)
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

        /// <summary>Downloads a text (JSON) file.</summary>
        private string GetString(string url, out TileCacheMetadata cacheMetadata)
        {
            string s;
            using (var resp = Send(HttpMethod.Get, url))
            {
                if (!resp.IsSuccessStatusCode)
                {
                    InvalidateRootIfSessionRejected(resp.StatusCode);
                    throw new Exception($"HTTP {(int)resp.StatusCode} when fetching tileset.");
                }
                s = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                cacheMetadata = ExtractCacheMetadata(resp);
            }
            // Session can be present in returned URLs we later follow; also parse here for safety
            TryCaptureSessionFromUri(url);
            return s;
        }

        /// <summary>Stores the session token if the link contains one.</summary>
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

        /// <summary>Short fingerprint of a text. The same text always gives the same result. Used for file names only, not security.</summary>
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
    /// When a cached file was downloaded and how long it may be used, from Google's response headers.
    /// Saved in the ".meta" file next to each cached file, and in the manifest under each tile entry.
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
    /// Meant to signal that cached tiles have expired. The components catch it, but nothing throws it at the moment.
    /// </summary>
    public class CacheExpiredException : Exception
    {
        public CacheExpiredException(string message) : base(message) { }
    }
}
