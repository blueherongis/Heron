// Cesium Topography AOI component (AOI = area of interest: the same detail everywhere in the boundary): terrain from
// Cesium ion, such as Cesium World Terrain (asset 1), as meshes placed with the EarthAnchorPoint.
// (Called Cesium Terrain AOI before; the class name changed, the GUID didn't, so definitions made with it still open.)
// The work (picking tiles, downloading, building meshes) is in Cesium/CesiumTerrain.cs. This file reads the inputs,
// runs that work in the background so the canvas stays responsive, and sets the outputs when it is done.
//
// Background work: one job per boundary (or tree branch), kept by BackgroundJobs (see BackgroundJobs.cs). Each run
// of SolveInstance makes a key from its inputs and outputs that job's result, or its progress while it runs.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Heron.Utilities.Google3DTiles;
using Rhino.Geometry;
using SysEnv = System.Environment;

namespace Heron
{
    public class CesiumTopographyAoi : HeronComponent, IUsesHeronSrs
    {
        public CesiumTopographyAoi()
          : this("Cesium Topography AOI", "CesiumTopoAOI",
                 "Download Cesium ion terrain within a boundary, such as Cesium World Terrain (1), at one level of detail, " +
                 "and import it as meshes placed with the EarthAnchorPoint, one per tile.  Downloads run in the background.  " +
                 "Heights match the Cesium and Google 3D Tiles components.  Requires a Cesium ion token.")
        { }

        /// <summary>For components built on this one (Cesium Topography POI), with their own name and description.</summary>
        protected CesiumTopographyAoi(string name, string nickname, string description)
          : base(name, nickname, description, "GIS API")
        {
            _jobs = new BackgroundJobs<TerrainResult>(this);
        }

        public override Guid ComponentGuid => new Guid("9002864d-1d52-48ba-bd1b-1e3997cc506f");
        public override GH_Exposure Exposure => GH_Exposure.tertiary;
        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_cesium_topography_aoi;

        // Input positions, moved by the POI version, which has more inputs.
        protected virtual int InBoundary => 0;
        protected virtual int InLevel => 1;
        protected virtual int InAssetId => 2;
        protected virtual int InSkirts => 3;
        protected virtual int InImage => 4;
        protected virtual int InFrame => 5;
        protected virtual int InFolder => 6;
        protected virtual int InToken => 7;
        protected virtual int InRun => 8;

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddCurveParameter("Boundary", "boundary", "Boundary (closed, planar) in model coordinates.  The terrain is trimmed to it, seen from above.  " +
                "Several boundaries give a branch of meshes each.", GH_ParamAccess.item);
            p.AddIntegerParameter("Level of Detail", "LOD", "Tile level, 0 to about 19.  Each level doubles the detail: tiles are about 500 m wide at 15 " +
                "and 250 m at 16 (in mid latitudes).  Where a level isn't available, the nearest coarser one is used.", GH_ParamAccess.item);
            RegisterCommonInputs(p);
        }

