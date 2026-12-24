// Cesium ion point clouds: the points of a 3D Tiles point cloud asset within a boundary, as one point cloud in the model.
// Used by the Cesium Point Cloud component (Components/GIS API/CesiumPointCloud.cs), which runs it in the background.
//
// Steps:
//   1. Ask ion for the asset's endpoint (address and access token, see CesiumIon.cs) and read its tileset.json.
//   2. Walk the tile tree. Each tile's box is placed on the Earth with the transforms above it (point cloud tilesets
//      usually have one at the root, from a local east-north-up frame to Earth-centered coordinates), and only tiles
//      over the boundary are kept, down to the Level of Detail. Point clouds mostly "ADD" detail: each level adds points
//      between its parent's, so every level is used. A "REPLACE" tile is left out where its children are used.
//   3. Download the tiles not in the cache yet (several at once) and read their points (Pnts.cs).
//   4. Move the points to Earth-centered coordinates, then into the model like the other Cesium components (heights
//      above sea level, EGM2008; Heron SRS; EarthAnchorPoint), and keep those inside the boundary.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Heron.Utilities.Google3DTiles;
using Newtonsoft.Json.Linq;
using Rhino.Geometry;

namespace Heron
{
    /// <summary>What to load: set on the UI thread by the component, then run in the background.</summary>
    public sealed class PointCloudRequest
    {
        public string Token;
        public long AssetId;
        public string CacheFolder;
        public int MaxLevel;
        public double West, South, East, North;   // boundary in degrees, to pick tiles
        public Polyline Boundary;                  // boundary in the model, to keep the points inside it
        public bool SeaLevelHeights;               // the asset's heights are above sea level, not above the ellipsoid (see Run, step 4)
        public TileOrienter Orienter;              // Earth-centered to model coordinates; made on the UI thread
    }

    /// <summary>What a point cloud job gives back.</summary>
    public sealed class PointCloudResult
    {
        public PointCloud Cloud;
        public string Name;
        public string Attribution = "";
        public int Tiles;   // tiles read
        public List<string> Info = new List<string>();
        public string Error;
    }

    public static class CesiumPointCloud
    {
        private const int MaxTiles = 3000;

        /// <summary>A tile picked for download: its address, level, and the transform from its coordinates to Earth-centered ones.</summary>
        private sealed class Pick { public string Url; public int Level; public Transform ToEcef; }

        public static PointCloudResult Run(PointCloudRequest req, Action<string> progress, CancellationToken ct)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var res = new PointCloudResult();

            // 1. Endpoint and root tileset.
            progress?.Invoke("Reading the tileset");
            var ep = CesiumIon.Endpoint(req.Token, req.AssetId, out _);
            if (ep.Type != "3DTILES") throw new Exception($"Cesium ion asset {req.AssetId} is {ep.Type}, not 3D Tiles.");
            if (!string.IsNullOrEmpty(ep.ExternalType) || string.IsNullOrEmpty(ep.Url))
                throw new Exception($"Cesium ion asset {req.AssetId} is kept outside Cesium ion ({ep.ExternalType}) and isn't a point cloud.");
            res.Attribution = ep.AttributionText;
            res.Info.AddRange(CesiumIon.LogoNotes(ep));

            // 2. Tiles over the boundary.
            var picks = new List<Pick>();
            int meshTiles = 0, levelsSeen = 0;
            var root = JObject.Parse(GetText(req, ep.Url));
            Walk(req, root["root"], ep.Url, Transform.Identity, 0, picks, ref meshTiles, ref levelsSeen, ct);
            if (picks.Count == 0)
            {
                res.Info.Add(meshTiles > 0 ? "This asset's tiles are meshes, not points.  Use Cesium 3D Tiles AOI for it." : "No tiles of this asset are over the boundary.");
                if (meshTiles > 0) throw new Exception("Cesium ion asset " + req.AssetId + " has meshes, not points.  Use Cesium 3D Tiles AOI for it.");
                res.Cloud = new PointCloud();
                return res;
            }
            if (picks.Count > MaxTiles)
                throw new Exception($"{picks.Count} tiles are over the boundary at Level of Detail {req.MaxLevel}, more than {MaxTiles}.  Use a smaller boundary or a lower level.");

