// Get WFS Vector: downloads the features of a WFS (Web Feature Service) layer inside each boundary. The Layer Source comes from Get
// OGC Service Layers. This file reads the inputs and fills the outputs; the download is in Web/WfsVector.cs, and the shapes are made in VectorShapes.cs.
//
// The download keeps the features as GDAL shapes, and each run turns them into Grasshopper geometry. So changing Output Type doesn't download anything.

using System;
using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Geometry;

namespace Heron
{
    public class WfsVectorComponent : HeronComponent, IUsesHeronSrs
    {
        private readonly BackgroundJobs<WfsResult> _jobs;
        private bool _anyError;

        public WfsVectorComponent()
          : base("Get WFS Vector", "WFSVector",
                 "Download the features of a WFS (Web Feature Service) layer that are in each boundary, with their field values, in the Heron SRS.  " +
                 "Find layers with Get OGC Service Layers.  The download runs in the background: the other outputs stay empty for a boundary until its download is done, without a warning.  " +
                 "Info says when the features are in.",
                 "GIS REST")
        { _jobs = new BackgroundJobs<WfsResult>(this); }

        public override Guid ComponentGuid => new Guid("AD21E749-3952-4B32-9D8D-523E689D196F");

        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_get_wfs_vector;

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddCurveParameter("Boundary", "boundary", "Boundary curve(s) in model coordinates.  Features that touch a boundary's bounding rectangle are " +
                "downloaded whole.", GH_ParamAccess.list);
            p.AddTextParameter("Layer Source", "layerSource", "The layer to download: a WFS: text from the Layer Sources output, or the Layer List, " +
                "of Get OGC Service Layers.", GH_ParamAccess.item);
            p.AddIntegerParameter("Maximum Features", "maxFeatures", "The most features to download for each boundary.  A warning says when there are more.", GH_ParamAccess.item, 10000);
            p.AddTextParameter("Filter", "filter", "Only download features whose values match, such as POPULATION > 50000 or NAME = 'Victoria'.  " +
                "Uses the names in Field Names.  Empty for all.", GH_ParamAccess.item, "");
            p.AddParameter(VectorShapes.NewInput(), VectorShapes.InputName, "outputType", VectorShapes.InputHover +
                "\nChanging this doesn't download the features again.", GH_ParamAccess.item);
            p.AddBooleanParameter("Run", "run", "Download the features.", GH_ParamAccess.item, false);
            p[3].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("Info", "info", "Says if the download is finished, so look here before using the other outputs.  While it runs in the background, they stay empty for that boundary, and this says NOT FINISHED.  " +
                "When the features are in, it says how many were imported.  One branch for each boundary.", GH_ParamAccess.tree);
            p.AddTextParameter("Field Names", "fieldNames", "Names of the layer's data fields.", GH_ParamAccess.tree);
            p.AddTextParameter("Field Values", "fieldValues", "Data values, one branch for each feature: {boundary;layer;feature}.  A field without a value is null, shown as <null> in a Panel, and keeps its place in the list.  An empty text stays empty.", GH_ParamAccess.tree);
            // A geometry output that bakes the values along with the shapes
            p.AddParameter(new FeatureGeometryParam(), "Feature Geometry", "featureGeometry", "The shapes of each feature, on the same branches as Field Values: points, curves for lines, and for polygons what Output Type says.  " +
                "With Points Only, the points of polygons and of features with several parts are on sub-branches of the feature.  " +
                "Baked from here or from the component, each object gets its fields and values as attribute user text.  If there is a field called name, in any capitals, it becomes the object's name.", GH_ParamAccess.tree);
            p.AddTextParameter("Query", "query", "What was asked of the service.", GH_ParamAccess.tree);
            p.AddTextParameter("Attribution", "attribution", "Credits for the data, to show with it.  Empty if the service doesn't give any.", GH_ParamAccess.tree);
        }

        protected override void BeforeSolveInstance()
        {
            _anyError = false;
            _jobs.BeginSolve();
            base.BeforeSolveInstance();
        }

        protected override void AfterSolveInstance()
        {
            _jobs.EndSolve();
            // Under the component: progress while downloading, then how many features there are
            if (_anyError) Message = "Error";
            else if (_jobs.Count == 0) Message = "";
            else if (!_jobs.AllDone) Message = _jobs.ProgressMessage();
            else { int n = _jobs.Results.Sum(r => r.Features.Count); Message = n == 1 ? "1 feature" : n.ToString("N0") + " features"; }
            base.AfterSolveInstance();
        }