        /// <summary>The inputs both versions have, after their own: Asset ID, Skirts, Image, Image Frame, Cache Folder, Token, Run.</summary>
        protected void RegisterCommonInputs(GH_InputParamManager p)
        {
            p.AddIntegerParameter("Asset ID", "assetId", "Cesium ion asset ID of a terrain asset.  1 is Cesium World Terrain.  " +
                "Use Cesium ion Assets to list the assets in your account.", GH_ParamAccess.item, 1);
            p.AddBooleanParameter("Skirts", "skirts", "Add a short wall hanging down from each tile edge, which hides the thin cracks " +
                "where tiles of different detail meet.", GH_ParamAccess.item, true);
            p.AddTextParameter("Image", "image", "Optional image file to drape on the terrain in the preview and when baked, " +
                "such as the Image output of Cesium Raster, Google Raster or Slippy Raster.", GH_ParamAccess.item);
            p.AddCurveParameter("Image Frame", "imageFrame", "Optional rectangle the image covers, such as the Image Frame output of a raster component.  " +
                "Without it, the frame Cesium Raster would make for the same boundary is used.", GH_ParamAccess.item);
            p[p.ParamCount - 2].Optional = true;
            p[p.ParamCount - 1].Optional = true;
            p.AddTextParameter("Cache Folder", "folder", "Parent folder for downloaded tiles; they go in its CesiumTopography subfolder.  " +
                "Default: HeronCache in the system temp folder.", GH_ParamAccess.item, HeronCache.Root);
            p.AddTextParameter("Cesium ion Token", "token", "Cesium ion access token, from ion.cesium.com > Access Tokens.  " +
                "Or set an environment variable '" + CesiumIon.TokenVariable + "' with your token.", GH_ParamAccess.item, "");
            p.AddBooleanParameter("Run", "run", "Download and import the terrain.", GH_ParamAccess.item, false);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("Info", "info", "Status messages.", GH_ParamAccess.list);
            p.AddMeshParameter("Meshes", "meshes", "Terrain meshes, one per tile, placed with the EarthAnchorPoint.  " +
                "Texture coordinates place an image by the Image Frame (or the boundary's frame), " +
                "so an image from a raster component lines up when mapped or rendered.", GH_ParamAccess.list);
            p.AddTextParameter("Tiles", "tiles", "Tile of each mesh, as level/x/y.", GH_ParamAccess.list);
            p.AddTextParameter("Attribution", "attribution", "Credits for the terrain from Cesium ion, to show with the model.", GH_ParamAccess.item);
        }

        // ---- Background jobs, one per boundary ----
        private readonly BackgroundJobs<TerrainResult> _jobs;
        private bool _anyError;

        protected override void BeforeSolveInstance()
        {
            _anyError = false;
            _previewMeshes.Clear(); _previewMats.Clear();
            _jobs.BeginSolve();
            base.BeforeSolveInstance();
        }

        protected override void AfterSolveInstance()
        {
            _jobs.EndSolve();
            // Under the component: the asset's name once everything is done, progress while not.
            if (_jobs.Count == 0) Message = "";
            else if (!_jobs.AllDone) Message = _jobs.ProgressMessage();
            else Message = _anyError ? "Error" : string.Join(", ", _jobs.Results.Select(r => r.Name).Where(n => !string.IsNullOrEmpty(n)).Distinct());
            base.AfterSolveInstance();
        }

        /// <summary>Reads the POI version's extra inputs into the request. False (with an error) if they are missing.</summary>
        protected virtual bool ReadExtraInputs(IGH_DataAccess da, TerrainRequest req, out string error) { error = null; return true; }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            Curve boundary = null;
            int level = -1, assetId = 1;
            bool skirts = true, run = false;
            string folder = "", token = "";
            DA.GetData(InBoundary, ref boundary);
            DA.GetData(InLevel, ref level);
            DA.GetData(InAssetId, ref assetId);
            DA.GetData(InSkirts, ref skirts);
            string image = null;
            Curve frameInput = null;
            DA.GetData(InImage, ref image);
            DA.GetData(InFrame, ref frameInput);
            DA.GetData(InFolder, ref folder);
            DA.GetData(InToken, ref token);
            DA.GetData(InRun, ref run);

            if (!run) return; // no job asked for: AfterSolveInstance cancels any running one
            if (level < 0) { AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Set a Level of Detail."); return; }

            token = CesiumIon.Token(token);
            if (token == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "A Cesium ion token is required, in the input or the " + CesiumIon.TokenVariable + " environment variable."); return; }
            if (boundary == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Boundary is required."); return; }
            var doc = Rhino.RhinoDoc.ActiveDoc;
            if (doc?.EarthAnchorPoint == null || !doc.EarthAnchorPoint.EarthLocationIsSet())
            { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "EarthAnchorPoint not set."); return; }
            folder = HeronCache.Folder(folder, "CesiumTopography", out string folderWarning);
            if (folderWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, folderWarning);

