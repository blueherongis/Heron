// Cesium Point Cloud component: the points of a Cesium ion point cloud asset (Melbourne, 43978, or your own LAS and LAZ
// uploads) within a boundary, as a colored point cloud placed with the EarthAnchorPoint.
// The work (picking tiles, downloading, reading points) is in Cesium/CesiumPointCloud.cs and Cesium/Pnts.cs. This file
// reads the inputs, runs that work in the background, one job per boundary (see BackgroundJobs.cs), and sets the outputs.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using Heron.Utilities.Google3DTiles;
using Rhino.Geometry;

namespace Heron
{
    public class CesiumPointCloud3DTiles : HeronComponent, IUsesHeronSrs
    {
        public CesiumPointCloud3DTiles()
          : base("Cesium Point Cloud", "CesiumPointCloud",
                 "Download the points of a Cesium ion point cloud asset within a boundary, such as the Melbourne Point Cloud (43978) " +
                 "or your own uploaded LAS or LAZ files, as a colored point cloud placed with the EarthAnchorPoint.  " +
                 "Downloads run in the background.  Heights match the other Cesium and Google components.  Requires a Cesium ion token.",
                 "GIS API")
        {
            _jobs = new BackgroundJobs<PointCloudResult>(this);
        }

        public override Guid ComponentGuid => new Guid("5b0c4a8e-3f7d-4d2e-9c61-8a4e2f0b7d13");
        public override GH_Exposure Exposure => GH_Exposure.tertiary;
        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_cesium_point_cloud;

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddCurveParameter("Boundary", "boundary", "Boundary (closed, planar) in model coordinates.  Points inside it, seen from above, are kept.  " +
                "Several boundaries give a point cloud each.", GH_ParamAccess.item);
            p.AddIntegerParameter("Level of Detail", "LOD", "Deepest level of the tile tree to use.  Each level adds more points (about four times as many " +
                "as the level above).  A level deeper than the asset has gives all of its points.", GH_ParamAccess.item);
            p.AddIntegerParameter("Asset ID", "assetId", "Cesium ion asset ID of a point cloud asset, for example 43978 for the Melbourne Point Cloud " +
                "(add it to your account from the Asset Depot first).  Use Cesium ion Assets to list the assets in your account.", GH_ParamAccess.item, 43978);
            p.AddBooleanParameter("Sea Level Heights", "seaLevel", "Turn on when the points come in too low (or high) by the height of sea level above the ellipsoid, " +
                "about 4.6 m at Melbourne: the asset was tiled with heights above sea level instead of above the ellipsoid, as with the Melbourne Point Cloud.  " +
                "The points are then placed at the heights the data gives.", GH_ParamAccess.item, false);
            p.AddTextParameter("Cache Folder", "folder", "Parent folder for downloaded tiles; they go in its CesiumPointCloud subfolder.  " +
                "Default: HeronCache in the system temp folder.", GH_ParamAccess.item, HeronCache.Root);
            p.AddTextParameter("Cesium ion Token", "token", "Cesium ion access token, from ion.cesium.com > Access Tokens.  " +
                "Or set an environment variable '" + CesiumIon.TokenVariable + "' with your token.", GH_ParamAccess.item, "");
            p.AddBooleanParameter("Run", "run", "Download and import the points.", GH_ParamAccess.item, false);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("Info", "info", "Status messages.", GH_ParamAccess.list);
            p.AddParameter(new Param_PointCloud(), "Point Cloud", "pointCloud", "The points inside the boundary, with their colors, placed with the EarthAnchorPoint.  " +
                "Where they came from (asset, level of detail, tiles, point count, credits) is in the cloud's user dictionary under '" + DictionaryKey + "'.", GH_ParamAccess.item);
            p.AddTextParameter("Attribution", "attribution", "Credits for the asset from Cesium ion, to show with the model.", GH_ParamAccess.item);
        }

        // ---- Background jobs, one per boundary ----
        private readonly BackgroundJobs<PointCloudResult> _jobs;
        private bool _anyError;