        /// <summary>
        /// Grasshopper calls this to solve the component.  In Rhino Compute and Hops there is no window, and only one solve.  There it waits for the
        /// download and solves again, until everything is there (see BackgroundJobs.cs).
        /// </summary>
        public override void ComputeData()
        {
            base.ComputeData();
            while (_jobs.WaitIfNoWindow())
            {
                ClearData();
                CollectData();   // ClearData also empties the inputs, so they are read again
                ClearRuntimeMessages();
                base.ComputeData();
            }
            _jobs.ForgetIfNoWindow();
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            _jobs.CancelAll();
            base.RemovedFromDocument(document);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            var boundaries = new List<Curve>();
            string source = "", filter = "";
            int maximum = 10000;
            bool run = false;
            DA.GetDataList(0, boundaries);
            DA.GetData(1, ref source);
            DA.GetData(2, ref maximum);
            DA.GetData(3, ref filter);
            DA.GetData(5, ref run);
            if (!run) return;
            if (!VectorShapes.ReadInput(this, DA, out VectorOutput outputType)) { _anyError = true; return; }

            void Fail(string message) { _anyError = true; AddRuntimeMessage(GH_RuntimeMessageLevel.Error, message); }

            source = (source ?? "").Trim();
            if (source == "") { Fail("Layer Source is required.  Get one from Get OGC Service Layers."); return; }
            if (source.StartsWith("WMS:", StringComparison.OrdinalIgnoreCase)) { Fail("This is a layer of a WMS, which gives images, not vector data.  Use Get WMS Raster for it."); return; }
            if (!source.StartsWith("WFS:", StringComparison.OrdinalIgnoreCase))
            { Fail("The Layer Source should start with WFS:.  Get one from the Layer Sources output of Get OGC Service Layers."); return; }
            if (maximum < 1) { Fail("Maximum Features should be 1 or more."); return; }

            if (!GdalConfiguration.Configure(this)) return;
            var doc = RhinoDoc.ActiveDoc;
            if (doc?.EarthAnchorPoint == null || !doc.EarthAnchorPoint.EarthLocationIsSet()) { Fail("EarthAnchorPoint not set."); return; }

            string srs = HeronSRS.Instance.SRS;
            Transform toModel, fromModel;
            using (var heronSrs = new OSGeo.OSR.SpatialReference(""))
            {
                // The same placement as Import Vector and Get REST Vector, so that vector data lines up
                heronSrs.SetFromUserInput(srs);
                toModel = Convert.GetUserSRSToHeronSRSTransform(heronSrs);
                fromModel = Convert.GetHeronSRSToUserSRSTransform(heronSrs);
            }

            var info = new GH_Structure<GH_String>();
            var names = new GH_Structure<GH_String>();
            var values = new GH_Structure<GH_String>();
            var geometry = new GH_Structure<IGH_GeometricGoo>();
            var query = new GH_Structure<GH_String>();
            var attribution = new GH_Structure<GH_String>();
            var toConvert = new List<(GH_Path Path, OSGeo.OGR.Geometry Shape)>();   // the features, with the branch each one goes to

            for (int i = 0; i < boundaries.Count; i++)
            {
                // {boundary;layer}, and {boundary;layer;feature} for the features, as in Get REST Vector
                var path = new GH_Path(i, DA.Iteration);
                info.EnsurePath(path);
                if (boundaries[i] == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Boundary " + i + " is empty."); continue; }

                var box = boundaries[i].GetBoundingBox(true);
                box.Transform(fromModel);
                var request = new WfsRequest
                {
                    Source = source, Filter = filter, MaximumFeatures = maximum, HeronSrs = srs, VerticalDatum = HeronSRS.Instance.VerticalDatum,
                    Extent = new[] { box.Min.X, box.Min.Y, box.Max.X, box.Max.Y }, ToModel = toModel, KeepShapes = true
                };

                // Everything that changes the download. A new key starts a new download and cancels the old one.
                string key = string.Join("|", source, filter, maximum, srs, request.VerticalDatum, i, DA.Iteration,
                    string.Join(",", request.Extent.Concat(toModel.ToFloatArray(true).Select(f => (double)f)).Select(d => d.ToString("R"))));

                bool done = _jobs.Get(key, (cancel, progress) => WfsVector.Run(request, progress, cancel), e => new WfsResult { Error = e.Message },
                    out WfsResult result, out string progressText);

                if (!done) { info.Append(new GH_String("NOT FINISHED, still downloading in the background.  The features of this boundary aren't here yet, and its other outputs stay empty until this says how many were imported.  " + progressText), path); continue; }
                if (result.Error != null) { Fail("Boundary " + i + ": " + result.Error); continue; }

                foreach (string warning in result.Warnings) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Boundary " + i + ": " + warning);
                info.Append(new GH_String("Layer: " + result.Name), path);
                // The first line of the download is the number of features.  Here it also says that the download is finished
                info.Append(new GH_String("Finished: " + result.Features.Count.ToString("N0") + (result.Features.Count == 1 ? " feature" : " features") + " imported"), path);
                info.AppendRange(result.Info.Skip(1).Select(s => new GH_String(s)), path);
                names.AppendRange(result.FieldNames.Select(s => new GH_String(s)), path);
                query.Append(new GH_String(result.Query), path);
                attribution.Append(new GH_String(result.Attribution), path);
                for (int f = 0; f < result.Features.Count; f++)
                {
                    var featurePath = path.AppendElement(f);
                    values.AppendRange(result.Features[f].Values, featurePath);
                    if (result.Features[f].Shape == null) geometry.EnsurePath(featurePath); // an empty branch, so that the branches line up
                    else toConvert.Add((featurePath, result.Features[f].Shape));
                }
            }

            var shapes = new VectorShapes(outputType, toModel, DocumentTolerance());
            shapes.ConvertAll(toConvert, geometry, keep: true); // kept for the next run
            VectorShapes.AddWarnings(this, shapes);
            foreach (var path in info.Paths.ToList()) info.AppendRange(shapes.Notes(path).Select(s => new GH_String(s)), path);

            DA.SetDataTree(0, info);
            DA.SetDataTree(1, names);
            DA.SetDataTree(2, values);
            DA.SetDataTree(3, geometry);
            DA.SetDataTree(4, query);
            DA.SetDataTree(5, attribution);
            Params.Output.OfType<FeatureGeometryParam>().First().RememberFeatures(geometry, names, values, "name");
        }
    }
}
