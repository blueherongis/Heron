// Cesium ion terrain (Cesium World Terrain, asset 1, or your own terrain uploads): which tiles to get, downloading
// and caching them, and turning them into meshes in model coordinates. Used by Cesium Topography AOI and POI.
//
// How ion terrain is organized:
//   - The world is split into longitude/latitude rectangles. Level 0 has two tiles (west and east halves), and each
//     level splits every tile into four, so level z has 2^(z+1) x 2^z tiles. Tile y counts from the south ("TMS").
//   - layer.json, next to the tiles, gives the address pattern ("{z}/{x}/{y}.terrain?v={version}") and which tiles
//     exist for the first levels. Deeper tiles exist only where there is detailed data; asking for one that doesn't
//     returns "not found", and then its parent is used instead.
//   - Each tile is a quantized mesh (see QuantizedMesh.cs) with heights above the WGS84 ellipsoid. They are turned
//     into the same model coordinates as the 3D Tiles components (EGM2008 sea level, Heron SRS, EarthAnchorPoint),
//     so terrain and buildings line up.
//
// Tiles of different detail next to each other don't share edge points, which leaves thin cracks. "Skirts" hide
// them, as Cesium does: a short wall hanging down from each tile edge.

using Heron.Utilities.Google3DTiles;
using Newtonsoft.Json.Linq;
using Rhino.Geometry;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Heron
{
    /// <summary>One terrain tile: its level and position in the grid, and the rectangle it covers.</summary>
    public readonly struct TerrainTile : IEquatable<TerrainTile>
    {
        public readonly int Z, X, Y;
        public TerrainTile(int z, int x, int y) { Z = z; X = x; Y = y; }

        // Size of a tile in degrees at this level: 180 at level 0, halving at each level.
        public double Size => 180.0 / (1 << Z);
        public double West => -180.0 + X * Size;
        public double East => West + Size;
        public double South => -90.0 + Y * Size;
        public double North => South + Size;

        public TerrainTile Parent => new TerrainTile(Z - 1, X / 2, Y / 2);
        public IEnumerable<TerrainTile> Children()
        {
            for (int dy = 0; dy < 2; dy++)
                for (int dx = 0; dx < 2; dx++)
                    yield return new TerrainTile(Z + 1, X * 2 + dx, Y * 2 + dy);
        }
        /// <summary>True if this tile lies inside another (lower level) tile.</summary>
        public bool IsInside(TerrainTile other) => other.Z < Z && (X >> (Z - other.Z)) == other.X && (Y >> (Z - other.Z)) == other.Y;

        /// <summary>
        /// How far (in meters) this tile's shape may be from the real ground, Cesium's estimate: about 77 km at level 0,
        /// halving at each level (1.2 m at level 16).
        /// </summary>
        public double GeometricError => 6378137.0 * 2 * Math.PI * 0.25 / (65 * 2) / (1 << Z);

        public override string ToString() => Z + "/" + X + "/" + Y;
        public bool Equals(TerrainTile o) => Z == o.Z && X == o.X && Y == o.Y;
        public override bool Equals(object obj) => obj is TerrainTile t && Equals(t);
        public override int GetHashCode() => (Z * 397 ^ X) * 397 ^ Y;
    }

    /// <summary>What to load: set on the UI thread by the component, then run in the background.</summary>
    public sealed class TerrainRequest
    {
        public string Token;
        public long AssetId = 1;
        public string CacheFolder;
        public double West, South, East, North; // boundary in degrees
        public int MaxLevel = 16;
        public bool Skirts = true;
        // POI mode only: points as longitude/latitude (degrees) and height, with Max Screen Space Error and K.
        public List<(double Lon, double Lat, double H)> Pois;
        public double MaxSse = 16, K = 600;
        public TileOrienter Orienter; // made on the UI thread, used on the background thread
    }

    /// <summary>What a terrain job gives back.</summary>
    public sealed class TerrainResult
    {
        public List<Mesh> Meshes = new List<Mesh>();
        public List<string> Tiles = new List<string>();
        public List<string> Info = new List<string>();
        public string Attribution = "";
        public string Error;
        public string Name;          // the asset's name, shown under the component when done
    }

    public static class CesiumTerrain
    {
        // layer.json per asset, kept for the Rhino session (it only changes when Cesium publishes a new version).
        private static readonly ConcurrentDictionary<long, JObject> _layers = new ConcurrentDictionary<long, JObject>();
        private const int MaxTiles = 4000;

        /// <summary>Runs a whole job: picks the tiles, downloads what isn't cached, and builds the meshes.</summary>
        public static TerrainResult Run(TerrainRequest req, Action<string> progress, CancellationToken ct)
        {
            var res = new TerrainResult();
            var sw = System.Diagnostics.Stopwatch.StartNew();

            var ep = CesiumIon.Endpoint(req.Token, req.AssetId, out bool epFromMemory);
            if (ep.Type != "TERRAIN")
                throw new Exception($"Cesium ion asset {req.AssetId} is {ep.Type}, not terrain.");
            if (string.IsNullOrEmpty(ep.Url))
                throw new Exception($"Cesium ion asset {req.AssetId} is terrain kept by another company ({ep.ExternalType}), which isn't supported.");
            res.Info.Add("Cesium ion asset " + req.AssetId + (epFromMemory ? " (endpoint reused from memory)" : " (endpoint fetched from Cesium ion)"));

            // The address pattern and which tiles exist.
            var layer = Layer(req, ep);
            string template = (string)layer["tiles"]?[0] ?? "{z}/{x}/{y}.terrain?v={version}";
            string version = (string)layer["version"] ?? "1";
            int maxZoom = (int?)layer["maxzoom"] ?? 20;
            var available = layer["available"] as JArray;
            if ((string)layer["projection"] is string proj && proj != "EPSG:4326")
                throw new Exception("This terrain uses " + proj + " tiles; only EPSG:4326 (longitude/latitude) terrain is supported.");

            // 1. Which tiles.
            int maxLevel = Math.Max(0, Math.Min(req.MaxLevel, maxZoom));
            var tiles = req.Pois != null && req.Pois.Count > 0
                ? SelectPoi(req, maxLevel, available)
                : SelectAoi(req, maxLevel, available);
            if (tiles.Count > MaxTiles)
                throw new Exception($"{tiles.Count} tiles needed, more than {MaxTiles}. Use a smaller boundary or a lower level.");

            // 2. Download the ones not cached yet. A tile that doesn't exist is replaced by its parent, and the parent
            // then covers its siblings too.
            string folder = Path.Combine(req.CacheFolder, "ion" + req.AssetId, "v" + Safe(version));
            var data = new ConcurrentDictionary<TerrainTile, byte[]>();
            int downloaded = 0, fromDisk = 0, missingCount = 0;
            var todo = tiles.ToList();
            while (todo.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var missing = new ConcurrentBag<TerrainTile>();
                int done = 0;
                Parallel.ForEach(todo, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, t =>
                {
                    string path = Path.Combine(folder, t.Z.ToString(), t.X.ToString(), t.Y + ".terrain");
                    byte[] bytes = null;
                    if (File.Exists(path)) { try { bytes = File.ReadAllBytes(path); Interlocked.Increment(ref fromDisk); } catch { } }
                    if (bytes == null)
                    {
                        string url = Combine(ep.Url, template.Replace("{z}", t.Z.ToString()).Replace("{x}", t.X.ToString())
                                                             .Replace("{y}", t.Y.ToString()).Replace("{version}", version));
                        bytes = Download(req, url);
                        if (bytes == null) { missing.Add(t); return; }
                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        File.WriteAllBytes(path, bytes);
                        Interlocked.Increment(ref downloaded);
                    }
                    data[t] = bytes;
                    int d = Interlocked.Increment(ref done);
                    if (d % 10 == 0) progress?.Invoke($"Tiles {data.Count} of {tiles.Count}");
                });
                missingCount += missing.Count;
                todo.Clear();
                foreach (var m in missing.Distinct())
                {
                    tiles.Remove(m);
                    if (m.Z == 0) continue;
                    var p = m.Parent;
                    // Drop the parent's other descendants: the parent covers them.
                    foreach (var t in tiles.Where(t => t.IsInside(p)).ToList()) { tiles.Remove(t); data.TryRemove(t, out _); }
                    if (!tiles.Contains(p) && !tiles.Any(t => p.IsInside(t))) { tiles.Add(p); todo.Add(p); }
                }
            }

            // 3. Meshes, in model coordinates.
            progress?.Invoke("Building meshes");
            foreach (var t in tiles.OrderBy(t => t.Z).ThenBy(t => t.Y).ThenBy(t => t.X))
            {
                ct.ThrowIfCancellationRequested();
                if (!data.TryGetValue(t, out var bytes)) continue;
                QuantizedMesh q;
                try { q = QuantizedMesh.Parse(bytes); }
                catch (Exception ex) { res.Info.Add("Could not read tile " + t + ": " + ex.Message); continue; }
                var mesh = BuildMesh(t, q, req.Skirts, req.Orienter);
                if (mesh != null) { res.Meshes.Add(mesh); res.Tiles.Add(t.ToString()); }
            }

            var levels = tiles.GroupBy(t => t.Z).OrderBy(g => g.Key).Select(g => "level " + g.Key + ": " + g.Count());
            res.Info.Add($"Tiles: {tiles.Count} ({string.Join(", ", levels)})");
            res.Info.Add($"From disk cache: {fromDisk}, downloaded from Cesium ion: {downloaded}" +
                         (missingCount > 0 ? $", not available ({missingCount}, parent used instead)" : ""));
            res.Info.Add($"Completed in {sw.Elapsed.TotalSeconds:0.0} s");
            res.Attribution = ep.AttributionText;
            res.Info.AddRange(CesiumIon.LogoNotes(ep));
            return res;
        }

        /// <summary>layer.json: from memory, else from the cache folder, else from ion.</summary>
        private static JObject Layer(TerrainRequest req, IonEndpoint ep)
        {
            if (_layers.TryGetValue(req.AssetId, out var cached)) return cached;
            string path = Path.Combine(req.CacheFolder, "ion" + req.AssetId, "layer.json");
            JObject layer = null;
            try { if (File.Exists(path) && File.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddDays(-30)) layer = JObject.Parse(File.ReadAllText(path)); } catch { }
            if (layer == null)
            {
                var bytes = Download(req, Combine(ep.Url, "layer.json")) ?? throw new Exception("Cesium ion asset " + req.AssetId + " has no layer.json.");
                var text = System.Text.Encoding.UTF8.GetString(bytes);
                layer = JObject.Parse(text);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, text);
            }
            _layers[req.AssetId] = layer;
            return layer;
        }

        /// <summary>
        /// A file from the asset, with its access token; null if it doesn't exist (404). If ion has turned the token
        /// down (it lasts an hour), gets a new one and tries once more.
        /// </summary>
        private static byte[] Download(TerrainRequest req, string url)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var ep = CesiumIon.Endpoint(req.Token, req.AssetId, out _);
                using (var resp = CesiumIon.Send(HttpMethod.Get, url, ep.AccessToken))
                {
                    int code = (int)resp.StatusCode;
                    if (code == 404 || code == 204) return null;
                    if (code == 401 && attempt == 0) { CesiumIon.Forget(req.Token, req.AssetId); continue; }
                    if (!resp.IsSuccessStatusCode) throw new Exception($"HTTP {code} from Cesium ion for {url}");
                    return B3dm.Unzip(resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult());
                }
            }
            return null;
        }

        // ---- Picking tiles ----

        /// <summary>
        /// Availability from layer.json: "available" lists, per level, rectangles of tiles that exist. True or false for
        /// the levels it lists; null (unknown, so try it) for deeper ones.
        /// </summary>
        private static bool? IsAvailable(JArray available, TerrainTile t)
        {
            if (available == null || t.Z >= available.Count) return null;
            foreach (var r in available[t.Z])
                if (t.X >= (int)r["startX"] && t.X <= (int)r["endX"] && t.Y >= (int)r["startY"] && t.Y <= (int)r["endY"]) return true;
            return false;
        }

        private static bool Touches(TerrainRequest req, TerrainTile t) =>
            t.East >= req.West && t.West <= req.East && t.North >= req.South && t.South <= req.North;

        /// <summary>AOI: all tiles at one level that touch the boundary (or their nearest existing parent).</summary>
        private static List<TerrainTile> SelectAoi(TerrainRequest req, int level, JArray available)
        {
            double size = 180.0 / (1 << level);
            int x0 = (int)Math.Floor((req.West + 180) / size), x1 = (int)Math.Floor((req.East + 180) / size);
            int y0 = (int)Math.Floor((req.South + 90) / size), y1 = (int)Math.Floor((req.North + 90) / size);
            long count = (long)(x1 - x0 + 1) * (y1 - y0 + 1);
            if (count > MaxTiles) throw new Exception($"{count} tiles at level {level}, more than {MaxTiles}. Use a smaller boundary or a lower level.");
            var set = new HashSet<TerrainTile>();
            for (int y = Math.Max(0, y0); y <= Math.Min((1 << level) - 1, y1); y++)
                for (int x = Math.Max(0, x0); x <= Math.Min((2 << level) - 1, x1); x++)
                {
                    var t = new TerrainTile(level, x, y);
                    while (t.Z > 0 && IsAvailable(available, t) == false) t = t.Parent; // not there: use the parent
                    set.Add(t);
                }
            // A parent used for one tile covers its neighbors too: drop those.
            return set.Where(t => !set.Any(o => t.IsInside(o))).ToList();
        }

        /// <summary>
        /// POI: start with the two level 0 tiles and split a tile into its four children while it is too coarse for
        /// its distance to the nearest point (the same test as Google 3D Tiles POI: K x error / distance above Max
        /// Screen Space Error), up to the level limit.
        /// </summary>
        private static List<TerrainTile> SelectPoi(TerrainRequest req, int maxLevel, JArray available)
        {
            var result = new List<TerrainTile>();
            var stack = new Stack<TerrainTile>(new[] { new TerrainTile(0, 0, 0), new TerrainTile(0, 1, 0) });
            var poisEcef = req.Pois.Select(p => WgsToEcef(p.Lon, p.Lat, p.H)).ToList();
            while (stack.Count > 0)
            {
                var t = stack.Pop();
                if (!Touches(req, t)) continue;
                bool split = false;
                if (t.Z < maxLevel)
                {
                    double sse = req.K * t.GeometricError / Math.Max(PoiDistance(req, poisEcef, t), 1.0);
                    // Split only if all four children exist (or might: deeper levels are found out by asking).
                    split = sse > req.MaxSse && t.Children().All(c => IsAvailable(available, c) != false);
                }
                if (split) foreach (var c in t.Children()) stack.Push(c);
                else result.Add(t);
                if (result.Count > MaxTiles) break;
            }
            return result;
        }

        /// <summary>Distance in meters from the nearest point to the closest spot of a tile's rectangle (at the point's height).</summary>
        private static double PoiDistance(TerrainRequest req, List<Point3d> poisEcef, TerrainTile t)
        {
            double best = double.MaxValue;
            for (int i = 0; i < req.Pois.Count; i++)
            {
                var p = req.Pois[i];
                double lon = Math.Min(Math.Max(p.Lon, t.West), t.East);
                double lat = Math.Min(Math.Max(p.Lat, t.South), t.North);
                best = Math.Min(best, poisEcef[i].DistanceTo(WgsToEcef(lon, lat, p.H)));
            }
            return best;
        }

        // ---- Meshes ----

        /// <summary>
        /// A tile's mesh in model coordinates, with texture coordinates running 0 to 1 across the tile (for imagery),
        /// and optional skirts.
        /// </summary>
        private static Mesh BuildMesh(TerrainTile t, QuantizedMesh q, bool skirts, TileOrienter orienter)
        {
            int n = q.VertexCount;
            if (n == 0 || q.Triangles.Length == 0) return null;

            // Skirt points: a copy of each edge point, lowered by the skirt depth (5 x the tile's error, as Cesium does).
            var edges = skirts ? new[] { q.West, q.South, q.East, q.North } : new int[0][];
            int skirtCount = edges.Sum(e => e.Length);
            double depth = t.GeometricError * 5;

            var x = new double[n + skirtCount]; var y = new double[n + skirtCount]; var z = new double[n + skirtCount];
            var uv = new Point2f[n + skirtCount];
            for (int i = 0; i < n; i++)
            {
                var e = WgsToEcef(t.West + q.U[i] * t.Size, t.South + q.V[i] * t.Size, q.H[i]);
                x[i] = e.X; y[i] = e.Y; z[i] = e.Z;
                uv[i] = new Point2f(q.U[i], q.V[i]);
            }
            int k = n;
            var skirtOf = new List<int[]>(); // per edge, the skirt point number for each edge point
            foreach (var edge in edges)
            {
                var s = new int[edge.Length];
                for (int j = 0; j < edge.Length; j++)
                {
                    int i = edge[j];
                    var e = WgsToEcef(t.West + q.U[i] * t.Size, t.South + q.V[i] * t.Size, q.H[i] - depth);
                    x[k] = e.X; y[k] = e.Y; z[k] = e.Z; uv[k] = uv[i];
                    s[j] = k++;
                }
                skirtOf.Add(s);
            }

            var pts = orienter.EcefToModel(x, y, z);
            var mesh = new Mesh();
            mesh.Vertices.AddVertices(pts);
            mesh.TextureCoordinates.AddRange(uv);
            for (int i = 0; i + 2 < q.Triangles.Length; i += 3)
                mesh.Faces.AddFace(q.Triangles[i], q.Triangles[i + 1], q.Triangles[i + 2]);

            // Skirt walls: along each edge, in order, a quad between two neighboring edge points and the points below them.
            for (int e = 0; e < edges.Length; e++)
            {
                var edge = edges[e];
                bool alongV = e == 0 || e == 2; // west and east edges run south-north; south and north run west-east
                var order = Enumerable.Range(0, edge.Length).OrderBy(j => alongV ? q.V[edge[j]] : q.U[edge[j]]).ToArray();
                for (int j = 0; j + 1 < order.Length; j++)
                {
                    int a = order[j], b = order[j + 1];
                    mesh.Faces.AddFace(edge[a], edge[b], skirtOf[e][b], skirtOf[e][a]);
                }
            }

            mesh.Faces.CullDegenerateFaces();
            mesh.Normals.ComputeNormals();
            mesh.Compact();
            return mesh;
        }

        /// <summary>Longitude/latitude (degrees) and height above the WGS84 ellipsoid to Earth-centered (ECEF) meters.</summary>
        private static Point3d WgsToEcef(double lonDeg, double latDeg, double h)
        {
            const double a = 6378137.0, e2 = 6.69437999014e-3; // WGS84 radius at the equator, and its eccentricity squared
            double lon = lonDeg * Math.PI / 180, lat = latDeg * Math.PI / 180;
            double sinLat = Math.Sin(lat), cosLat = Math.Cos(lat);
            double nr = a / Math.Sqrt(1 - e2 * sinLat * sinLat); // radius of curvature at this latitude
            return new Point3d((nr + h) * cosLat * Math.Cos(lon), (nr + h) * cosLat * Math.Sin(lon), (nr * (1 - e2) + h) * sinLat);
        }

        private static string Combine(string baseUrl, string relative) => new Uri(new Uri(baseUrl), relative).AbsoluteUri;
        private static string Safe(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c == '.' || c == '-' ? c : '_'));
    }
}
