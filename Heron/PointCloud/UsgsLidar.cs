// USGS 3DEP lidar: the U.S. Geological Survey's 3D Elevation Program point clouds, free on Amazon Web Services
// (the usgs-lidar-public bucket), read for a boundary by the Import 3DEP Point Cloud component.
//
// How the data is kept:
//   - Each lidar project (a "dataset", like CA_SanFrancisco_1_B23) is an Entwine Point Tile (EPT) octree: ept.json says its
//     bounds and coordinate system (Web Mercator, EPSG:3857, with heights in meters as the project gave them, usually
//     NAVD88), and the hierarchy files list the nodes. Node 0-0-0-0 holds a thin spread of points over the whole project;
//     each node has up to eight children, each a cube half the size, that add more points between. A point is in only one
//     node, so loading coarse nodes first and finer ones after fills in detail without loading anything twice.
//   - Each node is a small LAZ file (ept-data/D-X-Y-Z.laz) with full LAS data: classification, intensity, returns, GPS time.
//   - Which datasets cover where is in an index of all of them (resources.geojson, from the usgs-lidar project), downloaded
//     once a week into the Heron cache.
//
// Steps of a run (Run below): pick the dataset, find the nodes over the boundary down to the Level of Detail, then download
// and read them several at a time, coarsest first. Each node's points are placed in the model (HeronSRS and the
// EarthAnchorPoint, as Import LAZ does) and kept if inside the boundary; each node is handed to the component as it is read,
// so the preview fills in, and all of them are joined into one point cloud at the end.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LASzip.Net;
using Newtonsoft.Json.Linq;
using Rhino.Geometry;

namespace Heron
{
    /// <summary>What to load: set on the UI thread by the component, then run in the background.</summary>
    internal sealed class UsgsLidarRequest
    {
        public string Dataset;                       // name of a dataset, or empty to pick the newest over the boundary
        public double West, South, East, North;      // boundary in degrees
        public double[] Ring;                        // boundary in the model: x0, y0, x1, y1, ... (for RingTester)
        public int MaxLevel;
        public bool[] KeepClass;                     // null keeps all classes
        public bool KeepData;
        public string CacheFolder;
        public string HeronSrs;                      // HeronSRS as WKT
        public Transform ToModel;                    // HeronSRS to the model, from the EarthAnchorPoint
        public int VerticalDatum = VerticalDatums.Egm2008; // heights to give back, from Set SRS (see VerticalDatums.cs)
        /// <summary>Called with each node's points as they are read, for the preview. May be called from several threads.</summary>
        public Action<PointCloud> NodeRead;
    }

    /// <summary>What a run gives back.</summary>
    internal sealed class UsgsLidarResult
    {
        public PointCloud Cloud;
        public string Dataset = "";
        public List<string> Datasets = new List<string>();  // all datasets over the boundary, newest first
        public List<string> Classes = new List<string>();
        public List<string> Info = new List<string>();
        public string Error;
        public string HeightWarning;
    }

    internal static class UsgsLidar
    {
        public const string Bucket = "https://s3-us-west-2.amazonaws.com/usgs-lidar-public/";
        private const string IndexUrl = "https://raw.githubusercontent.com/hobuinc/usgs-lidar/master/boundaries/resources.geojson";
        public const string Attribution = "U.S. Geological Survey, 3D Elevation Program (3DEP)";
        private const int MaxNodes = 4000;

        // ---- The index of datasets ----

        /// <summary>A dataset in the index: its name, point count, newest year, and outline (rings of longitude, latitude).</summary>
        public sealed class DatasetInfo
        {
            public string Name; public long Count; public int Year;
            public List<double[]> Rings = new List<double[]>();
            public double MinX = double.MaxValue, MinY = double.MaxValue, MaxX = double.MinValue, MaxY = double.MinValue;
        }

        private static List<DatasetInfo> _index;
        private static readonly object _indexLock = new object();