            // 3. Download and read the tiles, several at once. Each tile's points go to Earth-centered coordinates here.
            string folder = Path.Combine(req.CacheFolder, "ion" + req.AssetId);
            var perTile = new (double[] X, double[] Y, double[] Z, Color[] C)[picks.Count];
            int fromDisk = 0, downloaded = 0, missing = 0, done = 0;
            Parallel.For(0, picks.Count, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, i =>
            {
                var bytes = GetTile(req, picks[i].Url, folder, out bool cached);
                if (bytes == null) { Interlocked.Increment(ref missing); }
                else
                {
                    Interlocked.Increment(ref cached ? ref fromDisk : ref downloaded);
                    perTile[i] = ToEcef(Pnts.Read(bytes), picks[i].ToEcef);
                }
                int d = Interlocked.Increment(ref done);
                if (d % 10 == 0) progress?.Invoke($"Tiles {d} of {picks.Count}");
            });
            ct.ThrowIfCancellationRequested();
            res.Info.Add($"Tiles: {picks.Count} down to level {picks.Max(p => p.Level)} (the deepest here is {levelsSeen}); " +
                         $"from disk cache: {fromDisk}, downloaded: {downloaded}" + (missing > 0 ? $", not available: {missing}" : ""));

            // 4. Into the model, keeping the points inside the boundary.
            progress?.Invoke("Placing points");
            var cloud = new PointCloud();
            long read = 0;
            var inside = new PointInPolygon(req.Boundary);
            double shift = double.NaN;
            foreach (var t in perTile)
            {
                if (t.X == null) continue;
                read += t.X.Length;
                // 3D Tiles heights are above the ellipsoid, and the step into the model takes off the height of sea level
                // above it (the geoid height, e.g. 4.6 m at Melbourne). Some assets were tiled with heights above sea level
                // instead (Melbourne, 43978): with Sea Level Heights on, each tile's points are first raised by the geoid
                // height there, along the vertical, so they end up at the heights the data gives.
                if (req.SeaLevelHeights && t.X.Length > 0) shift = RaiseBySeaLevel(t.X, t.Y, t.Z, req.Orienter);
                var model = req.Orienter.EcefToModel(t.X, t.Y, t.Z);
                var keepPts = new List<Point3d>(model.Length);
                var keepCol = t.C != null ? new List<Color>(model.Length) : null;
                for (int k = 0; k < model.Length; k++)
                {
                    if (!inside.Contains(model[k].X, model[k].Y)) continue;
                    keepPts.Add(model[k]);
                    keepCol?.Add(t.C[k]);
                }
                if (keepCol != null) cloud.AddRange(keepPts, keepCol); else cloud.AddRange(keepPts);
                ct.ThrowIfCancellationRequested();
            }
            res.Cloud = cloud;
            res.Tiles = picks.Count - missing;
            res.Info.Add($"Points: {cloud.Count:N0} inside the boundary, of {read:N0} read" + (cloud.ContainsColors ? ", with colors" : ""));
            if (!double.IsNaN(shift)) res.Info.Add($"Sea Level Heights: heights read as above sea level (sea level is {shift:0.00} m above the ellipsoid here)");
            res.Info.Add($"Completed in {sw.Elapsed.TotalSeconds:0.0} s");
            return res;
        }

        // ---- The tile tree ----

        /// <summary>
        /// Adds the tiles under this one that are over the boundary. toEcef: the transforms of the tiles above, from
        /// their coordinates to Earth-centered ones. A tile whose content is another tileset (.json) continues into it.
        /// </summary>
        private static void Walk(PointCloudRequest req, JToken node, string baseUrl, Transform toEcef, int level, List<Pick> picks,
                                 ref int meshTiles, ref int levelsSeen, CancellationToken ct)
        {
            if (node == null) return;
            ct.ThrowIfCancellationRequested();
            if (node["transform"] is JArray m && m.Count == 16) toEcef = toEcef * Matrix(m);
            if (!Overlaps(node["boundingVolume"], toEcef, req)) return;
            levelsSeen = Math.Max(levelsSeen, level);

            var children = node["children"] as JArray;
            bool goDeeper = level < req.MaxLevel && children != null && children.Count > 0;
            // A REPLACE tile's points are all in its children again: leave it out when they are used.
            bool replace = string.Equals((string)node["refine"], "REPLACE", StringComparison.OrdinalIgnoreCase);

            string uri = (string)(node["content"]?["uri"] ?? node["content"]?["url"]);
            if (!string.IsNullOrEmpty(uri))
            {
                string url = CesiumTilesApi.Resolve(baseUrl, uri);
                string path = new Uri(url).AbsolutePath.ToLowerInvariant();
                if (path.EndsWith(".json"))
                {
                    // Another tileset: its root carries on from here, with links relative to its own address.
                    var sub = JObject.Parse(GetText(req, url));
                    Walk(req, sub["root"], url, toEcef, level, picks, ref meshTiles, ref levelsSeen, ct);
                }
                else if (path.EndsWith(".b3dm") || path.EndsWith(".glb") || path.EndsWith(".gltf") || path.EndsWith(".i3dm")) meshTiles++;
                else if (!(replace && goDeeper)) picks.Add(new Pick { Url = url, Level = level, ToEcef = toEcef });
            }
            if (goDeeper)
                foreach (var c in children) Walk(req, c, baseUrl, toEcef, level + 1, picks, ref meshTiles, ref levelsSeen, ct);
        }

