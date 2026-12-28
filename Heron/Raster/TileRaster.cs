// Web map tiles to one image: used by Cesium Raster and Google Raster.
//
// Steps:
//   1. Work out the tiles covering the boundary at the zoom level, and download the ones not cached yet.
//   2. Paste the tiles into one picture, tell GDAL where that picture lies on the Earth, and let GDAL warp it into the
//      Heron SRS, cut to the boundary. The result is a JPEG whose edges are a rectangle in the model.
// Where the tiles come from (addresses, keys, how they are laid out) is described by a TileSource, made by the
// service's own code (Cesium/IonRaster.cs, Raster/GoogleMapTiles.cs).

using OSGeo.GDAL;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Heron
{
    /// <summary>How a tile set lays out its tiles and where they are.</summary>
    public sealed class TileSource
    {
        public string Name;                 // shown under the component when done, e.g. "Bing Maps Aerial"
        public string CacheName;            // subfolder for its tiles in the cache, e.g. "ion2" or "satellite"
        public bool Geographic;             // EPSG:4326 tiles (2 x 1 at level 0) instead of Web Mercator (1 x 1)
        public bool FromSouth;              // TMS: tile rows counted from the south instead of the north
        public int MaxZoom = 19;
        public int TileSize = 256;
        public string Extension = "jpg";
        public Func<int, int, int, string> Url;   // zoom, x, y -> address
        public Func<string> Bearer;               // token to send with requests, or null for none
        public Action Unauthorized;               // called once on HTTP 401, to renew the token before a retry
        public string Attribution = "";           // credits to show with the image
        /// <summary>
        /// Credits that depend on the place and zoom (Bing names the imagery providers for each area), or null.
        /// Given the zoom and the boundary (west, south, east, north in degrees); added after Attribution.
        /// </summary>
        public Func<int, double, double, double, double, IEnumerable<string>> AttributionFor;
        public List<string> Notes = new List<string>(); // extra Info lines, e.g. logos to show
    }

    /// <summary>What to load: set on the UI thread by the component, then run in the background.</summary>
    public sealed class RasterRequest
    {
        public int Zoom;
        public string Folder;                        // service folder: the image goes here, the tiles in "tiles" under it
        public double West, South, East, North;      // boundary in degrees, for picking tiles
        public double[] TargetExtent;                // boundary in Heron SRS units: min x, min y, max x, max y
        public string TargetSrs;                     // the Heron SRS
        public string OutputName;                    // image file name, without folder
        public double HeightOverWidth = 1;           // the frame's height / width in the model, so pixels come out square on the ground
    }

    /// <summary>What a raster job gives back.</summary>
    public sealed class RasterResult
    {
        public string ImagePath;
        public string PreviewPath;   // image shown in the viewport (a copy with its own name when ImagePath is reused, see TileRasterComponent)
        public string Name;
        public List<string> Info = new List<string>();
        public string Attribution = "";
        public string Error;
        public string Query = "";                             // what was asked of the service (Get WMS Raster only)
        public List<string> Warnings = new List<string>();    // shown on the component; the image is still used
    }

    public static class TileRaster
    {
        private const int MaxTiles = 1024; // 32 x 32 tiles, an image of about 8,000 pixels square

        public static RasterResult Run(TileSource src, RasterRequest req, Action<string> progress, CancellationToken ct)
        {
            var res = new RasterResult { Name = src.Name };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int z = Math.Max(0, Math.Min(req.Zoom, src.MaxZoom));
            if (z != req.Zoom) res.Info.Add($"Zoom {req.Zoom} isn't available here; using {z}.");

            // 1. Which tiles, and download the missing ones.
            TileRange(src, z, req, out int x0, out int y0, out int x1, out int y1);
            int nx = x1 - x0 + 1, ny = y1 - y0 + 1;
            if ((long)nx * ny > MaxTiles)
                throw new Exception($"{nx * ny} tiles needed at zoom {z}, more than {MaxTiles}. Use a smaller boundary or a lower zoom.");

            string tileFolder = Path.Combine(req.Folder, "tiles", src.CacheName, z.ToString());
            var files = new ConcurrentDictionary<(int, int), string>();
            int downloaded = 0, fromDisk = 0, missing = 0, done = 0, notImages = 0;
            string problem = null; // what was wrong with a tile that isn't an image
            var tiles = new List<(int X, int Y)>();
            for (int y = y0; y <= y1; y++) for (int x = x0; x <= x1; x++) tiles.Add((x, y));
            Parallel.ForEach(tiles, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, t =>
            {
                string path = Path.Combine(tileFolder, t.X.ToString(), t.Y + "." + src.Extension);
                // A file that isn't an image, such as a web page kept by an earlier version, is downloaded again
                if (File.Exists(path) && WebErrors.ImageProblem(path) == null) { files[(t.X, t.Y)] = path; Interlocked.Increment(ref fromDisk); }
                else
                {
                    var bytes = Download(src, src.Url(z, t.X, t.Y));
                    if (bytes == null) { Interlocked.Increment(ref missing); }
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        // Under another name first, so that only a real image is kept as a tile
                        string part = path + "." + Guid.NewGuid().ToString("N") + ".part";
                        File.WriteAllBytes(part, bytes);
                        string wrong = WebErrors.ImageProblem(part);
                        if (wrong == null)
                        {
                            File.Move(part, path, true);
                            files[(t.X, t.Y)] = path;
                            Interlocked.Increment(ref downloaded);
                        }
                        else
                        {
                            File.Delete(part);
                            problem = wrong;
                            Interlocked.Increment(ref notImages);
                        }
                    }
                }
                int d = Interlocked.Increment(ref done);
                if (d % 8 == 0) progress?.Invoke($"Tiles {d} of {tiles.Count}");
            });
            ct.ThrowIfCancellationRequested();
            res.Info.Add($"Tiles: {tiles.Count} at zoom {z} ({nx} x {ny}); from disk cache: {fromDisk}, downloaded: {downloaded}" +
                         (missing > 0 ? $", not available: {missing} (left white)" : ""));

            // Single missing tiles are normal, for example over the sea, and stay white. Without any tile there is no image to make.
            if (files.IsEmpty)
                throw new Exception(notImages > 0 ? "The service didn't send map tiles.  " + problem
                    : $"The service has no tiles for this area at zoom {z}.  Try another zoom level, or check the service's address.");
            if (notImages > 0)
                res.Warnings.Add($"{notImages} of {tiles.Count} tiles weren't images and were left white.  " + problem);

            // 2. One image, warped to the Heron SRS and cut to the boundary.
            progress?.Invoke("Building image");
            Directory.CreateDirectory(req.Folder);
            res.ImagePath = Path.Combine(req.Folder, req.OutputName);
            Mosaic(src, z, x0, y0, nx, ny, files, req, res.ImagePath);

            var credits = new List<string>();
            if (!string.IsNullOrWhiteSpace(src.Attribution)) credits.Add(src.Attribution);
            if (src.AttributionFor != null) credits.AddRange(src.AttributionFor(z, req.West, req.South, req.East, req.North));
            res.Attribution = string.Join(Environment.NewLine, credits);
            res.Info.AddRange(src.Notes);
            res.Info.Add($"Completed in {sw.Elapsed.TotalSeconds:0.0} s");
            return res;
        }

        // ---- Tile maths ----

        /// <summary>The first and last tile columns and rows covering the boundary.</summary>
        private static void TileRange(TileSource s, int z, RasterRequest r, out int x0, out int y0, out int x1, out int y1)
        {
            if (s.Geographic)
            {
                double size = 180.0 / (1 << z); // degrees per tile
                x0 = (int)Math.Floor((r.West + 180) / size); x1 = (int)Math.Floor((r.East + 180) / size);
                int s0 = (int)Math.Floor((r.South + 90) / size), s1 = (int)Math.Floor((r.North + 90) / size); // counted from the south
                int rows = 1 << z;
                if (s.FromSouth) { y0 = s0; y1 = s1; }
                else { y0 = rows - 1 - s1; y1 = rows - 1 - s0; }
                x0 = Math.Max(0, x0); x1 = Math.Min((2 << z) - 1, x1); y0 = Math.Max(0, y0); y1 = Math.Min(rows - 1, y1);
            }
            else
            {
                int n = 1 << z;
                x0 = MercX(r.West, n); x1 = MercX(r.East, n);
                int top = MercY(r.North, n), bottom = MercY(r.South, n); // counted from the north
                if (s.FromSouth) { y0 = n - 1 - bottom; y1 = n - 1 - top; }
                else { y0 = top; y1 = bottom; }
                x0 = Math.Max(0, x0); x1 = Math.Min(n - 1, x1); y0 = Math.Max(0, y0); y1 = Math.Min(n - 1, y1);
            }
        }

        private static int MercX(double lon, int n) => (int)Math.Floor((lon + 180) / 360 * n);
        private static int MercY(double lat, int n)
        {
            double r = lat * Math.PI / 180;
            return (int)Math.Floor((1 - Math.Log(Math.Tan(r) + 1 / Math.Cos(r)) / Math.PI) / 2 * n);
        }

        // ---- The image ----

        /// <summary>
        /// Pastes the tiles into one picture in memory, gives it its place on the Earth (the tiles' own coordinate system),
        /// then warps it into the Heron SRS, cut to the boundary, and saves it as a JPEG.
        /// </summary>
        private static void Mosaic(TileSource s, int z, int x0, int y0, int nx, int ny, ConcurrentDictionary<(int, int), string> files,
                                   RasterRequest req, string outPath)
        {
            int ts = s.TileSize, w = nx * ts, h = ny * ts;
            var mem = Gdal.GetDriverByName("MEM");
            using (var mosaic = mem.Create("", w, h, 3, DataType.GDT_Byte, null))
            {
                var white = Enumerable.Repeat((byte)255, w * h).ToArray();
                for (int b = 1; b <= 3; b++) mosaic.GetRasterBand(b).WriteRaster(0, 0, w, h, white, w, h, 0, 0);

                var buf = new byte[ts * ts];
                foreach (var kv in files)
                {
                    using (var tile = OpenRgb(kv.Value))
                    {
                        if (tile == null) continue;
                        int ox = (kv.Key.Item1 - x0) * ts, oy = (kv.Key.Item2 - y0) * ts;
                        // With rows counted from the south (TMS), a higher row number is farther north, so higher in the picture.
                        if (s.FromSouth) oy = (ny - 1 - (kv.Key.Item2 - y0)) * ts;
                        for (int b = 1; b <= 3; b++)
                        {
                            var band = tile.GetRasterBand(Math.Min(b, tile.RasterCount));
                            band.ReadRaster(0, 0, Math.Min(ts, tile.RasterXSize), Math.Min(ts, tile.RasterYSize), buf, ts, ts, 0, 0);
                            mosaic.GetRasterBand(b).WriteRaster(ox, oy, ts, ts, buf, ts, ts, 0, 0);
                        }
                    }
                }

                // Where the picture lies: its top left corner and the size of a pixel, in the tiles' coordinate system.
                var srs = new OSGeo.OSR.SpatialReference("");
                if (s.Geographic)
                {
                    double size = 180.0 / (1 << z);
                    int topRow = s.FromSouth ? y0 + ny - 1 : y0;            // northernmost row
                    double north = s.FromSouth ? -90 + (topRow + 1) * size : 90 - topRow * size;
                    mosaic.SetGeoTransform(new[] { -180 + x0 * size, size / ts, 0, north, 0, -size / ts });
                    srs.ImportFromEPSG(4326);
                    srs.SetAxisMappingStrategy(OSGeo.OSR.AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
                }
                else
                {
                    const double half = 20037508.342789244; // half the width of the Web Mercator world, in meters
                    int n = 1 << z;
                    double size = 2 * half / n;
                    int topRow = s.FromSouth ? n - 1 - (y0 + ny - 1) : y0;   // row counted from the north
                    mosaic.SetGeoTransform(new[] { -half + x0 * size, size / ts, 0, half - topRow * size, 0, -size / ts });
                    srs.ImportFromEPSG(3857);
                }
                srs.ExportToWkt(out string wkt, null);
                mosaic.SetProjection(wkt);

                // Warp into the Heron SRS, cut to the boundary (in Heron SRS units), at about the tiles' own detail.
                var e = req.TargetExtent;
                int across = PixelsAcross(mosaic, req);
                var opts = new[]
                {
                    "-of", "MEM", "-t_srs", req.TargetSrs, "-r", "bilinear",
                    "-te", F(e[0]), F(e[1]), F(e[2]), F(e[3]),
                    "-ts", across.ToString(), Math.Max(16, (int)Math.Round(across * req.HeightOverWidth)).ToString()
                };
                using (var warped = Gdal.Warp("", new[] { mosaic }, new GDALWarpAppOptions(opts), null, null))
                {
                    if (warped == null) throw new Exception("Could not warp the image: " + Gdal.GetLastErrorMsg());
                    var jpeg = Gdal.GetDriverByName("JPEG") ?? throw new Exception("GDAL has no JPEG driver.");
                    if (File.Exists(outPath)) File.Delete(outPath);
                    using (var copy = jpeg.CreateCopy(outPath, warped, 0, new[] { "QUALITY=92" }, null, null)) { }
                    if (File.Exists(outPath + ".aux.xml")) File.Delete(outPath + ".aux.xml");
                }
            }
        }

        /// <summary>
        /// Width of the output in pixels: about the same detail as the tiles. (Without this, GDAL would pick a size from the
        /// whole picture, which is larger than the boundary.)
        /// </summary>
        private static int PixelsAcross(Dataset mosaic, RasterRequest req)
        {
            var gt = new double[6]; mosaic.GetGeoTransform(gt);
            double width = gt[1] * mosaic.RasterXSize;
            var srs = new OSGeo.OSR.SpatialReference(mosaic.GetProjection());
            double widthDegrees = srs.IsGeographic() == 1 ? width : width / 20037508.342789244 * 180;
            double fraction = (req.East - req.West) / Math.Max(1e-12, widthDegrees);
            return Math.Max(16, Math.Min(16384, (int)Math.Round(mosaic.RasterXSize * Math.Min(1.0, fraction))));
        }

        /// <summary>Opens a tile; a tile with a color table (some PNGs) is first expanded to red, green and blue.</summary>
        private static Dataset OpenRgb(string path)
        {
            Dataset ds;
            try { ds = Gdal.Open(path, Access.GA_ReadOnly); } catch { return null; }
            if (ds == null) return null;
            if (ds.RasterCount == 1 && ds.GetRasterBand(1).GetColorInterpretation() == ColorInterp.GCI_PaletteIndex)
            {
                var rgb = Gdal.wrapper_GDALTranslate("", ds, new GDALTranslateOptions(new[] { "-of", "MEM", "-expand", "rgb" }), null, null);
                ds.Dispose();
                return rgb;
            }
            return ds;
        }

        // ---- Downloads ----

        /// <summary>A tile, or null if the server has none there (404 or empty).</summary>
        private static byte[] Download(TileSource src, string url)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using (var resp = Ask(url, src.Bearer?.Invoke()))
                {
                    int code = (int)resp.StatusCode;
                    if (code == 404 || code == 204) return null;
                    if (code == 401 && src.Unauthorized != null && attempt == 0) { src.Unauthorized(); continue; }
                    if (!resp.IsSuccessStatusCode) throw Refused(resp, url, $"Tiles from {src.Name}");
                    var bytes = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                    return bytes.Length == 0 ? null : bytes;
                }
            }
            return null;
        }

        /// <summary>Sends a request, with a plain message if the service can't be reached or doesn't answer in time.</summary>
        private static HttpResponseMessage Ask(string url, string bearer)
        {
            try { return CesiumIon.Send(HttpMethod.Get, url, bearer); }
            catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException) { throw WebErrors.Explain(e, 100, WebErrors.KeysIn(url)); }
        }

        /// <summary>The error for a request the service refused, starting with what was asked for.</summary>
        private static Exception Refused(HttpResponseMessage resp, string url, string what)
        {
            var why = WebErrors.FromStatus((int)resp.StatusCode, resp.Content.ReadAsStringAsync().GetAwaiter().GetResult(), WebErrors.KeysIn(url));
            return new Exception(what + " couldn't be downloaded.  " + why.Message, why);
        }

        /// <summary>Text from a web address (with a bearer token, or null), throwing if the answer is an error.</summary>
        public static string GetText(string url, string bearer, string what)
        {
            using (var resp = Ask(url, bearer))
            {
                if (!resp.IsSuccessStatusCode) throw Refused(resp, url, char.ToUpperInvariant(what[0]) + what.Substring(1));
                return resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            }
        }

        private static string F(double d) => d.ToString("R", CultureInfo.InvariantCulture);
    }
}
