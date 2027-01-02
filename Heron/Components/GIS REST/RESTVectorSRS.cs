using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Heron
{
    ///IUsesHeronSrs: Set SRS recomputes it when the SRS changes.
    ///The download is in Web/RestVector.cs, the shapes are made in VectorShapes.cs, and FeatureGeometryParam.cs bakes them with their data.
    ///
    ///Both the download and making the shapes are background jobs (BackgroundJobs.cs), so Rhino can be used meanwhile.  They are two
    ///separate jobs, so that another Output Type only makes the shapes again.  When a job is done, Grasshopper runs the component again.
    public class RESTVectorSRS : HeronComponent, IUsesHeronSrs
    {
        ///The features of all boundaries as Grasshopper geometry
        private sealed class MadeShapes
        {
            public VectorShapes Shapes;
            public string Error;
            public readonly GH_Structure<IGH_GeometricGoo> Tree = new GH_Structure<IGH_GeometricGoo>();
        }

        private readonly BackgroundJobs<RestResult> _downloads;
        private readonly BackgroundJobs<MadeShapes> _shapes;
        ///A job that was cancelled can still be busy with its last shapes when the next one starts.  They take turns, because both read the same features
        private readonly object _converting = new object();
        private bool _anyError, _waiting;
        private string _srsLabel = "";

        //Class Constructor
        public RESTVectorSRS() : base("Get REST Vector", "RESTVector", "Get vector data from ArcGIS REST Services.  " +
            "Use it for building footprints, roads, parcels and other map data from an ArcGIS server.  The download runs in the background: Field Names, Field Values and Feature Geometry stay empty until it is done, without a warning.  " +
            "Info says when the features are in.", "GIS REST")
        {
            _downloads = new BackgroundJobs<RestResult>(this);
            _shapes = new BackgroundJobs<MadeShapes>(this);
        }

        protected override void BeforeSolveInstance()
        {
            _anyError = _waiting = false;
            _srsLabel = "";
            _downloads.BeginSolve();
            _shapes.BeginSolve();
            base.BeforeSolveInstance();
        }

        protected override void AfterSolveInstance()
        {
            ///Cancels what no boundary asked for this time: the inputs changed, or run was turned off
            _downloads.EndSolve();
            _shapes.EndSolve();

            ///With several URLs, some can be done before others.  Nothing goes on to other components until all of them are
            if (_waiting) foreach (int i in new[] { 1, 2, 3 }) (Params.Output[i].VolatileData as IGH_Structure)?.Clear();

            ///Under the component: progress while downloading, then how many features there are
            if (_anyError) Message = "Error";
            else if (_downloads.Count == 0) Message = _srsLabel;
            else if (!_downloads.AllDone) Message = _downloads.ProgressMessage();
            else if (!_shapes.AllDone) Message = _shapes.ProgressMessage();
            else { int n = _downloads.Results.Sum(d => d.Layers.Sum(l => l.Features.Count)); Message = n == 1 ? "1 feature" : n.ToString("N0") + " features"; }
            base.AfterSolveInstance();
        }

        /// <summary>
        /// Grasshopper calls this to solve the component.  In Rhino Compute and Hops there is no window, and only one solve.  There it waits for the
        /// download, and then for the shapes, and solves again, until everything is there (see BackgroundJobs.cs).
        /// </summary>
        public override void ComputeData()
        {
            base.ComputeData();
            while (_downloads.WaitIfNoWindow() || _shapes.WaitIfNoWindow())
            {
                ClearData();
                CollectData();   // ClearData also empties the inputs, so they are read again
                ClearRuntimeMessages();
                base.ComputeData();
            }
            _downloads.ForgetIfNoWindow();
            _shapes.ForgetIfNoWindow();
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            _downloads.CancelAll();
            _shapes.CancelAll();
            base.RemovedFromDocument(document);
        }

        protected override void RegisterInputParams(GH_Component.GH_InputParamManager pManager)
        {
            pManager.AddCurveParameter("Boundary", "boundary", "Boundary curve(s) for vector data", GH_ParamAccess.list);
            pManager.AddTextParameter("REST URL", "URL", "ArcGIS REST Service website to query", GH_ParamAccess.item);
            pManager.AddParameter(VectorShapes.NewInput(), VectorShapes.InputName, "outputType", VectorShapes.InputHover +
                "\nChanging this doesn't download the features again.", GH_ParamAccess.item);
            pManager.AddBooleanParameter("run", "get", "Go ahead to download vector data from the Service.  Turn it off and on again to download the same data again.", GH_ParamAccess.item, false);

        }

        protected override void RegisterOutputParams(GH_Component.GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Info", "info", "Says if the download is finished, so look here before using the other outputs.  While it runs in the background they stay empty, and this says NOT FINISHED.  " +
                "Once every branch says how many were imported, all features are in.  One branch {boundary} for each boundary: the layer, the number of features, their coordinate system, and notes such as features without a shape.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Field Names", "fieldNames", "List of data fields associated with vectors", GH_ParamAccess.list);
            pManager.AddTextParameter("Field Values", "fieldValues", "Data values associated with vectors, one branch {boundary;layer;feature} for each feature.  A field without a value is null, shown as <null> in a Panel, and keeps its place in the list.  An empty text stays empty.", GH_ParamAccess.tree);
            ///A geometry output that bakes the values along with the shapes
            pManager.AddParameter(new FeatureGeometryParam(), "Feature Geometry", "featureGeometry", "The shapes of each feature, on the same branches as Field Values: points, curves for lines, and for polygons what Output Type says.  " +
                "With Points Only, the points of polygons and of features with several parts are on sub-branches of the feature.  " +
                "Baked from here or from the component, each object gets its fields and values as attribute user text.  If there is a field called name, in any capitals, it becomes the object's name.", GH_ParamAccess.tree);
            pManager.AddTextParameter("RESTQuery", "RESTQuery", "Full text of REST query", GH_ParamAccess.tree);

        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            List<Curve> boundary = new List<Curve>();
            DA.GetDataList<Curve>(0, boundary);

            string URL = string.Empty;
            DA.GetData<string>("REST URL", ref URL);
            if (!URL.EndsWith("/")) { URL = URL + "/"; }

            bool run = false;
            DA.GetData<bool>("run", ref run);
            if (!VectorShapes.ReadInput(this, DA, out VectorOutput outputType)) { _anyError = true; return; }

            ///GDAL setup
            if (!Heron.GdalConfiguration.Configure(this)) return;

            ///Set transform from input spatial reference to Heron spatial reference
            ///TODO: verify the userSRS is valid
            OSGeo.OSR.SpatialReference heronSRS = new OSGeo.OSR.SpatialReference("");
            heronSRS.SetFromUserInput(HeronSRS.Instance.SRS);
            _srsLabel = SrsText.Label(heronSRS);

            if (ModelLocation.IsMissing(this)) return;
            ///Apply EAP to HeronSRS
            Transform userSRSToModelTransform = Heron.Convert.GetUserSRSToHeronSRSTransform(heronSRS);
            Transform heronToUserSRSTransform = Heron.Convert.GetHeronSRSToUserSRSTransform(heronSRS);

            ///Declare trees
            GH_Structure<GH_String> mapquery = new GH_Structure<GH_String>();
            GH_Structure<IGH_GeometricGoo> gGoo = new GH_Structure<IGH_GeometricGoo>();
            GH_Structure<GH_String> fset = new GH_Structure<GH_String>();
            GH_Structure<GH_String> fieldnames = new GH_Structure<GH_String>();
            var info = new VectorInfo(this);
            ///The features that were read, with the branch each one goes to
            var toConvert = new List<(GH_Path Path, OSGeo.OGR.Geometry Shape)>();
            ///Branches of features without a shape
            var noShape = new List<GH_Path>();
            var downloadKeys = new List<string>();
            bool allDownloaded = true;

            for (int i = 0; i < boundary.Count; i++)
            {

                GH_Path cpath = new GH_Path(i);
                BoundingBox bbox = boundary[i].GetBoundingBox(false);
                bbox.Transform(heronToUserSRSTransform);

                ///Ask in the Heron SRS.  If it has no number, not every service knows it.  Then ask in longitude and latitude (4326), which
                ///they all know.  The features are moved to the Heron SRS below either way
                string askIn = "4326";
                if (SrsText.HasArcGisNumber(heronSRS)) askIn = SrsText.ForArcGis(heronSRS);
                else
                {
                    using var placement = new HeronPlacement();
                    BoundingBox model = boundary[i].GetBoundingBox(false);
                    var area = placement.AreaToWgs(new Rectangle3d(Plane.WorldXY, model.Min, model.Max).ToPolyline());
                    bbox = new BoundingBox(area.minLon, area.minLat, 0, area.maxLon, area.maxLat, 0);
                }

                ///The query in two parts, because the features that don't fit in one answer are asked for by ID instead of by area
                string where = "geometry=" + bbox.Min.X + "%2C" + bbox.Min.Y + "%2C" + bbox.Max.X + "%2C" + bbox.Max.Y +
                  "&geometryType=esriGeometryEnvelope&inSR=" + askIn +
                  "&spatialRel=esriSpatialRelIntersects";
                string answer = "relationParam=&outFields=*" +
                  "&returnGeometry=true" +
                  "&maxAllowableOffset=" +
                  "&geometryPrecision=" +
                  "&outSR=" + askIn +
                  "&returnIdsOnly=false" +
                  "&returnCountOnly=false" +
                  "&orderByFields=" +
                  "&groupByFieldsForStatistics=&outStatistics=" +
                  "&returnZ=true" +
                  "&returnM=false" +
                  "&gdbVersion=" +
                  "&returnDistinctValues=false" +
                  "&f=json";
                string restquery = URL + "query?where=&text=&objectIds=&time=&" + where + "&" + answer;

                mapquery.Append(new GH_String(restquery), cpath);

                info.Start(cpath, LayerName(URL));
                if (!run) info.Say("Run is off.  Turn it on to download the features.");

                if (!run) continue;

                ///Everything that changes the download.  Another key starts another download and cancels this one
                var request = new RestRequest { Number = i, Url = URL, Where = where, Answer = answer, Query = restquery, HeronSrs = HeronSRS.Instance.SRS, SrsLabel = _srsLabel, AskedIn = askIn };
                string key = string.Join("|", i, DA.Iteration, request.HeronSrs, restquery);
                downloadKeys.Add(key);

                if (!_downloads.Get(key, (cancel, progress) => RestVector.Run(request, progress, cancel), e => RestVector.Failed(request, e), out RestResult download, out string progressText))
                {
                    allDownloaded = false;
                    info.Loading(progressText);
                    continue;
                }

                ///What happened during the download.  The job can't put messages on the component itself, so it kept them
                void Tell(List<RestNote> notes)
                {
                    foreach (var note in notes)
                    {
                        if (note.Level == null) { info.Say(note.Text); continue; }
                        if (note.Level == GH_RuntimeMessageLevel.Error) _anyError = true;
                        info.Warn(note.Text, note.Level.Value);
                    }
                }
                Tell(download.Notes);
                for (int iLayer = 0; iLayer < download.Layers.Count; iLayer++)
                {
                    var layer = download.Layers[iLayer];
                    var layerPath = new GH_Path(i, iLayer);
                    info.StartLayer(layerPath);
                    Tell(layer.Notes);
                    if (layer.FieldNames.Count > 0) fieldnames.AppendRange(layer.FieldNames.Select(name => new GH_String(name)), layerPath);

                    for (int m = 0; m < layer.Features.Count; m++)
                    {
                        var feature = layer.Features[m];
                        var featurePath = layerPath.AppendElement(m);
                        if (feature.Values.Count > 0) fset.AppendRange(feature.Values, featurePath);
                        ///A feature can have attributes but no geometry (issue #52).  It keeps its attributes, and its branch in
                        ///Feature Geometry stays empty so that the branches still line up
                        if (feature.Shape == null) noShape.Add(featurePath);
                        else toConvert.Add((featurePath, feature.Shape));
                    }
                    info.Count(layer.Features.Count, layer.Features.Count);
                    int noGeometry = layer.Features.Count(f => f.Shape == null);
                    if (noGeometry > 0) info.SayNoGeometry("", noGeometry, "Field Values");
                }
            }

            ///Conversion of ogr geometry to gh geometry, when everything has been downloaded.  Also in the background, on several threads at once
            MadeShapes made = null;
            bool shapesDone = true;
            if (run && allDownloaded && downloadKeys.Count > 0)
            {
                double tolerance = DocumentTolerance();
                string key = string.Join("|", downloadKeys) + "|" + outputType + "|" + tolerance.ToString("R") + "|" + string.Join(",", userSRSToModelTransform.ToDoubleArray(true).Select(d => d.ToString("R")));
                shapesDone = _shapes.Get(key, (cancel, progress) =>
                {
                    progress("Making the shapes...");
                    lock (_converting)
                    {
                        var result = new MadeShapes { Shapes = new VectorShapes(outputType, userSRSToModelTransform, tolerance) };
                        foreach (var path in noShape) result.Tree.EnsurePath(path);
                        result.Shapes.ConvertAll(toConvert, result.Tree, true, cancel);   ///the features are kept for another Output Type
                        return result;
                    }
                }, e => new MadeShapes { Error = e.Message }, out made, out string progressText);
                if (!shapesDone) info.LoadingShapes(progressText);
                else if (made.Error != null) { _anyError = true; AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "The shapes couldn't be made.  " + made.Error); made = null; }
            }
            ///A boundary that is done has to wait too, and says so in Info
            if (!allDownloaded) info.LoadingShapes("Waiting for the other boundaries...");
            if (!allDownloaded || !shapesDone) _waiting = true;
            if (made != null)
            {
                ///A copy of the tree with the same shapes in it, because the job keeps its own for the next time
                gGoo = new GH_Structure<IGH_GeometricGoo>(made.Tree, true);
                VectorShapes.AddWarnings(this, made.Shapes);
            }

            DA.SetDataTree(0, made == null ? info.ToTree() : info.ToTree(made.Shapes));
            DA.SetDataTree(4, mapquery);
            ///Other components get nothing until everything is there, and not some of the boundaries first
            if (!run || _waiting) return;
            if (fieldnames.PathCount > 0) DA.SetDataList(1, fieldnames.get_Branch(0)); // none if nothing could be downloaded
            DA.SetDataTree(2, fset);
            DA.SetDataTree(3, gGoo);
            Params.Output.OfType<FeatureGeometryParam>().First().RememberFeatures(gGoo, fieldnames, fset, "name");
        }

        /// <summary>A short name for Info, such as "Census/MapServer/1".  The address without the server, and without what comes after a question mark, where keys can be.</summary>
        private static string LayerName(string url)
        {
            string name = url.Split('?')[0].Trim('/');
            int start = name.IndexOf("/services/", StringComparison.OrdinalIgnoreCase);
            return start < 0 ? name : name.Substring(start + "/services/".Length);
        }

        protected override System.Drawing.Bitmap Icon
        {
            get
            {
                return Properties.Resources.icon_get_rest_vector;
            }
        }

        public override Guid ComponentGuid
        {
            get { return new Guid("{906E0635-BB28-4BE5-B8AD-3AE2027D4101}"); }
        }
    }
}
