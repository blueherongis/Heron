// Get OGC Service Layers: lists the layers of a WMS or WFS, like Get REST Service Layers does for ArcGIS services.
// The service is read in the background (see BackgroundJobs.cs) by Web/OgcServices.cs; this file has the inputs, the outputs
// and the right-click menu.
//
// The answer is kept until the address changes, so typing in Search doesn't ask the service again. Refresh, in the right-click
// menu, does. An error is also kept until then: asking again by itself could go on forever when two services are down.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using Rhino;
using Rhino.Geometry;

namespace Heron
{
    public class OgcLayers : HeronComponent, IUsesHeronSrs
    {
        /// <summary>What a background job gives back: the services at the address, or an error.</summary>
        private sealed class Answer
        {
            public List<OgcService> Services = new List<OgcService>();
            public string Error;
        }

        private readonly BackgroundJobs<Answer> _jobs;

        /// <summary>Titles and sources of the layers in the last solution, for the value list in the menu.</summary>
        private readonly List<(string Title, string Source)> _listed = new List<(string, string)>();

        public OgcLayers()
          : base("Get OGC Service Layers", "OGCLayers",
                 "Discover the layers of a WMS (map images) or WFS (vector data) service.  These are standards of the Open Geospatial " +
                 "Consortium (OGC), used by many public agencies.  For ArcGIS REST services, use Get REST Service Layers.",
                 "GIS REST")
        {
            _jobs = new BackgroundJobs<Answer>(this);
        }

        public override Guid ComponentGuid => new Guid("cf855b58-bdfa-437b-be57-1b484a3b3213");
        protected override Bitmap Icon => Properties.Resources.icon_get_ogc_service_layers;

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddTextParameter("Service URL", "serviceURL", "Address of the service, with or without the GetCapabilities part.  If it doesn't " +
                "say whether it's a WMS or a WFS, both are tried.  Put WMS: or WFS: in front to choose one.", GH_ParamAccess.item);
            p.AddTextParameter("Search", "search", "Only list layers with these words in their name, title or description.", GH_ParamAccess.item, "");
            p[1].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("Service Info", "serviceInfo", "The service's type, title, description, provider, terms and limits.", GH_ParamAccess.list);
            p.AddTextParameter("Layer Titles", "layerTitles", "Readable names of the layers.", GH_ParamAccess.list);
            p.AddTextParameter("Layer Names", "layerNames", "Names the service uses for the layers.", GH_ParamAccess.list);
            p.AddTextParameter("Layer Descriptions", "layerDescriptions", "What the service says about each layer.", GH_ParamAccess.list);
            p.AddTextParameter("Layer Details", "layerDetails", "Each layer's type, coordinate systems, styles, formats, times and scales.", GH_ParamAccess.list);
            p.AddCurveParameter("Layer Extents", "layerExtents", "Outline of the area each layer covers, in the Heron SRS.  Empty for a layer " +
                "whose area is unknown or doesn't fit in the Heron SRS.", GH_ParamAccess.list);
            p.AddTextParameter("Layer Sources", "layerSources", "Text that GDAL opens each layer with.  WMS: is an image layer and WFS: is a vector layer.", GH_ParamAccess.list);
        }

        protected override void BeforeSolveInstance()
        {
            _listed.Clear();
            _jobs.BeginSolve();
            base.BeforeSolveInstance();
        }

        protected override void AfterSolveInstance()
        {
            _jobs.EndSolve();
            // Under the component: progress while loading, then the number of layers
            if (_jobs.Count == 0) Message = "";
            else if (!_jobs.AllDone) Message = _jobs.ProgressMessage();
            else Message = _jobs.Results.All(r => r.Error != null) ? "Error" : _listed.Count == 1 ? "1 layer" : _listed.Count + " layers";
            base.AfterSolveInstance();
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            string url = "", search = "";
            if (!DA.GetData(0, ref url) || string.IsNullOrWhiteSpace(url)) return;
            DA.GetData(1, ref search);
            if (!GdalConfiguration.Configure(this)) return;

            string address = url.Trim();
            bool done = _jobs.Get(address,
                (cancel, progress) => new Answer { Services = OgcServices.Read(address, progress, cancel) },
                error => new Answer { Error = error.Message },
                out Answer answer, out string progressText);

            if (!done) { DA.SetDataList(0, new[] { "Loading in the background: " + progressText }); return; }
            if (answer.Error != null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, answer.Error + "  To try again, right-click the component and choose Refresh.");
                return;
            }