            // The boundary as longitude/latitude, and the coordinate setup (Heron SRS, EarthAnchorPoint) for the meshes.
            GeoUtils.SetSpatialReferences();
            var aoi = GeoUtils.GetAoiBoundingPolyline(boundary);
            if (aoi == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Invalid boundary."); return; }
            var wgs = GeoUtils.AoiToWgs(aoi);
            // The boundary as a polyline, to trim the terrain to (a curved boundary is followed closely).
            var trim = BoundaryPolyline(boundary, doc.ModelAbsoluteTolerance);
            if (trim == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Boundary must be a closed curve."); return; }
            var trimBox = trim.GetBoundingBox(true);
            double tol = doc.ModelAbsoluteTolerance;
            // Where an image goes on the terrain: the Image Frame given, or the frame a raster component makes for this boundary.
            var frame = frameInput != null ? ImageFrame.FromCurve(frameInput) : ImageFrame.ForBoundary(aoi, out _);
            if (frame == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Image Frame must be a rectangle (four corners)."); return; }
            var req = new TerrainRequest
            {
                Token = token, AssetId = assetId, CacheFolder = folder, MaxLevel = level, Skirts = skirts,
                West = wgs.minLon, South = wgs.minLat, East = wgs.maxLon, North = wgs.maxLat
            };
            if (!ReadExtraInputs(DA, req, out string error)) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, error); return; }

            // Everything that changes the result: inputs, and where the model sits on the Earth.
            var eap = doc.EarthAnchorPoint;
            string key = string.Join("|", assetId, level, skirts, folder, token.GetHashCode(),
                F(req.West), F(req.South), F(req.East), F(req.North), F(eap.EarthBasepointLatitude), F(eap.EarthBasepointLongitude),
                F(eap.EarthBasepointElevation), eap.ModelBasePoint, eap.ModelNorth, doc.ModelUnitSystem, HeronSRS.Instance.Text,
                req.Pois == null ? "" : string.Join(";", req.Pois.Select(p => F(p.Lon) + "," + F(p.Lat) + "," + F(p.H))), F(req.MaxSse), F(req.K),
                string.Join(";", trim.ToPolyline().Select(p => F(p.X) + "," + F(p.Y)))); // the boundary's shape, for trimming

            // This boundary's job: its result when done, its progress while it runs, started if new.
            bool done = _jobs.Get(key,
                (ct, progress) =>
                {
                    // The orienter copies the coordinate setup when made; it was made below, on the UI thread.
                    try
                    {
                        var res = CesiumTerrain.Run(req, progress, ct);
                        res.Name = CesiumIon.AssetName(token, assetId) ?? "Cesium ion asset " + assetId;
                        TrimToBoundary(res, trim, trimBox, tol, progress, ct);
                        return res;
                    }
                    finally { req.Orienter.Dispose(); }
                },
                ex => { var r = new TerrainResult { Error = ex.Message, Name = "Error" }; r.Info.Add("Error: " + ex.Message); return r; },
                out TerrainResult result, out string progressText, () => req.Orienter = new TileOrienter());

            if (!done)
            {
                DA.SetDataList(0, new[] { "Loading in the background: " + progressText });
                return;
            }
            if (result.Error != null) { _anyError = true; AddRuntimeMessage(GH_RuntimeMessageLevel.Error, result.Error); }
            // Texture coordinates from the frame (quick, so done on every solve: a new frame doesn't download again).
            foreach (var m in result.Meshes) ImageFrame.MapTexture(m, frame);
            if (!string.IsNullOrWhiteSpace(image))
            {
                if (!System.IO.File.Exists(image)) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Image " + image + " not found.");
                else
                {
                    var dm = new Rhino.Display.DisplayMaterial(System.Drawing.Color.White);
                    dm.SetBitmapTexture(image, true);
                    var mat = new GH_Material(dm);
                    TilePreview.RegisterTexture(mat, image);
                    foreach (var m in result.Meshes) { _previewMeshes.Add(m); _previewMats.Add(mat); }
                }
            }
            // What the heights are (EGM2008, or NAVD88 from Set SRS), with a warning outside the NAVD88 grids
            string heights = VerticalDatums.Describe(out string heightWarning);
            DA.SetDataList(0, result.Info.Concat(new[] { heights }));
            if (heightWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, heightWarning);
            DA.SetDataList(1, result.Meshes);
            DA.SetDataList(2, result.Tiles);
            DA.SetData(3, result.Attribution);
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            _jobs.CancelAll();
            base.RemovedFromDocument(document);
        }