        /// <summary>A 3D Tiles transform (16 numbers, column by column) as a Rhino transform.</summary>
        private static Transform Matrix(JArray m)
        {
            var t = new Transform();
            for (int col = 0; col < 4; col++) for (int row = 0; row < 4; row++) t[row, col] = (double)m[col * 4 + row];
            return t;
        }

        /// <summary>
        /// Whether a tile's bounding volume overlaps the boundary, compared as longitude/latitude rectangles. A box or
        /// sphere is placed on the Earth with the transforms first; a region is in longitude and latitude already.
        /// </summary>
        private static bool Overlaps(JToken bv, Transform toEcef, PointCloudRequest r)
        {
            if (bv == null) return true;
            double w, s, e, n;
            if (bv["region"] is JArray rg && rg.Count >= 4)
            {
                const double deg = 180 / Math.PI;
                w = (double)rg[0] * deg; s = (double)rg[1] * deg; e = (double)rg[2] * deg; n = (double)rg[3] * deg;
            }
            else
            {
                var corners = new List<Point3d>();
                if (bv["box"] is JArray b && b.Count >= 12)
                {
                    var c = new Point3d((double)b[0], (double)b[1], (double)b[2]);
                    var ax = new Vector3d((double)b[3], (double)b[4], (double)b[5]);
                    var ay = new Vector3d((double)b[6], (double)b[7], (double)b[8]);
                    var az = new Vector3d((double)b[9], (double)b[10], (double)b[11]);
                    for (int i = -1; i <= 1; i += 2) for (int j = -1; j <= 1; j += 2) for (int k = -1; k <= 1; k += 2)
                                corners.Add(c + i * ax + j * ay + k * az);
                }
                else if (bv["sphere"] is JArray sp && sp.Count >= 4)
                {
                    var c = new Point3d((double)sp[0], (double)sp[1], (double)sp[2]);
                    double rad = (double)sp[3];
                    for (int i = -1; i <= 1; i += 2) for (int j = -1; j <= 1; j += 2) for (int k = -1; k <= 1; k += 2)
                                corners.Add(c + new Vector3d(i * rad, j * rad, k * rad));
                }
                else return true;
                w = s = double.MaxValue; e = n = double.MinValue;
                foreach (var p0 in corners)
                {
                    var p = p0; p.Transform(toEcef);
                    LonLat(p, out double lon, out double lat);
                    w = Math.Min(w, lon); e = Math.Max(e, lon); s = Math.Min(s, lat); n = Math.Max(n, lat);
                }
            }
            return w <= r.East && e >= r.West && s <= r.North && n >= r.South;
        }

        /// <summary>
        /// Raises a tile's points by the height of sea level above the ellipsoid at the tile's middle (it changes by
        /// centimeters across a tile), along the vertical there. Returns that height.
        /// </summary>
        private static double RaiseBySeaLevel(double[] x, double[] y, double[] z, TileOrienter orienter)
        {
            var mid = new Point3d(x.Average(), y.Average(), z.Average());
            LonLat(mid, out double lon, out double lat, out double h);
            double n = h - orienter.SeaLevelHeight(mid);
            double rl = lon * Math.PI / 180, rp = lat * Math.PI / 180;
            var up = new Vector3d(Math.Cos(rp) * Math.Cos(rl), Math.Cos(rp) * Math.Sin(rl), Math.Sin(rp)) * n;
            for (int i = 0; i < x.Length; i++) { x[i] += up.X; y[i] += up.Y; z[i] += up.Z; }
            return n;
        }

        private static void LonLat(Point3d p, out double lon, out double lat) => LonLat(p, out lon, out lat, out _);

        /// <summary>Earth-centered coordinates to longitude and latitude in degrees and height above the ellipsoid (WGS84).</summary>
        private static void LonLat(Point3d p, out double lon, out double lat, out double h)
        {
            const double a = 6378137.0, e2 = 6.69437999014e-3;
            lon = Math.Atan2(p.Y, p.X) * 180 / Math.PI;
            double rxy = Math.Sqrt(p.X * p.X + p.Y * p.Y);
            double phi = Math.Atan2(p.Z, rxy * (1 - e2));
            for (int i = 0; i < 6; i++) // a few steps give the latitude to well under a millimeter
            {
                double sin = Math.Sin(phi), nRad = a / Math.Sqrt(1 - e2 * sin * sin);
                phi = Math.Atan2(p.Z + e2 * nRad * sin, rxy);
            }
            lat = phi * 180 / Math.PI;
            double s2 = Math.Sin(phi);
            h = rxy / Math.Cos(phi) - a / Math.Sqrt(1 - e2 * s2 * s2);
        }