        /// <summary>All datasets, read from the Heron cache, or downloaded when the copy there is missing or over a week old.</summary>
        public static List<DatasetInfo> Index(string cacheFolder)
        {
            lock (_indexLock)
            {
                if (_index != null) return _index;
                string path = Path.Combine(cacheFolder, "resources.geojson");
                if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-7))
                {
                    try
                    {
                        Directory.CreateDirectory(cacheFolder);
                        string part = path + "." + Guid.NewGuid().ToString("N") + ".part";
                        HeronHttp.DownloadFile(IndexUrl, part, WebErrors.AnyDataProblem);
                        File.Move(part, path, true);
                    }
                    // Offline: an older copy will do.
                    catch (Exception) when (File.Exists(path)) { }
                }
                var list = new List<DatasetInfo>();
                foreach (var f in JObject.Parse(File.ReadAllText(path))["features"])
                {
                    var d = new DatasetInfo { Name = (string)f["properties"]["name"], Count = (long?)f["properties"]["count"] ?? 0 };
                    d.Year = Year(d.Name);
                    var g = f["geometry"];
                    var polys = (string)g["type"] == "Polygon" ? new JArray(g["coordinates"]) : (JArray)g["coordinates"];
                    foreach (var poly in polys)
                    {
                        var outer = (JArray)poly[0]; // holes are left out: a dataset with a hole over the boundary just has no points there
                        var ring = new double[outer.Count * 2];
                        for (int i = 0; i < outer.Count; i++)
                        {
                            double x = (double)outer[i][0], y = (double)outer[i][1];
                            ring[2 * i] = x; ring[2 * i + 1] = y;
                            d.MinX = Math.Min(d.MinX, x); d.MaxX = Math.Max(d.MaxX, x); d.MinY = Math.Min(d.MinY, y); d.MaxY = Math.Max(d.MaxY, y);
                        }
                        d.Rings.Add(ring);
                    }
                    list.Add(d);
                }
                return _index = list;
            }
        }

        /// <summary>
        /// The year in a dataset's name: the last four-digit year (CA_NoCAL_Wildfires_B5b_2018), or a batch number such as
        /// B23 (2023) at the end. 0 if there is none.
        /// </summary>
        private static int Year(string name)
        {
            var years = Regex.Matches(name, @"(?<!\d)(19|20)\d{2}(?!\d)");
            if (years.Count > 0) return int.Parse(years[years.Count - 1].Value, CultureInfo.InvariantCulture);
            var batch = Regex.Match(name, @"_B(\d{2})$");
            return batch.Success ? 2000 + int.Parse(batch.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        }

        /// <summary>The datasets whose outline holds the point, newest first (then the most points).</summary>
        public static List<DatasetInfo> At(List<DatasetInfo> index, double lon, double lat) =>
            index.Where(d => lon >= d.MinX && lon <= d.MaxX && lat >= d.MinY && lat <= d.MaxY && new LasClipCore.RingTester(d.Rings).Inside(lon, lat))
                 .OrderByDescending(d => d.Year).ThenByDescending(d => d.Count).ToList();

        public static string Describe(DatasetInfo d) => d.Name + " (" + (d.Year > 0 ? d.Year + ", " : "") + d.Count.ToString("N0") + " points)";

        // ---- A run ----

        public static UsgsLidarResult Run(UsgsLidarRequest req, Action<string> progress, CancellationToken ct)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var res = new UsgsLidarResult();

            // 1. The dataset: the one asked for, or the newest one over the middle of the boundary.
            progress?.Invoke("Finding datasets");
            var index = Index(req.CacheFolder);
            var here = At(index, (req.West + req.East) / 2, (req.South + req.North) / 2);
            res.Datasets = here.Select(Describe).ToList();
            string name = req.Dataset;
            if (string.IsNullOrWhiteSpace(name))
            {
                if (here.Count == 0) throw new Exception("No USGS 3DEP lidar covers the middle of the boundary.  3DEP covers the United States and its territories.");
                name = here[0].Name;
            }
            else
            {
                // A name from the Datasets output ("NAME (2023, 1,234 points)") or just the name.
                name = name.Trim().Split(' ')[0];
                if (!index.Any(d => d.Name == name)) throw new Exception("There is no USGS 3DEP dataset named " + name + ".  Leave Dataset empty to pick one, or use a name from the Datasets output.");
            }
            res.Dataset = name;
            res.Info.Add("Dataset: " + name + (here.Count > 1 ? $" (one of {here.Count} over the boundary; see Datasets)" : ""));
            string folder = Path.Combine(req.CacheFolder, name);

            // 2. The dataset's description, and the nodes over the boundary.
            progress?.Invoke("Reading the dataset");
            var ept = JObject.Parse(GetText(Bucket + name + "/ept.json", Path.Combine(folder, "ept.json")));
            if ((string)ept["dataType"] != "laszip") throw new Exception("Dataset " + name + " isn't stored as LAZ, which Heron reads.");
            var b = ept["bounds"].Select(v => (double)v).ToArray();
            string srs = (string)ept["srs"]?["wkt"];
            if (string.IsNullOrEmpty(srs)) srs = "EPSG:" + ((string)ept["srs"]?["horizontal"] ?? "3857");
            srs = ImportLazBase.SrsToWkt(srs) ?? throw new Exception("Heron can't read the coordinate system of dataset " + name + ".");
            var placement = new ImportLazBase.Placement { FileSrs = srs, HeronSrs = req.HeronSrs, ToModel = req.ToModel };

            // Heights: USGS lidar is surveyed in NAVD88, the US heights.  With EGM2008 set in Set SRS (the default), they are
            // turned into EGM2008 heights, so they match Google 3D Tiles and Cesium; with the ellipsoid set, into ellipsoid
            // heights; with NAVD88 set, they stay as they are.  The conversion needs longitude and latitude, worked out from the
            // Web Mercator coordinates, so it is only done for datasets in Web Mercator (all of them so far) whose heights are
            // NAVD88 (or not said).  Each download thread gets its own HeightOffsets (GDAL objects must not be shared between threads).
            string horizontal = (string)ept["srs"]?["horizontal"], vertical = (string)ept["srs"]?["vertical"];
            bool navdSource = vertical == null || vertical == "5703";
            bool convert = req.VerticalDatum != VerticalDatums.Navd88 && navdSource && horizontal == "3857";
            int target = req.VerticalDatum;
            var offsets = convert ? new ThreadLocal<HeightConversion>(() => new HeightConversion(target), true) : null;

            // The boundary in the dataset's coordinates (Web Mercator), with a little extra all round for rounding.
            Mercator(req.West, req.South, out double qx0, out double qy0);
            Mercator(req.East, req.North, out double qx1, out double qy1);
            double pad = 0.01 * Math.Max(qx1 - qx0, qy1 - qy0) + 1;
            qx0 -= pad; qy0 -= pad; qx1 += pad; qy1 += pad;

            var hierarchy = new Dictionary<string, long>();
            Merge(hierarchy, GetText(Bucket + name + "/ept-hierarchy/0-0-0-0.json", Path.Combine(folder, "ept-hierarchy", "0-0-0-0.json")));
            var nodes = new List<(int D, string Key, long Count)>();
            bool deeper = false;
            // Breadth first, so the list is in order of level: coarse nodes are read first.
            var queue = new Queue<(int D, int X, int Y, int Z)>();
            queue.Enqueue((0, 0, 0, 0));
            while (queue.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var n = queue.Dequeue();
                string key = n.D + "-" + n.X + "-" + n.Y + "-" + n.Z;
                if (!hierarchy.TryGetValue(key, out long count)) continue;
                if (count == -1)
                {
                    // The node and those under it are listed in a file of their own.
                    Merge(hierarchy, GetText(Bucket + name + "/ept-hierarchy/" + key + ".json", Path.Combine(folder, "ept-hierarchy", key + ".json")));
                    if (!hierarchy.TryGetValue(key, out count) || count == -1) continue;
                }
                double size = (b[3] - b[0]) / (1 << n.D);
                double x0 = b[0] + n.X * size, y0 = b[1] + n.Y * size;
                if (x0 > qx1 || x0 + size < qx0 || y0 > qy1 || y0 + size < qy0) continue;
                if (count > 0) nodes.Add((n.D, key, count));
                if (n.D >= req.MaxLevel)
                {
                    // Whether the dataset has finer nodes under this one (more detail at a higher Level of Detail).
                    for (int c = 0; c < 8 && !deeper; c++)
                        deeper = hierarchy.ContainsKey((n.D + 1) + "-" + (2 * n.X + (c & 1)) + "-" + (2 * n.Y + ((c >> 1) & 1)) + "-" + (2 * n.Z + (c >> 2)));
                    continue;
                }
                for (int i = 0; i < 2; i++) for (int j = 0; j < 2; j++) for (int k = 0; k < 2; k++)
                            queue.Enqueue((n.D + 1, 2 * n.X + i, 2 * n.Y + j, 2 * n.Z + k));
                if (nodes.Count > MaxNodes)
                    throw new Exception($"More than {MaxNodes} nodes are over the boundary at Level of Detail {req.MaxLevel}.  Use a smaller boundary or a lower level.");
            }
            // Spacing between points at the deepest level used: a node's width over the grid it is filled to ("span"),
            // on the ground (Web Mercator stretches by 1 / cos(latitude)).
            int used = nodes.Count > 0 ? nodes.Max(n => n.D) : 0;
            double span = (double?)ept["span"] ?? 128;
            double spacing = (b[3] - b[0]) / (1 << used) / span * Math.Cos((req.South + req.North) / 2 * Math.PI / 180);
            res.Info.Add($"Nodes: {nodes.Count} down to level {used}" + (deeper ? " (a higher Level of Detail gives more points)" : " (all of the dataset's detail)") + "; " +
                         $"points about {spacing:0.##} m apart at level {used}");

            // 3. Download and read the nodes, coarsest first, several at a time.
            var tester = new LasClipCore.RingTester(new[] { req.Ring });
            var parts = new LasPointBuffer[nodes.Count];
            LasFileInfo fileInfo = null;
            int fromDisk = 0, downloaded = 0, done = 0, format = 0;
            long read = 0, lastReport = -1000;
            // Handed out one at a time in list order (Parallel.For would give each thread its own stretch of the list, and the
            // finest nodes would start at once), so the coarse levels fill in first.
            var order = Partitioner.Create(Enumerable.Range(0, nodes.Count), EnumerablePartitionerOptions.NoBuffering);
            Parallel.ForEach(order, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, i =>
            {
                string path = Path.Combine(folder, "ept-data", nodes[i].Key + ".laz");
                if (File.Exists(path) && WebErrors.LasProblem(path) == null) Interlocked.Increment(ref fromDisk);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    string part = path + "." + Guid.NewGuid().ToString("N") + ".part"; // only a whole file takes the node's name
                    HeronHttp.DownloadFile(Bucket + name + "/ept-data/" + nodes[i].Key + ".laz", part, WebErrors.LasProblem);
                    File.Move(part, path, true);
                    Interlocked.Increment(ref downloaded);
                }
                parts[i] = ReadNode(path, req, placement, tester, offsets, ref fileInfo, ref format, ref read, ct);
                // The node's points for the preview, as soon as they are read.
                if (parts[i].Count > 0 && req.NodeRead != null) req.NodeRead(Preview(parts[i]));
                int d = Interlocked.Increment(ref done);
                // Progress (which also redraws the preview) at most about five times a second.
                long now = sw.ElapsedMilliseconds, last = Interlocked.Read(ref lastReport);
                if ((now - last >= 200 || d == nodes.Count) && Interlocked.CompareExchange(ref lastReport, now, last) == last)
                    progress?.Invoke($"Nodes {d} of {nodes.Count}");
            });
            ct.ThrowIfCancellationRequested();
            res.Info.Add($"From disk cache: {fromDisk}, downloaded: {downloaded}");
            if (offsets != null)
            {
                bool outside = offsets.Values.Any(o => o.Navd.OutsideGrids);
                bool targetOutside = offsets.Values.Any(o => o.TargetOutside);
                foreach (var o in offsets.Values) o.Dispose();
                offsets.Dispose();
                string heights = target == VerticalDatums.Ellipsoid ? "above the WGS84 ellipsoid, as GPS gives them"
                    : target == VerticalDatums.Egm2008 ? "EGM2008 (worldwide sea level)" : VerticalDatums.Name(target);
                if (!outside && targetOutside)
                {
                    heights = "EGM2008 (no " + VerticalDatums.Name(target) + " grid here)";
                    res.HeightWarning = VerticalDatums.Name(target) + " heights are set in Set SRS, but PROJ has no grid for it here, so heights are EGM2008.";
                }
                res.Info.Add(outside
                    ? "Vertical datum: some of the area is outside the NAVD88 grids, so its heights are left as surveyed"
                    : "Vertical datum: " + heights + ", from the survey's NAVD88, as set in Set SRS");
                if (outside) res.HeightWarning = "Some of the area is outside the NAVD88 grids (the lower 48 states and Alaska), so its heights are left as surveyed instead of " + VerticalDatums.Name(target) + ".";
            }
            else if (req.VerticalDatum == VerticalDatums.Navd88 && navdSource) res.Info.Add("Vertical datum: NAVD88 (US heights), as surveyed and as set in Set SRS");
            else res.Info.Add("Vertical datum: as surveyed (" + (vertical == null ? "NAVD88" : "EPSG:" + vertical) + "); not converted to " + VerticalDatums.Name(req.VerticalDatum));

            // 4. One point cloud from all the nodes.
            progress?.Invoke("Joining points");
            // While joining, Rhino's own thread comes first: this thread runs at a lower priority, and .NET is asked not to stop
            // every thread to tidy memory unless it must (SustainedLowLatency).  Both are put back afterwards.
            var oldPriority = Thread.CurrentThread.Priority;
            var oldLatency = System.Runtime.GCSettings.LatencyMode;
            LasPointBuffer all;
            try
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
                all = LasPointBuffer.Join(parts, req.KeepData);
                // Colors that go above 255 are 16-bit (0 to 65,535); otherwise 8-bit.  Checked with plain loops: tens of millions of points.
                bool colors16 = false;
                foreach (var list in new[] { all.Red, all.Green, all.Blue })
                    foreach (var v in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list)) if (v > 255) { colors16 = true; break; }
                res.Cloud = fileInfo != null ? all.ToPointCloud(fileInfo, colors16) : new PointCloud();
            }
            finally
            {
                Thread.CurrentThread.Priority = oldPriority;
                System.Runtime.GCSettings.LatencyMode = oldLatency;
            }
            if (fileInfo != null) LasCloudData.SetPlacement(res.Cloud, placement.FileSrs, placement.HeronSrs, placement.ToModel);
            // The points of each class, counted in a table of 256 (a class is a number from 0 to 255).
            // USGS surveys use the LAS 1.4 class numbers (18 is High Noise) even where the nodes are stored in an older point format.
            var perClass = new long[256];
            foreach (var c in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(all.Classification)) perClass[c]++;
            for (int c = 0; c < 256; c++)
                if (perClass[c] > 0) res.Classes.Add(c + " " + LasFormat.ClassName(c, Math.Max(format, 6)) + ": " + perClass[c].ToString("N0") + " points");
            res.Info.Add($"Points: {all.Count:N0} inside the boundary, of {read:N0} read" + (all.Red.Count == all.Count && all.Count > 0 ? ", with colors" : ""));
            res.Info.Add($"Completed in {sw.Elapsed.TotalSeconds:0.0} s");
            return res;
        }

        /// <summary>Reads one node's LAZ file: its points, placed in the model, that are inside the boundary and of a class to keep.</summary>
        private static LasPointBuffer ReadNode(string path, UsgsLidarRequest req, ImportLazBase.Placement placement, LasClipCore.RingTester tester,
                                               ThreadLocal<HeightConversion> offsets, ref LasFileInfo fileInfo, ref int format, ref long readTotal, CancellationToken ct)
        {
            var reader = new laszip();
            if (reader.open_reader(path, out bool _) != 0) throw new Exception("Could not read " + path + ": " + reader.get_error());
            var all = new LasPointBuffer(req.KeepData);
            try
            {
                var h = reader.header;
                if (fileInfo == null) { var fi = LasFileInfo.FromReader(reader, Bucket); Interlocked.CompareExchange(ref fileInfo, fi, null); }
                int f = h.point_data_format;
                format = f;
                long n = LasParallelReader.PointCount(reader);
                Interlocked.Add(ref readTotal, n);
                var p = reader.point;
                for (long i = 0; i < n; i++)
                {
                    if (reader.read_point() != 0) throw new Exception("Could not read a point of " + path + ": " + reader.get_error());
                    if (req.KeepClass != null && !req.KeepClass[f >= 6 ? p.extended_classification : p.classification]) continue;
                    all.Add(p, new Point3d(p.X * h.x_scale_factor + h.x_offset, p.Y * h.y_scale_factor + h.y_offset, p.Z * h.z_scale_factor + h.z_offset), f);
                    if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                }
            }
            finally { reader.close_reader(); }

            // Into the model all at once (much quicker than point by point), then keep those inside the boundary.
            int count = all.Count;
            var x = new double[count]; var y = new double[count]; var z = new double[count];
            for (int i = 0; i < count; i++) { x[i] = all.Points[i].X; y[i] = all.Points[i].Y; z[i] = all.Points[i].Z; }
            // NAVD88 to the heights set in Set SRS (see Run), at each point's longitude and latitude, from Web Mercator
            if (offsets != null)
            {
                var conversion = offsets.Value;
                const double r = 6378137.0, deg = 180 / Math.PI;
                for (int i = 0; i < count; i++)
                    z[i] = conversion.Convert(x[i] / r * deg, (2 * Math.Atan(Math.Exp(y[i] / r)) - Math.PI / 2) * deg, z[i]);
            }
            placement.Apply(x, y, z, count);
            var kept = new LasPointBuffer(req.KeepData);
            for (int i = 0; i < count; i++)
            {
                if (!tester.Inside(x[i], y[i])) continue;
                all.Points[i] = new Point3d(x[i], y[i], z[i]);
                kept.AddFrom(all, i);
            }
            return kept;
        }

        // ---- Helpers ----

        /// <summary>
        /// Turns NAVD88 heights into the heights set in Set SRS: first back to EGM2008 (minus the NAVD88 difference), then, for
        /// any other datum or the ellipsoid, plus its difference from EGM2008.  Points outside the NAVD88 grids are left as they are.  One per thread.
        /// </summary>
        private sealed class HeightConversion : IDisposable
        {
            public readonly HeightOffset Navd = new HeightOffset(VerticalDatums.Navd88);
            private readonly HeightOffset _target;
            public HeightConversion(int target) { if (target != VerticalDatums.Egm2008) _target = new HeightOffset(target); }

            /// <summary>True if some points had no grid for the heights set in Set SRS, so they are EGM2008 instead.</summary>
            public bool TargetOutside => _target != null && _target.OutsideGrids;

            public double Convert(double lon, double lat, double navdHeight)
            {
                if (!Navd.TryAt(lon, lat, out double navd)) return navdHeight;
                return navdHeight - navd + (_target?.At(lon, lat) ?? 0);
            }

            public void Dispose() { Navd.Dispose(); _target?.Dispose(); }
        }

        /// <summary>A plain point cloud of a node's points with their colors, for the preview while loading.</summary>
        private static PointCloud Preview(LasPointBuffer b)
        {
            var pc = new PointCloud();
            if (b.Red.Count == b.Count)
            {
                bool wide = b.Red.Any(v => v > 255) || b.Green.Any(v => v > 255) || b.Blue.Any(v => v > 255);
                int shift = wide ? 8 : 0;
                var colors = new System.Drawing.Color[b.Count];
                for (int i = 0; i < colors.Length; i++)
                    colors[i] = System.Drawing.Color.FromArgb(Math.Min(255, b.Red[i] >> shift), Math.Min(255, b.Green[i] >> shift), Math.Min(255, b.Blue[i] >> shift));
                pc.AddRange(b.Points, colors);
            }
            else pc.AddRange(b.Points);
            return pc;
        }

        /// <summary>Longitude and latitude to Web Mercator (EPSG:3857) meters.</summary>
        private static void Mercator(double lon, double lat, out double x, out double y)
        {
            const double r = 6378137.0;
            x = r * lon * Math.PI / 180;
            y = r * Math.Log(Math.Tan(Math.PI / 4 + lat * Math.PI / 360));
        }

        /// <summary>Adds a hierarchy file's nodes ("D-X-Y-Z": point count, or -1 for a node listed in a file of its own).</summary>
        private static void Merge(Dictionary<string, long> h, string json)
        {
            foreach (var kv in JObject.Parse(json)) h[kv.Key] = (long)kv.Value;
        }

        /// <summary>
        /// A small text file of the dataset (ept.json, hierarchy), from the cache or downloaded and kept there. Datasets don't
        /// change once published, so the cached copy is used as it is.
        /// </summary>
        private static string GetText(string url, string local)
        {
            if (File.Exists(local) && WebErrors.AnyDataProblem(local) == null) return File.ReadAllText(local);
            string text = HeronHttp.GetString(url, 60);
            WebErrors.ReadJson(text); // stops here if it is a web page or an error, so that isn't kept
            Directory.CreateDirectory(Path.GetDirectoryName(local));
            File.WriteAllText(local, text);
            return text;
        }
    }
}
