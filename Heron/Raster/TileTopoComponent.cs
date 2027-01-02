// Shared base for the tile topography components, Mapbox Topography and AWS Topography: a terrain mesh from a tile service
// of heights, one mesh per boundary, downloaded and built in the background like the raster components (see
// BackgroundJobs.cs and TileRasterComponent.cs), so Rhino stays usable and the component shows progress.
//
// Each component says where its tiles are and how to read them (a TopoService: address, height reader, vertical datum and
// credits), and gives its own descriptions; everything else is here.  The services send 512-pixel Web Mercator tiles.  Each
// pixel becomes a mesh vertex: its longitude and latitude go into the Heron SRS and the model, so nothing stays in Web
// Mercator, and its height into the vertical datum set in Set SRS, from each tile's own datum.  The mesh's texture coordinates
// come from the frame the raster components (Slippy, Mapbox, Google and Cesium Raster) make for the same boundary, so their
// Image can be draped on it (or any image, with its Image Frame).
//
// Inputs: 0 Boundary, 1 Zoom Level, 2 Folder, 3 key or token (only for a service that needs one), then Image, Image Frame, Run.

using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Heron.Utilities.Google3DTiles;
using OSGeo.GDAL;
using Rhino;
using Rhino.Geometry;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Heron
{
    public abstract class TileTopoComponent : HeronComponent, IUsesHeronSrs
    {
        protected TileTopoComponent(string name, string nickname, string description)
          : base(name, nickname, description, "GIS API")
        {
            _jobs = new BackgroundJobs<TopoResult>(this);
        }

        /// <summary>The service: where its tiles are and how to read them.  Must not depend on the component's own fields.</summary>
        protected abstract TopoService Service { get; }

        /// <summary>Adds the key or token input, for a service with a KeyVariable.</summary>
        protected virtual void RegisterCredentialInput(GH_InputParamManager p) { }

        // Input positions: the key input is only there for a service that needs one
        private const int InBoundary = 0, InZoom = 1, InFolder = 2;
        private int InKey => Service.KeyVariable != null ? 3 : -1;
        private int InImage => Service.KeyVariable != null ? 4 : 3;
        private int InFrame => InImage + 1;
        private int InRun => InImage + 2;

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddCurveParameter("Boundary", "boundary", "Boundary in model coordinates.  Only its bounding rectangle is used.  " +
                "Several boundaries give one mesh each.", GH_ParamAccess.item);
            p.AddIntegerParameter("Zoom Level", "zoom", "Tile zoom level, up to " + Service.MaxZoom + ".  Each level doubles the detail: " +
                "about 4.8 m between points at 14 and 2.4 m at 15 (at the equator; closer toward the poles).  " + Service.ZoomNote,
                GH_ParamAccess.item, Math.Min(14, Service.MaxZoom));
            p.AddTextParameter("Folder", "folder", "Parent folder for the downloaded tiles.  They go in its " + Service.CacheFolder + " subfolder.  " +
                "Default: HeronCache in the system temp folder.", GH_ParamAccess.item, HeronCache.Root);
            if (Service.KeyVariable != null) RegisterCredentialInput(p);
            p.AddTextParameter("Image", "image", "Optional image file to drape on the mesh in the preview and when baked, such as the Image " +
                "output of Mapbox Raster or Slippy Raster.", GH_ParamAccess.item);
            p.AddCurveParameter("Image Frame", "imageFrame", "Optional rectangle the image covers, such as the Image Frame output of a raster " +
                "component.  Without it, the frame Mapbox Raster, Slippy Raster and the other raster components make for the same boundary " +
                "is used, so their images line up.", GH_ParamAccess.item);
            p.AddBooleanParameter("Run", "run", "Download the tiles and build the mesh.", GH_ParamAccess.item, false);
            p[InImage].Optional = true;
            p[InFrame].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("Info", "info", "Status messages.", GH_ParamAccess.list);
            p.AddMeshParameter("Mesh", "mesh", "The terrain within the boundary's rectangle, with texture coordinates placing an image " +
                "from a raster component for the same boundary (or the Image Frame given) on it.", GH_ParamAccess.item);
            p.AddTextParameter("Attribution", "attribution", "Credits the service and its data ask for, to show with the model.", GH_ParamAccess.item);
        }

        // ---- Background jobs, one per boundary ----

        private sealed class TopoResult
        {
            public Mesh Mesh;
            public List<string> Info = new List<string>();
            public string Attribution;
            public string HeightWarning;
            public string Error;
        }

        private readonly BackgroundJobs<TopoResult> _jobs;
        private bool _anyError;
        private readonly DrapedImage _drape = new DrapedImage();

        protected override void BeforeSolveInstance()
        {
            _anyError = false;
            _drape.Clear();
            _jobs.BeginSolve();
            base.BeforeSolveInstance();
        }

        protected override void AfterSolveInstance()
        {
            _jobs.EndSolve();
            if (_jobs.Count == 0) Message = "";
            else if (!_jobs.AllDone) Message = _jobs.ProgressMessage();
            else Message = _anyError ? "Error" : Service.Name;
            base.AfterSolveInstance();
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            _jobs.CancelAll();
            base.RemovedFromDocument(document);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            Curve boundary = null, frameInput = null;
            int zoom = 14;
            string folder = "", token = "", image = null;
            bool run = false;
            DA.GetData(InBoundary, ref boundary);
            DA.GetData(InZoom, ref zoom);
            DA.GetData(InFolder, ref folder);
            if (InKey >= 0) DA.GetData(InKey, ref token);
            DA.GetData(InImage, ref image);
            DA.GetData(InFrame, ref frameInput);
            DA.GetData(InRun, ref run);
            if (!run) return; // no job asked for: AfterSolveInstance cancels any running one

            var service = Service;
            token = (token ?? "").Trim();
            if (service.KeyVariable != null)
            {
                if (token.Length == 0) token = HeronHttp.EnvironmentValue(service.KeyVariable) ?? "";
                if (token.Length == 0)
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Error, service.Name + " needs a key or token, in the input or the " + service.KeyVariable + " environment variable.");
                    return;
                }
            }
            if (boundary == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Boundary is required."); return; }
            if (zoom < 0) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Zoom Level must be 0 or more."); return; }
            if (zoom > service.MaxZoom)
            {
                // Deeper than the service goes: use its deepest level instead (a warning, not an error, so the mesh still comes)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, service.Name + " go" + (service.Name.EndsWith("s") ? "" : "es") + " down to zoom " +
                    service.MaxZoom + ", so zoom " + service.MaxZoom + " was used instead of " + zoom + ".");
                zoom = service.MaxZoom;
            }
            var doc = RhinoDoc.ActiveDoc;
            if (doc?.EarthAnchorPoint == null || !doc.EarthAnchorPoint.EarthLocationIsSet())
            { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "EarthAnchorPoint not set."); return; }
            folder = HeronCache.Folder(folder, service.CacheFolder, out string folderWarning);
            if (folderWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, folderWarning);

            // The boundary as longitude and latitude, and the step from the Heron SRS into the model (UI thread only).
            GeoUtils.SetSpatialReferences();
            var aoi = GeoUtils.GetAoiBoundingPolyline(boundary);
            if (aoi == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Invalid boundary."); return; }
            // Where an image goes without an Image Frame: the frame Mapbox Raster, Slippy Raster and the other raster
            // components make for the same boundary (see ImageFrame.cs), so their images line up.
            // With a turned north this frame is turned and larger than the boundary.
            var boundaryFrame = ImageFrame.ForBoundary(aoi, out _);
            // The terrain itself is cut to the boundary's own rectangle. An image in the frame always covers all of it.
            var cutTo = ImageFrame.BoundaryRectangle(aoi);
            var wgs = GeoUtils.AoiToWgs(boundaryFrame);
            var req = new TopoRequest
            {
                Service = service, Token = token, Zoom = zoom, Folder = folder,
                West = wgs.minLon, South = wgs.minLat, East = wgs.maxLon, North = wgs.maxLat,
                HeronSrs = HeronSRS.Instance.SRS, VerticalDatum = HeronSRS.Instance.VerticalDatum,
                ToModel = GeoUtils._heronSrsToModelTransform, HeightUnits = GeoUtils._heightUnits,
                Trim = cutTo
            };

            // Everything that changes the result: inputs, and where the model sits on the Earth.
            var eap = doc.EarthAnchorPoint;
            string key = string.Join("|", service.Name, zoom, folder, token.GetHashCode(), F(req.West), F(req.South), F(req.East), F(req.North),
                F(eap.EarthBasepointLatitude), F(eap.EarthBasepointLongitude), F(eap.EarthBasepointElevation), eap.ModelBasePoint, eap.ModelNorth, doc.ModelUnitSystem, HeronSRS.Instance.Text,
                // With a turned north, two boundaries can have the same frame, so the boundary counts too
                F(cutTo[0].X), F(cutTo[0].Y), F(cutTo[2].X), F(cutTo[2].Y));

            bool done = _jobs.Get(key, (ct, progress) => Build(req, progress, ct),
                ex => { var r = new TopoResult { Error = ex.Message }; r.Info.Add("Error: " + ex.Message); return r; },
                out TopoResult result, out string progressText);

            if (!done)
            {
                DA.SetDataList(0, new[] { "Loading in the background: " + progressText });
                return;
            }
            DA.SetData(2, result.Attribution ?? service.Credit(Enumerable.Empty<string>()));
            if (result.Error != null)
            {
                _anyError = true;
                DA.SetDataList(0, result.Info);
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, result.Error);
                return;
            }
            if (result.HeightWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, result.HeightWarning);

            // A copy for each solve, so a new Image or Image Frame never changes the job's own mesh.
            var mesh = result.Mesh.DuplicateMesh();
            Polyline frame = boundaryFrame;
            if (frameInput != null)
            {
                frame = ImageFrame.FromCurve(frameInput);
                if (frame == null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Image Frame must be a rectangle (four corners).");
            }
            string imageWarning = _drape.Add(mesh, frame, image);
            if (imageWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, imageWarning);

            DA.SetDataList(0, result.Info);
            DA.SetData(1, mesh);
        }

        private sealed class TopoRequest
        {
            public TopoService Service;
            public string Token, Folder, HeronSrs;
            public int Zoom, VerticalDatum;
            public double West, South, East, North, HeightUnits;
            public Transform ToModel;
            /// <summary>The rectangle in the model to cut the mesh to.</summary>
            public Polyline Trim;
        }

        private const int TileSize = 512;
        private const int MaxTiles = 400; // 20 x 20 tiles, about 10,000 points square

        // ---- The service ----

        /// <summary>A tile service of heights: where its tiles are, and how to read a height from one.</summary>
        protected sealed class TopoService
        {
            /// <summary>Shown under the component when done, e.g. "Mapbox Terrain-RGB".</summary>
            public string Name;
            /// <summary>Subfolder of the Heron cache, e.g. "MapboxTopo"; the tiles go in its "tiles" folder.</summary>
            public string CacheFolder;
            /// <summary>The tiles' file type, for the cached file names.</summary>
            public string Extension;
            /// <summary>Environment variable with the key or token, or null for a service that needs none (then there's no key input).</summary>
            public string KeyVariable;
            public int MaxZoom = 15;
            /// <summary>Added to the Zoom Level description: how detailed the service's data really is.</summary>
            public string ZoomNote = "";
            /// <summary>Zoom, x, y and key to the tile's address.</summary>
            public Func<int, int, int, string, string> Url;
            /// <summary>A response header naming the data each tile was made from, kept beside the cached tile, or null.</summary>
            public string SourcesHeader;
            /// <summary>Reads one tile into heights in meters, TileSize x TileSize, row by row from the top.  NaN where there's none.</summary>
            public Func<Dataset, float[]> Read;
            /// <summary>The vertical datum of a tile's heights, from the sources it names (null if it names none).</summary>
            public Func<string, int> Datum;
            /// <summary>The credits, from the sources the tiles named (none for a service without SourcesHeader).</summary>
            public Func<IEnumerable<string>, string> Credit;
        }

        /// <summary>Heights from a GeoTIFF tile: one band of numbers in meters (AWS Terrain Tiles).</summary>
        protected static float[] ReadGeoTiff(Dataset tile)
        {
            var heights = new float[TileSize * TileSize];
            var band = tile.GetRasterBand(1);
            band.ReadRaster(0, 0, tile.RasterXSize, tile.RasterYSize, heights, TileSize, TileSize, 0, 0);
            band.GetNoDataValue(out double noData, out int hasNoData);
            for (int i = 0; i < heights.Length; i++)
                if ((hasNoData == 1 && heights[i] == noData) || heights[i] < -12000) heights[i] = float.NaN;
            return heights;
        }

        /// <summary>
        /// Heights from a Terrain-RGB tile (Mapbox), where each height is in a pixel's color:
        /// -10000 + (R * 65536 + G * 256 + B) * 0.1 meters.
        /// </summary>
        protected static float[] ReadTerrainRgb(Dataset tile)
        {
            if (tile.RasterCount < 3) return null;
            var rgb = new byte[3][];
            for (int b = 0; b < 3; b++)
            {
                rgb[b] = new byte[TileSize * TileSize];
                tile.GetRasterBand(b + 1).ReadRaster(0, 0, tile.RasterXSize, tile.RasterYSize, rgb[b], TileSize, TileSize, 0, 0);
            }
            var heights = new float[TileSize * TileSize];
            for (int i = 0; i < heights.Length; i++) heights[i] = (float)(-10000 + (rgb[0][i] * 65536 + rgb[1][i] * 256 + rgb[2][i]) * 0.1);
            return heights;
        }

        // ---- The background work ----

        /// <summary>
        /// The background work for one boundary: download the tiles (six at a time, kept on disk), read their heights side by
        /// side, and turn the pixels inside the boundary's rectangle into a mesh.  No Rhino document is used here.
        /// </summary>
        private static TopoResult Build(TopoRequest req, Action<string> progress, CancellationToken ct)
        {
            var res = new TopoResult();
            var service = req.Service;
            int z = req.Zoom;

            // 1. The pixels that cover the boundary, counted from the map's top left corner, and the tiles they are in.  A pixel's
            // height is at its center, half a pixel in, so there is one more pixel on each side: the mesh then always reaches past
            // the boundary, and is cut to it at the end.
            var nw = Convert.DegToNumPixel(req.North, req.West, z);
            var se = Convert.DegToNumPixel(req.South, req.East, z);
            long last = (long)TileSize * (1 << z) - 1;
            long Pixel(double tileNumber, int margin) => Math.Max(0, Math.Min(last, (long)Math.Floor(tileNumber * TileSize - 0.5) + margin));
            long left = Pixel(nw[0], -1), top = Pixel(nw[1], -1), right = Pixel(se[0], 2), bottom = Pixel(se[1], 2);
            int x0 = (int)(left / TileSize), y0 = (int)(top / TileSize);
            int x1 = (int)(right / TileSize), y1 = (int)(bottom / TileSize);
            int nx = x1 - x0 + 1, ny = y1 - y0 + 1;
            if (nx * ny > MaxTiles) throw new Exception($"{nx * ny} tiles needed at zoom {z}, more than {MaxTiles}. Use a smaller boundary or a lower zoom.");

            string tileFolder = Path.Combine(req.Folder, "tiles", z.ToString());
            Directory.CreateDirectory(tileFolder);
            var files = new ConcurrentDictionary<(int, int), string>();
            var sources = new ConcurrentDictionary<(int, int), string>();
            int downloaded = 0, fromDisk = 0, done = 0;
            var tiles = new List<(int X, int Y)>();
            for (int y = y0; y <= y1; y++) for (int x = x0; x <= x1; x++) tiles.Add((x, y));
            Parallel.ForEach(tiles, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, t =>
            {
                string path = Path.Combine(tileFolder, t.X + "_" + t.Y + "." + service.Extension);
                string srcPath = path + ".src"; // the data the tile was made from, as the server named it
                // A file that isn't an image, such as a web page kept by an earlier version, is downloaded again
                if (File.Exists(path) && WebErrors.ImageProblem(path) == null) Interlocked.Increment(ref fromDisk);
                else
                {
                    // Saved under another name first, so a broken download never looks like a cached tile.
                    string part = path + ".part";
                    string url = service.Url(z, t.X, t.Y, req.Token);
                    if (service.SourcesHeader != null)
                    {
                        string named = HeronHttp.DownloadTileWithHeader(url, part, service.SourcesHeader, WebErrors.ImageProblem);
                        File.WriteAllText(srcPath, named ?? "");
                    }
                    else HeronHttp.DownloadTile(url, part, null, WebErrors.ImageProblem);
                    File.Copy(part, path, true);
                    File.Delete(part);
                    Interlocked.Increment(ref downloaded);
                }
                files[(t.X, t.Y)] = path;
                if (File.Exists(srcPath)) sources[(t.X, t.Y)] = File.ReadAllText(srcPath);
                int d = Interlocked.Increment(ref done);
                if (d % 4 == 0) progress?.Invoke($"Tiles {d} of {tiles.Count}");
            });
            ct.ThrowIfCancellationRequested();
            res.Info.Add($"Tiles: {tiles.Count} at zoom {z} ({nx} x {ny}) from {service.Name}; from disk cache: {fromDisk}, downloaded: {downloaded}");

            // 2. The heights of all the tiles' pixels, side by side, and each tile's vertical datum.
            progress?.Invoke("Reading tiles");
            Heron.GdalConfiguration.Configure();
            int w = nx * TileSize, h = ny * TileSize;
            var grid = new float[w * h];
            for (int i = 0; i < grid.Length; i++) grid[i] = float.NaN;
            var tileDatum = new int[nx, ny];
            foreach (var kv in files)
            {
                int tx = kv.Key.Item1 - x0, ty = kv.Key.Item2 - y0;
                sources.TryGetValue(kv.Key, out string named);
                tileDatum[tx, ty] = service.Datum(named);
                using (var tile = Gdal.Open(kv.Value, Access.GA_ReadOnly))
                {
                    var heights = tile == null ? null : service.Read(tile);
                    if (heights == null) continue;
                    for (int row = 0; row < TileSize; row++)
                        Array.Copy(heights, row * TileSize, grid, (ty * TileSize + row) * w + tx * TileSize, TileSize);
                }
            }
            ct.ThrowIfCancellationRequested();

            // 3. The mesh: one vertex per pixel.
            progress?.Invoke("Building mesh");
            int c0 = (int)(left - (long)x0 * TileSize), r0 = (int)(top - (long)y0 * TileSize);
            int c1 = (int)(right - (long)x0 * TileSize), r1 = (int)(bottom - (long)y0 * TileSize);
            int cols = c1 - c0 + 1, rows = r1 - r0 + 1;
            int n = cols * rows;
            var lon = new double[n]; var lat = new double[n]; var hz = new double[n];
            var datumOf = new int[n];
            int missing = 0;
            for (int c = 0; c < cols; c++)
                for (int r = 0; r < rows; r++)
                {
                    int i = c * rows + r, px = c0 + c, py = r0 + r;
                    // The pixel's center, in tile numbers, then longitude and latitude
                    var ll = Convert.NumToDegPixel(x0 + (px + 0.5) / TileSize, y0 + (py + 0.5) / TileSize, z);
                    lat[i] = ll[0]; lon[i] = ll[1];
                    float v = grid[py * w + px];
                    if (float.IsNaN(v)) { v = 0; missing++; } // a hole in the data: kept at 0 so the mesh stays whole
                    hz[i] = v;
                    datumOf[i] = tileDatum[px / TileSize, py / TileSize];
                }
            if (missing > 0) res.Info.Add($"{missing} points had no height in the data and were put at 0");

            using (var wgsSrs = new OSGeo.OSR.SpatialReference(""))
            using (var heronSrs = new OSGeo.OSR.SpatialReference(""))
            {
                wgsSrs.SetWellKnownGeogCS("WGS84");
                wgsSrs.SetAxisMappingStrategy(OSGeo.OSR.AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
                heronSrs.SetFromUserInput(req.HeronSrs);

                // Heights into the vertical datum set in Set SRS (see VerticalDatums.cs), each tile from its own datum: the
                // points are converted in groups, one for each datum the tiles use.
                foreach (int datum in datumOf.Distinct())
                {
                    var idx = Enumerable.Range(0, n).Where(i => datumOf[i] == datum).ToArray();
                    string note;
                    if (datum == req.VerticalDatum) note = $"Heights: {VerticalDatums.Name(datum)}, as in the data and as set in Set SRS";
                    else
                    {
                        var gx = idx.Select(i => lon[i]).ToArray(); var gy = idx.Select(i => lat[i]).ToArray(); var gz = idx.Select(i => hz[i]).ToArray();
                        using (var heights = new HeightConverter(wgsSrs, datum, 1, req.VerticalDatum))
                        {
                            heights.Convert(gx, gy, gz, idx.Length);
                            note = heights.Describe(out string warning).Replace("the file's", "the data's").Replace("Vertical datum:", "Heights:");
                            if (warning != null && res.HeightWarning == null) res.HeightWarning = warning;
                        }
                        for (int k = 0; k < idx.Length; k++) hz[idx[k]] = gz[k];
                    }
                    res.Info.Add(note + (datumOf.Distinct().Count() > 1 ? $" ({idx.Length} points)" : ""));
                }

                // Into the Heron SRS (heights in its units, as the step into the model expects), then into the model.
                using (var toHeron = new OSGeo.OSR.CoordinateTransformation(wgsSrs, heronSrs))
                {
                    var x = (double[])lon.Clone(); var y = (double[])lat.Clone(); var zz = new double[n];
                    toHeron.TransformPoints(n, x, y, zz);
                    var verts = new Point3d[n];
                    for (int i = 0; i < n; i++)
                    {
                        var pt = new Point3d(x[i], y[i], hz[i] / req.HeightUnits);
                        pt.Transform(req.ToModel);
                        verts[i] = pt;
                    }
                    ct.ThrowIfCancellationRequested();

                    // 4. Cut to the boundary's rectangle.  The pixels line up with the map tiles, not with the Heron SRS, so in UTM
                    // for example the mesh is turned a little and its edges stick out past the boundary.  An image only covers the
                    // boundary, and Rhino repeats an image outside the area it covers.  Only the faces along the edge are cut; the
                    // points inside stay where they are, with the heights from the data (see RectangleCut.cs).
                    var mesh = RectangleCut.Cut(verts, cols, rows, req.Trim);
                    if (mesh == null) throw new Exception("There is no terrain inside the boundary.");
                    mesh.Normals.ComputeNormals();
                    res.Mesh = mesh;
                }
            }
            res.Info.Add($"Mesh: {res.Mesh.Vertices.Count:N0} points, cut to the boundary's rectangle");
            if (sources.Count > 0)
                res.Info.Add("Data: " + string.Join(", ", sources.Values.SelectMany(t => t.Split(',')).Select(t => t.Trim()).Where(t => t.Length > 0).Distinct()));
            res.Attribution = service.Credit(sources.Values);
            VerticalDatums.Describe(0.5 * (req.West + req.East), 0.5 * (req.South + req.North), out string w2);
            if (res.HeightWarning == null) res.HeightWarning = w2;
            return res;
        }

        // ---- Draped image: textured preview and bake (only when an Image is given; otherwise Grasshopper's own preview) ----

        public override void DrawViewportMeshes(IGH_PreviewArgs args)
        {
            if (!_drape.Any) { base.DrawViewportMeshes(args); return; }
            if (Hidden || Locked) return;
            _drape.Draw(args);
        }

        public override void BakeGeometry(RhinoDoc doc, Rhino.DocObjects.ObjectAttributes att, List<Guid> obj_ids)
        {
            if (!_drape.Any) { base.BakeGeometry(doc, att, obj_ids); return; }
            if (doc == null || obj_ids == null) return;
            _drape.Bake(doc, att, obj_ids);
        }

        private static string F(double d) => d.ToString("0.#######", CultureInfo.InvariantCulture);

    }
}