        protected override void BeforeSolveInstance()
        {
            _anyError = false;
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

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            Curve boundary = null;
            int level = -1, assetId = 43978;
            string folder = "", token = "";
            bool run = false;
            DA.GetData(0, ref boundary);
            bool seaLevel = false;
            bool hasLevel = DA.GetData(1, ref level);
            DA.GetData(2, ref assetId);
            DA.GetData(3, ref seaLevel);
            DA.GetData(4, ref folder);
            DA.GetData(5, ref token);
            DA.GetData(6, ref run);
            if (!run) return; // no job asked for: AfterSolveInstance cancels any running one

            token = CesiumIon.Token(token);
            if (token == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "A Cesium ion token is required, in the input or the " + CesiumIon.TokenVariable + " environment variable."); return; }
            if (boundary == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Boundary is required."); return; }
            if (!hasLevel) { AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Set a Level of Detail."); return; }
            if (level < 0) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Level of Detail can't be negative."); return; }
            var doc = Rhino.RhinoDoc.ActiveDoc;
            if (doc?.EarthAnchorPoint == null || !doc.EarthAnchorPoint.EarthLocationIsSet())
            { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "EarthAnchorPoint not set."); return; }
            folder = HeronCache.Folder(folder, "CesiumPointCloud", out string folderWarning);
            if (folderWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, folderWarning);

            // The boundary as longitude/latitude (to pick tiles) and as a polyline in the model (to keep the points inside it).
            GeoUtils.SetSpatialReferences();
            var aoi = GeoUtils.GetAoiBoundingPolyline(boundary);
            if (aoi == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Invalid boundary."); return; }
            var wgs = GeoUtils.AoiToWgs(aoi);
            var outline = Outline(boundary, doc.ModelAbsoluteTolerance) ?? aoi;

            var req = new PointCloudRequest
            {
                Token = token, AssetId = assetId, CacheFolder = folder, MaxLevel = level, Boundary = outline, SeaLevelHeights = seaLevel,
                West = wgs.minLon, South = wgs.minLat, East = wgs.maxLon, North = wgs.maxLat
            };

            // Everything that changes the result: inputs, and where the model sits on the Earth.
            var eap = doc.EarthAnchorPoint;
            string key = string.Join("|", assetId, level, seaLevel, folder, token.GetHashCode(), F(eap.EarthBasepointLatitude), F(eap.EarthBasepointLongitude),
                F(eap.EarthBasepointElevation), eap.ModelBasePoint, eap.ModelNorth, doc.ModelUnitSystem, HeronSRS.Instance.Text, string.Join(";", outline.Select(p => F(p.X) + "," + F(p.Y))));

            bool done = _jobs.Get(key,
                (ct, progress) =>
                {
                    // The orienter copies the coordinate setup when made; it was made below, on the UI thread.
                    try
                    {
                        var res = CesiumPointCloud.Run(req, progress, ct);
                        res.Name = CesiumIon.AssetName(token, assetId) ?? "Cesium ion asset " + assetId;
                        Describe(res, assetId, level, seaLevel);
                        return res;
                    }
                    finally { req.Orienter.Dispose(); }
                },
                ex => { var r = new PointCloudResult { Error = ex.Message, Name = "Error" }; r.Info.Add("Error: " + ex.Message); return r; },
                out PointCloudResult result, out string progressText, () => req.Orienter = new TileOrienter());

            if (!done)
            {
                DA.SetDataList(0, new[] { "Loading in the background: " + progressText });
                return;
            }
            // What the heights are (EGM2008, or NAVD88 from Set SRS), with a warning outside the NAVD88 grids
            string heights = VerticalDatums.Describe(out string heightWarning);
            DA.SetDataList(0, result.Info.Concat(new[] { heights }));
            if (heightWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, heightWarning);
            DA.SetData(2, result.Attribution);
            if (result.Error != null) { _anyError = true; AddRuntimeMessage(GH_RuntimeMessageLevel.Error, result.Error); return; }
            // A copy, so changes made downstream don't reach the result kept for the next solve.
            if (result.Cloud != null && result.Cloud.Count > 0) DA.SetData(1, new GH_PointCloud(result.Cloud.Duplicate() as PointCloud));
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            _jobs.CancelAll();
            base.RemovedFromDocument(document);
        }

        /// <summary>The key of the cloud's user dictionary that describes where it came from (like "HeronLAS" for Import LAZ).</summary>
        public const string DictionaryKey = "HeronCesium";

        /// <summary>
        /// Where the points came from, kept in the cloud's user dictionary under "HeronCesium", so it stays with the cloud
        /// downstream and when baked: the asset, level of detail, tiles, point count and credits.
        /// </summary>
        private static void Describe(PointCloudResult res, long assetId, int level, bool seaLevel)
        {
            if (res.Cloud == null) return;
            var d = new Rhino.Collections.ArchivableDictionary();
            d.Set("Source", "Cesium ion");
            d.Set("AssetId", (int)assetId);
            d.Set("AssetName", res.Name ?? "");
            d.Set("LevelOfDetail", level);
            d.Set("SeaLevelHeights", seaLevel);
            d.Set("Tiles", res.Tiles);
            d.Set("PointCount", res.Cloud.Count);
            d.Set("Attribution", res.Attribution ?? "");
            d.Set("Downloaded", DateTime.UtcNow.ToString("u", CultureInfo.InvariantCulture));
            res.Cloud.UserDictionary.Set(DictionaryKey, d);
        }

        /// <summary>The boundary as a closed polyline (curves are divided finely), or null if it isn't closed.</summary>
        private static Polyline Outline(Curve boundary, double tol)
        {
            if (boundary == null || !boundary.IsClosed) return null;
            if (boundary.TryGetPolyline(out Polyline pl)) return pl;
            var pc = boundary.ToPolyline(0, 0, Math.PI / 90, 0, 0, tol, 0, 0, true);
            return pc != null && pc.TryGetPolyline(out pl) ? pl : null;
        }

        private static string F(double d) => d.ToString("0.#######", CultureInfo.InvariantCulture);
    }
}