        /// <summary>The boundary as a closed polyline (curves are divided finely), or null if it isn't closed.</summary>
        private static PolylineCurve BoundaryPolyline(Curve boundary, double tol)
        {
            if (boundary == null || !boundary.IsClosed) return null;
            if (boundary.TryGetPolyline(out Polyline pl)) return new PolylineCurve(pl);
            // Divided every 2 degrees of turn at most (a circle gets 180 sides), which keeps the cut quick.
            return boundary.ToPolyline(0, 0, Math.PI / 90, 0, 0, tol, 0, 0, true);
        }

        /// <summary>
        /// Trims the meshes to the boundary, in the background (see ImageFrame.Trim). Tiles wholly inside are left as
        /// they are, so only those along the edge are cut; tiles wholly outside are dropped with their names.
        /// </summary>
        private static void TrimToBoundary(TerrainResult res, PolylineCurve trim, BoundingBox trimBox, double tol, Action<string> progress, CancellationToken ct)
        {
            if (res.Error != null || res.Meshes.Count == 0) return;
            progress?.Invoke("Trimming to the boundary");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            // Tiles are trimmed in parallel, each on its own thread; the order of the outputs is kept.
            var trimmed = new Mesh[res.Meshes.Count];
            System.Threading.Tasks.Parallel.For(0, res.Meshes.Count, new System.Threading.Tasks.ParallelOptions { CancellationToken = ct },
                i => trimmed[i] = ImageFrame.Trim(res.Meshes[i], trim, trimBox, tol));
            var meshes = new List<Mesh>(); var tiles = new List<string>();
            int cut = 0;
            for (int i = 0; i < trimmed.Length; i++)
            {
                if (trimmed[i] == null) continue;
                if (!ReferenceEquals(trimmed[i], res.Meshes[i])) cut++;
                meshes.Add(trimmed[i]); tiles.Add(res.Tiles[i]);
            }
            res.Info.Add($"Trimmed to the boundary: {cut} tiles cut, {res.Meshes.Count - meshes.Count} outside dropped ({sw.Elapsed.TotalSeconds:0.00} s)");
            res.Meshes = meshes; res.Tiles = tiles;
        }

        // ---- Draped image: textured preview and bake (only when an Image is given; otherwise Grasshopper's own preview) ----

        private readonly List<Mesh> _previewMeshes = new List<Mesh>();
        private readonly List<GH_Material> _previewMats = new List<GH_Material>();

        public override void DrawViewportMeshes(IGH_PreviewArgs args)
        {
            if (_previewMeshes.Count == 0) { base.DrawViewportMeshes(args); return; }
            if (Hidden || Locked) return;
            TilePreview.Draw(args, _previewMeshes, _previewMats);
        }

        public override void BakeGeometry(Rhino.RhinoDoc doc, Rhino.DocObjects.ObjectAttributes att, List<Guid> obj_ids)
        {
            if (_previewMeshes.Count == 0) { base.BakeGeometry(doc, att, obj_ids); return; }
            if (doc == null || obj_ids == null) return;
            TilePreview.Bake(doc, att ?? doc.CreateDefaultAttributes(), obj_ids, _previewMeshes, _previewMats);
        }

        private static string F(double d) => d.ToString("0.#######", CultureInfo.InvariantCulture);
    }
}
