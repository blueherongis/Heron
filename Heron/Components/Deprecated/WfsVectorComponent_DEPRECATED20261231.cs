// Get WFS Vector as released in v0.6.1. Retired on 2026-12-31 for the new Get WFS Vector (Components/GIS REST/WfsVectorComponent.cs), which has an
// Output Type input. A new input would have broken the wires of saved definitions, so this one is kept, hidden from the menu, and definitions saved with it
// open and work as before. Both use Web/WfsVector.cs for the download.
//
// Get WFS Vector: downloads the features of a WFS (Web Feature Service) layer inside each boundary. The Layer Source comes from Get
// OGC Service Layers. This file reads the inputs and fills the outputs; the download is in Web/WfsVector.cs.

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
    public class WfsVectorComponent_DEPRECATED20261231_OBSOLETE : HeronComponent, IUsesHeronSrs
    {
        private readonly BackgroundJobs<WfsResult> _jobs;
        private bool _anyError;

        public WfsVectorComponent_DEPRECATED20261231_OBSOLETE()
          : base("Get WFS Vector", "WFSVector",
                 "Download the features of a WFS (Web Feature Service) layer that are in each boundary, with their field values, in the Heron SRS.  " +
                 "Find layers with Get OGC Service Layers.  Downloads run in the background.",
                 "GIS REST")
        { _jobs = new BackgroundJobs<WfsResult>(this); }

        public override Guid ComponentGuid => new Guid("24cbf046-4eff-4c33-beec-3240241b2aa6");

        public override GH_Exposure Exposure => GH_Exposure.hidden;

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
            p.AddBooleanParameter("Run", "run", "Download the features.", GH_ParamAccess.item, false);
            p[3].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("Info", "info", "Status messages, one branch for each boundary.", GH_ParamAccess.tree);
            p.AddTextParameter("Field Names", "fieldNames", "Names of the layer's data fields.", GH_ParamAccess.tree);
            p.AddTextParameter("Field Values", "fieldValues", "Data values, one branch for each feature: {boundary;layer;feature}.", GH_ParamAccess.tree);
            p.AddGeometryParameter("Feature Geometry", "featureGeometry", "Points, curves and meshes, one branch for each feature, with the same paths as Field Values.", GH_ParamAccess.tree);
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
            DA.GetData(4, ref run);
            if (!run) return;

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
                    Extent = new[] { box.Min.X, box.Min.Y, box.Max.X, box.Max.Y }, ToModel = toModel
                };

                // Everything that changes the result. A new key starts a new download and cancels the old one.
                string key = string.Join("|", source, filter, maximum, srs, request.VerticalDatum, i, DA.Iteration,
                    string.Join(",", request.Extent.Concat(toModel.ToFloatArray(true).Select(f => (double)f)).Select(d => d.ToString("R"))));

                bool done = _jobs.Get(key, (cancel, progress) => WfsVector.Run(request, progress, cancel), e => new WfsResult { Error = e.Message },
                    out WfsResult result, out string progressText);

                if (!done) { info.Append(new GH_String("Loading in the background: " + progressText), path); continue; }
                if (result.Error != null) { Fail("Boundary " + i + ": " + result.Error); continue; }

                foreach (string warning in result.Warnings) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Boundary " + i + ": " + warning);
                info.Append(new GH_String("Layer: " + result.Name), path);
                info.AppendRange(result.Info.Select(s => new GH_String(s)), path);
                names.AppendRange(result.FieldNames.Select(s => new GH_String(s)), path);
                query.Append(new GH_String(result.Query), path);
                attribution.Append(new GH_String(result.Attribution), path);
                for (int f = 0; f < result.Features.Count; f++)
                {
                    var featurePath = path.AppendElement(f);
                    values.AppendRange(result.Features[f].Values, featurePath);
                    geometry.AppendRange(result.Features[f].Geometry, featurePath); // also adds the branch when there is no geometry
                }
            }

            DA.SetDataTree(0, info);
            DA.SetDataTree(1, names);
            DA.SetDataTree(2, values);
            DA.SetDataTree(3, geometry);
            DA.SetDataTree(4, query);
            DA.SetDataTree(5, attribution);
        }
    }
}