        /// <summary>A tile's points in Earth-centered coordinates, as three lists (for TileOrienter), with their colors.</summary>
        private static (double[] X, double[] Y, double[] Z, Color[] C) ToEcef(List<Pnts.Points> parts, Transform toEcef)
        {
            int n = parts.Sum(p => p.Positions.Length);
            var x = new double[n]; var y = new double[n]; var z = new double[n];
            Color[] c = parts.All(p => p.Colors != null) ? new Color[n] : null;
            int i = 0;
            foreach (var part in parts)
            {
                for (int k = 0; k < part.Positions.Length; k++, i++)
                {
                    var p = part.Positions[k]; p.Transform(toEcef);
                    x[i] = p.X; y[i] = p.Y; z[i] = p.Z;
                    if (c != null) c[i] = part.Colors[k];
                }
            }
            return (x, y, z, c);
        }

        // ---- Downloads ----

        /// <summary>
        /// A tile from the cache, or downloaded and saved there (by its path on the server, under the asset's folder).
        /// Null if the server has none (404).
        /// </summary>
        private static byte[] GetTile(PointCloudRequest req, string url, string folder, out bool cached)
        {
            var u = new Uri(url);
            string local = Path.Combine(folder, Path.Combine(u.AbsolutePath.TrimStart('/').Split('/').Select(Safe).ToArray()));
            cached = File.Exists(local) && new FileInfo(local).Length > 0;
            if (cached) return File.ReadAllBytes(local);
            using (var resp = Send(req, url))
            {
                if ((int)resp.StatusCode == 404) return null;
                if (!resp.IsSuccessStatusCode) throw new Exception($"HTTP {(int)resp.StatusCode} when downloading a tile of Cesium ion asset {req.AssetId}.");
                var bytes = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                Directory.CreateDirectory(Path.GetDirectoryName(local));
                string part = local + "." + Guid.NewGuid().ToString("N") + ".part"; // only a whole file takes the tile's name
                File.WriteAllBytes(part, bytes);
                try { File.Move(part, local, true); } catch { try { File.Delete(part); } catch { } }
                return bytes;
            }
        }

        private static string GetText(PointCloudRequest req, string url)
        {
            using (var resp = Send(req, url))
            {
                if (!resp.IsSuccessStatusCode) throw new Exception($"HTTP {(int)resp.StatusCode} when reading the tileset of Cesium ion asset {req.AssetId}.");
                return resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            }
        }

        /// <summary>A request with the asset's access token. If ion turns the token down (it lasts an hour), gets a new one and tries once more.</summary>
        private static HttpResponseMessage Send(PointCloudRequest req, string url)
        {
            var ep = CesiumIon.Endpoint(req.Token, req.AssetId, out _);
            var resp = CesiumIon.Send(HttpMethod.Get, url, ep.AccessToken);
            if ((int)resp.StatusCode != 401) return resp;
            resp.Dispose();
            CesiumIon.Forget(req.Token, req.AssetId);
            return CesiumIon.Send(HttpMethod.Get, url, CesiumIon.Endpoint(req.Token, req.AssetId, out _).AccessToken);
        }

        private static string Safe(string s) => string.Concat(s.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));

        /// <summary>A quick inside test for many points against the boundary, seen from above.</summary>
        private sealed class PointInPolygon
        {
            private readonly double[] _x, _y;
            private readonly double _minX, _minY, _maxX, _maxY;

            public PointInPolygon(Polyline pl)
            {
                _x = pl.Select(p => p.X).ToArray(); _y = pl.Select(p => p.Y).ToArray();
                _minX = _x.Min(); _maxX = _x.Max(); _minY = _y.Min(); _maxY = _y.Max();
            }

            /// <summary>Counts how many edges a line from the point to the right crosses: odd means inside.</summary>
            public bool Contains(double x, double y)
            {
                if (x < _minX || x > _maxX || y < _minY || y > _maxY) return false;
                bool inside = false;
                for (int i = 0, j = _x.Length - 1; i < _x.Length; j = i++)
                    if ((_y[i] > y) != (_y[j] > y) && x < (_x[j] - _x[i]) * (y - _y[i]) / (_y[j] - _y[i]) + _x[i]) inside = !inside;
                return inside;
            }
        }
    }
}