            // One item per layer in every output, so that the same index gives the same layer everywhere
            var layers = answer.Services.SelectMany(s => s.Layers.Where(l => OgcServices.Matches(l, search)).Select(l => (Service: s, Layer: l))).ToList();
            if (layers.Count == 0)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, answer.Services.Any(s => s.Layers.Count > 0) ? "No layers match the search." : "The service has no layers.");

            DA.SetDataList(0, answer.Services.Select(OgcServices.Describe));
            DA.SetDataList(1, layers.Select(x => x.Layer.Title));
            DA.SetDataList(2, layers.Select(x => x.Layer.Name));
            DA.SetDataList(3, layers.Select(x => x.Layer.Description));
            DA.SetDataList(4, layers.Select(x => OgcServices.Describe(x.Service, x.Layer, HeronSRS.Instance.SRS)));
            DA.SetDataList(5, Extents(layers.Select(x => x.Layer)));
            DA.SetDataList(6, layers.Select(x => x.Layer.Source));

            _listed.AddRange(layers.Where(x => x.Layer.Source != null)
                .Select(x => ((answer.Services.Count > 1 ? x.Service.Type + ": " : "") + x.Layer.Title, x.Layer.Source)));
        }

        /// <summary>
        /// The layers' areas as outlines in the model. A service gives an area in longitude and latitude, and its straight sides can
        /// be curved in another coordinate system, so each side is converted at several points.
        /// </summary>
        private List<Curve> Extents(IEnumerable<OgcLayer> layers)
        {
            const int perSide = 8;
            var curves = new List<Curve>();
            var eap = RhinoDoc.ActiveDoc?.EarthAnchorPoint;
            if (eap == null || !eap.EarthLocationIsSet())
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Set the EarthAnchorPoint, with Set EAP, to get the Layer Extents.");
                return layers.Select(l => (Curve)null).ToList();
            }

            using (var wgs = new OSGeo.OSR.SpatialReference(""))
            using (var heronSrs = new OSGeo.OSR.SpatialReference(""))
            {
                wgs.SetWellKnownGeogCS("WGS84");
                heronSrs.SetFromUserInput(HeronSRS.Instance.SRS);
                Transform toModel = Heron.Convert.GetUserSRSToHeronSRSTransform(heronSrs);
                using (var transform = new OSGeo.OSR.CoordinateTransformation(wgs, heronSrs))
                {
                    foreach (var layer in layers)
                    {
                        var e = layer.LonLatExtent;
                        if (e == null) { curves.Add(null); continue; }
                        var corners = new[] { (e[0], e[1]), (e[2], e[1]), (e[2], e[3]), (e[0], e[3]) };
                        var outline = new Polyline();
                        bool fits = true;
                        for (int side = 0; side < 4 && fits; side++)
                        {
                            var (x0, y0) = corners[side];
                            var (x1, y1) = corners[(side + 1) % 4];
                            for (int i = 0; i < perSide && fits; i++)
                            {
                                double t = (double)i / perSide;
                                var point = new[] { x0 + (x1 - x0) * t, y0 + (y1 - y0) * t, 0.0 };
                                // A place too far from the coordinate system's own area gives an error or infinity
                                try { transform.TransformPoint(point); } catch (Exception) { fits = false; break; }
                                fits = !double.IsInfinity(point[0]) && !double.IsNaN(point[0]) && !double.IsInfinity(point[1]) && !double.IsNaN(point[1]);
                                if (!fits) break;
                                var p = new Point3d(point[0], point[1], 0);
                                p.Transform(toModel);
                                outline.Add(p.X, p.Y, 0);
                            }
                        }
                        if (!fits) { curves.Add(null); continue; }
                        outline.Add(outline[0]);
                        var curve = outline.ToNurbsCurve();
                        // A very large area, such as the whole world, folds over itself in a coordinate system made for a small
                        // area, such as UTM. The outline then crosses or touches itself and means nothing, so it is left out.
                        var crossings = Rhino.Geometry.Intersect.Intersection.CurveSelf(curve, RhinoDoc.ActiveDoc.ModelAbsoluteTolerance);
                        curves.Add(crossings != null && crossings.Count > 0 ? null : curve);
                    }
                }
            }
            return curves;
        }

        // ---- Right-click menu ----

        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            var refresh = Menu_AppendItem(menu, "Refresh", (s, e) => { _jobs.CancelAll(); ExpireSolution(true); });
            refresh.ToolTipText = "Ask the service for its layers again.";
            var list = Menu_AppendItem(menu, "Create Layer List", CreateLayerList, _listed.Count > 0);
            list.ToolTipText = "Make a value list of the layers found, to choose one by its title.  It gives the layer's source.";
        }

        /// <summary>Adds a value list of the layers to the right of the component. Choosing a title gives that layer's source.</summary>
        private void CreateLayerList(object sender, EventArgs e)
        {
            var doc = OnPingDocument();
            if (doc == null || _listed.Count == 0) return;

            var list = new GH_ValueList { NickName = "Layer" };
            list.CreateAttributes();
            list.ListItems.Clear();
            foreach (var (title, source) in _listed)
                list.ListItems.Add(new GH_ValueListItem(title, "\"" + source.Replace("\"", "%22") + "\""));
            list.SelectItem(0);

            var bounds = Attributes.Bounds;
            list.Attributes.Pivot = new PointF(bounds.Right + 60, bounds.Bottom + 20);
            doc.AddObject(list, false);
            doc.UndoUtil.RecordAddObjectEvent("Create Layer List", list);
            doc.ScheduleSolution(5);
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            _jobs.CancelAll();
            base.RemovedFromDocument(document);
        }
    }
}
