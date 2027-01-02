// Import 3DEP Point Cloud component: lidar from the U.S. Geological Survey's 3D Elevation Program within a boundary, as a
// point cloud placed with HeronSRS and the EarthAnchorPoint. Free, with no key; covers the United States.
// The work (finding the dataset, picking the nodes, downloading and reading them) is in PointCloud/UsgsLidar.cs. This file
// reads the inputs, runs that work in the background, one job per boundary (see BackgroundJobs.cs), and sets the outputs.
//
// While a job runs, the component draws each node's points as soon as they are read, coarse ones first, so the preview
// fills in with detail. The outputs are set once, when the job is done, so what is wired after this solves only once.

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
    public class UsgsLidarPointCloud : HeronComponent, IUsesHeronSrs
    {
        public UsgsLidarPointCloud()
          : base("Import 3DEP Point Cloud", "Import3DEP",
                 "Download USGS 3D Elevation Program (3DEP) lidar within a boundary, as a point cloud with its classification, intensity " +
                 "and (where the survey has it) color, placed with HeronSRS and the EarthAnchorPoint.  " +
                 "Use it for a detailed scan of the terrain, buildings and trees of a site.  The newest survey over the boundary is used " +
                 "unless you pick one.  Points appear as they load, coarse first.  Free, with no key; covers the United States.  " +
                 "USGS serves the points labelled as WGS84, but they are really in NAD83, the US datum, which is 1-2 m from WGS84.  " +
                 "To line them up with Google 3D Tiles, set Set SRS to a NAD83 system (such as EPSG:26910 in San Francisco).",
                 "Point Cloud")
        {
            _jobs = new BackgroundJobs<UsgsLidarResult>(this);
        }

        public override Guid ComponentGuid => new Guid("9711c734-c01e-42a1-8f85-40363aa4b715");
        public override GH_Exposure Exposure => GH_Exposure.primary;
        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_import_3dep_point_cloud;

        protected override void AppendAdditionalComponentMenuItems(System.Windows.Forms.ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            ///3DEP heights are NAVD88.  Its horizontal SRS (Web Mercator) isn't one to model in, so only the vertical datum is set.
            var item = Menu_AppendItem(menu, "Set Heron vertical datum to this data's (NAVD88)", (s, e) => SetSRS.SetFromData(this, null, VerticalDatums.Navd88, true));
            item.ToolTipText = "Sets the vertical datum in the Heron SRS to NAVD88, the US heights 3DEP lidar is surveyed in, keeping the horizontal SRS, so the other Heron components match it.  " +
                "Any Set SRS component on the canvas is updated too.";
        }

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddCurveParameter("Boundary", "boundary", "Boundary (closed, planar) in model coordinates.  Points inside it, seen from above, are kept.  " +
                "Several boundaries give a point cloud each.", GH_ParamAccess.item);
            p.AddIntegerParameter("Level of Detail", "LOD", "How deep in the dataset's tree of points to go.  Each level roughly halves the distance " +
                "between points; Info says the spacing reached.  Most surveys reach full detail at about 9 to 12.  A level deeper than the dataset has gives all of its points.", GH_ParamAccess.item);
            p.AddTextParameter("Dataset", "dataset", "Optional name of the USGS 3DEP lidar survey to use, from the Datasets output.  " +
                "Leave empty for the newest survey over the middle of the boundary.", GH_ParamAccess.item, "");
            p.AddIntegerParameter("Classes to Keep", "classes", "Optional classification numbers to keep, such as 2 for ground and 6 for buildings.  " +
                "If not given, all classes are kept.", GH_ParamAccess.list);
            p.AddBooleanParameter("Keep LAS Data", "keepData", "Keep every point's LAS data (classification, returns, GPS time and so on) in the point cloud's user dictionary, " +
                "as Import LAZ does, so Color Point Cloud can color by it and Export LAZ can write it out.  Each point's value becomes its ID instead of its intensity.",
                GH_ParamAccess.item, false);
            p.AddTextParameter("Cache Folder", "folder", "Parent folder for downloaded data; it goes in its USGS3DEP subfolder.  " +
                "Default: HeronCache in the system temp folder.", GH_ParamAccess.item, HeronCache.Root);
            p.AddBooleanParameter("Run", "run", "Download and import the points.", GH_ParamAccess.item, false);
            p[2].Optional = true;
            p[3].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("Info", "info", "Status messages.", GH_ParamAccess.list);
            p.AddParameter(new Param_PointCloud(), "Point Cloud", "pointCloud", "The points inside the boundary, placed with HeronSRS and the EarthAnchorPoint.  " +
                "Each point's value is its intensity, or its ID with Keep LAS Data.  Details are in the cloud's user dictionary under 'HeronLAS'.", GH_ParamAccess.item);
            p.AddTextParameter("Classes", "classes", "The classifications in the point cloud, with their point counts.", GH_ParamAccess.list);
            p.AddTextParameter("Datasets", "datasets", "The USGS 3DEP lidar surveys over the middle of the boundary, newest first, with their year and size.  " +
                "Give one to Dataset to use it.", GH_ParamAccess.list);
            p.AddTextParameter("Attribution", "attribution", "Credit for the data, to show with it.", GH_ParamAccess.item);
        }

        // ---- Background jobs, one per boundary, and the points read so far for the preview ----
        private readonly BackgroundJobs<UsgsLidarResult> _jobs;
        private bool _anyError;

        /// <summary>The points of each job read so far, by job key; drawn while the job runs.</summary>
        private sealed class Live
        {
            public readonly List<PointCloud> Parts = new List<PointCloud>();
            public BoundingBox Box = BoundingBox.Empty;
        }
        private readonly Dictionary<string, Live> _live = new Dictionary<string, Live>();
        private readonly HashSet<string> _loading = new HashSet<string>();   // jobs running in this solve
        private readonly HashSet<string> _usedKeys = new HashSet<string>();

        protected override void BeforeSolveInstance()
        {
            _anyError = false;
            _loading.Clear(); _usedKeys.Clear();
            _jobs.BeginSolve();
            base.BeforeSolveInstance();
        }

        protected override void AfterSolveInstance()
        {
            _jobs.EndSolve();
            // Forget the points of jobs no longer asked for.
            foreach (var k in _live.Keys.Where(k => !_usedKeys.Contains(k)).ToList()) _live.Remove(k);
            if (_jobs.Count == 0) Message = "";
            else if (!_jobs.AllDone) Message = _jobs.ProgressMessage();
            else Message = _anyError ? "Error" : string.Join(", ", _jobs.Results.Select(r => r.Dataset).Where(n => !string.IsNullOrEmpty(n)).Distinct());
            base.AfterSolveInstance();
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            Curve boundary = null;
            int level = -1;
            string dataset = "", folder = "";
            var classes = new List<int>();
            bool keepData = false, run = false;
            DA.GetData(0, ref boundary);
            bool hasLevel = DA.GetData(1, ref level);
            DA.GetData(2, ref dataset);
            DA.GetDataList(3, classes);
            DA.GetData(4, ref keepData);
            DA.GetData(5, ref folder);
            DA.GetData(6, ref run);
            if (!run) return; // no job asked for: AfterSolveInstance cancels any running one

            if (!hasLevel) { AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Set a Level of Detail."); return; }
            if (level < 0) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Level of Detail can't be negative."); return; }
            if (boundary == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Boundary is required."); return; }
            var doc = Rhino.RhinoDoc.ActiveDoc;
            if (doc?.EarthAnchorPoint == null || !doc.EarthAnchorPoint.EarthLocationIsSet())
            { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "EarthAnchorPoint not set."); return; }
            if (!GdalConfiguration.Configure(this)) return;
            folder = HeronCache.Folder(folder, "USGS3DEP", out string folderWarning);
            if (folderWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, folderWarning);

            // Classes as a quick yes/no table, like Import LAZ.
            bool[] keepClass = null;
            if (classes.Count > 0)
            {
                keepClass = new bool[256];
                foreach (int c in classes)
                    if (c < 0 || c > 255) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Classes are numbered 0 to 255, so " + c + " is left out.");
                    else keepClass[c] = true;
            }

            // The boundary in degrees (to pick the dataset and nodes) and as an outline in the model (to keep the points inside it).
            GeoUtils.SetSpatialReferences();
            var aoi = GeoUtils.GetAoiBoundingPolyline(boundary);
            if (aoi == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Invalid boundary."); return; }
            var wgs = GeoUtils.AoiToWgs(aoi);
            var outline = Outline(boundary, doc.ModelAbsoluteTolerance) ?? aoi;

            // How points go from HeronSRS into the model, as Import LAZ does it.
            string heronSrs = ImportLazBase.SrsToWkt(HeronSRS.Instance.SRS);
            if (string.IsNullOrEmpty(heronSrs)) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "HeronSRS is not a valid SRS: " + HeronSRS.Instance.SRS); return; }
            Transform toModel;
            using (var heron = new OSGeo.OSR.SpatialReference(""))
            {
                heron.SetFromUserInput(heronSrs);
                toModel = Convert.GetUserSRSToHeronSRSTransform(heron);
            }

            // Everything that changes the result.
            string key = string.Join("|", level, (dataset ?? "").Trim(), string.Join(",", classes), keepData, folder, heronSrs.GetHashCode(), HeronSRS.Instance.VerticalDatum,
                string.Join(",", toModel.ToFloatArray(true)), string.Join(";", outline.Select(pt => F(pt.X) + "," + F(pt.Y))));
            _usedKeys.Add(key);
            if (!_live.TryGetValue(key, out var live)) _live[key] = live = new Live();

            var req = new UsgsLidarRequest
            {
                Dataset = dataset, West = wgs.minLon, South = wgs.minLat, East = wgs.maxLon, North = wgs.maxLat,
                Ring = outline.SelectMany(pt => new[] { pt.X, pt.Y }).ToArray(),
                MaxLevel = level, KeepClass = keepClass, KeepData = keepData, CacheFolder = folder, HeronSrs = heronSrs, ToModel = toModel,
                VerticalDatum = HeronSRS.Instance.VerticalDatum,
                // Each node's points, as soon as they are read: kept for the preview (the job's progress messages redraw it).
                NodeRead = pc => { lock (live) { live.Parts.Add(pc); live.Box.Union(pc.GetBoundingBox(false)); } RedrawSoon(); }
            };

            bool done = _jobs.Get(key,
                (ct, progress) => UsgsLidar.Run(req, progress, ct),
                ex => { var r = new UsgsLidarResult { Error = ex.Message, Dataset = "Error" }; r.Info.Add("Error: " + ex.Message); return r; },
                out UsgsLidarResult result, out string progressText);

            if (!done)
            {
                _loading.Add(key);
                DA.SetDataList(0, new[] { "Loading in the background: " + progressText });
                return;
            }
            DA.SetDataList(0, result.Info);
            DA.SetDataList(3, result.Datasets);
            DA.SetData(4, UsgsLidar.Attribution);
            if (result.HeightWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, result.HeightWarning);
            if (result.Error != null) { _anyError = true; AddRuntimeMessage(GH_RuntimeMessageLevel.Error, result.Error); return; }
            if (result.Cloud.Count == 0) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "No points were found inside the boundary.  Check the classes, or try another dataset.");
            // Handed out as it is, without a copy (as Import LAZ does): copying tens of millions of points, and their LAS data,
            // would hold up Rhino.  Grasshopper components copy what they change, so the result kept here stays as it is.
            DA.SetData(1, new GH_PointCloud(result.Cloud));
            // The points drawn while loading aren't needed now that the Point Cloud output draws them: let go of them.
            if (_live.TryGetValue(key, out var finished)) lock (finished) { finished.Parts.Clear(); finished.Box = BoundingBox.Empty; }
            DA.SetDataList(2, result.Classes);
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            _jobs.CancelAll();
            base.RemovedFromDocument(document);
        }

        // ---- Preview while loading (when done, the Point Cloud output draws itself) ----

        public override BoundingBox ClippingBox
        {
            get
            {
                var box = base.ClippingBox;
                foreach (var k in _loading) if (_live.TryGetValue(k, out var l)) lock (l) box.Union(l.Box);
                return box;
            }
        }

        public override void DrawViewportWires(IGH_PreviewArgs args)
        {
            base.DrawViewportWires(args);
            if (Hidden || Locked) return;
            var color = Attributes.Selected ? args.WireColour_Selected : args.WireColour;
            foreach (var k in _loading)
            {
                if (!_live.TryGetValue(k, out var l)) continue;
                lock (l)
                    foreach (var pc in l.Parts)
                        if (pc.ContainsColors) args.Display.DrawPointCloud(pc, 2);
                        else args.Display.DrawPointCloud(pc, 2, color);
            }
        }

        /// <summary>
        /// Redraws the Rhino viewports, at most about five times a second, so the points read so far show. (The job's progress
        /// only redraws the Grasshopper canvas, and Rhino's views don't redraw by themselves while nothing changes in the model.)
        /// Called from the download threads, so the redraw is handed to Rhino's main thread.
        /// </summary>
        private void RedrawSoon()
        {
            long now = Environment.TickCount64;
            long last = System.Threading.Interlocked.Read(ref _lastRedraw);
            if (now - last < 200 || System.Threading.Interlocked.CompareExchange(ref _lastRedraw, now, last) != last) return;
            Rhino.RhinoApp.InvokeOnUiThread((Action)(() => Rhino.RhinoDoc.ActiveDoc?.Views.Redraw()));
        }
        private long _lastRedraw;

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
