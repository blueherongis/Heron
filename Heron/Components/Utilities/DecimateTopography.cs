// Decimate Topography: makes a lighter copy of a topography mesh that keeps every point inside the keep regions and lets
// the detail fade with distance from them.  The points to keep are chosen by greedy insertion (Topography/TerrainSimplifier.cs):
// the point the simplified surface misses by the most goes in first, so ridges, banks and breaks of slope are kept and flat
// ground gets large triangles.  The work runs in the background (Topography/TopographyDecimator.cs), so Rhino and
// Grasshopper stay responsive; changing an input stops the running job and starts a new one.
// Replaces Decimate Topography From Point (now Components/Deprecated/DecimateTopoFromPoint_DEPRECATED20261224.cs).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Heron.Topography;
using Rhino;
using Rhino.Geometry;

namespace Heron
{
    public class DecimateTopography : HeronComponent
    {
        public DecimateTopography()
          : base("Decimate Topography", "DecimateTopo",
              "Make a lighter topography mesh that keeps full detail where it matters.  Every point inside the Keep Regions is kept " +
              "exactly.  Outside them, the mesh may stray from the original by up to Tolerance at the edge of the regions, growing " +
              "steadily to Max Tolerance at the Falloff Distance and beyond.  The points kept are the ones the surface needs most: " +
              "ridges, banks and breaks of slope come first, and flat ground ends up as large triangles.  " +
              "Every point kept is an original point at its original height.  " +
              "The work runs in the background, so Rhino and Grasshopper stay usable; progress shows under the component.",
              "Utilities")
        {
            _jobs = new BackgroundJobs<Result>(this);
        }

        public override GH_Exposure Exposure => GH_Exposure.tertiary;

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddMeshParameter("Topography Mesh", "M", "The topography to decimate: a mesh seen from above (2.5D), such as one from " +
                "Import Topo, Mapbox Topography or AWS Topography.", GH_ParamAccess.item);
            pManager.AddGeometryParameter("Keep Regions", "R", "Where to keep full detail, as closed curves (every point inside is kept), " +
                "open curves or points (detail is finest near them).  Any number of regions works; the nearest one counts.  " +
                "Regions are seen from above, so their height does not matter.  " +
                "With no regions, the whole mesh is simplified to Tolerance.", GH_ParamAccess.list);
            pManager[1].Optional = true;
            pManager.AddNumberParameter("Tolerance", "T", "How far, up or down, the new mesh may stray from the original points at the edge " +
                "of the Keep Regions (everywhere, if there are none), in model units.  The default is 0.1 m.", GH_ParamAccess.item);
            pManager[2].Optional = true;
            pManager.AddNumberParameter("Max Tolerance", "MT", "How far the new mesh may stray from the original points from the Falloff " +
                "Distance outward, in model units.  The default is 2 m.", GH_ParamAccess.item);
            pManager[3].Optional = true;
            pManager.AddNumberParameter("Falloff Distance", "F", "The distance from the Keep Regions over which the tolerance grows from " +
                "Tolerance to Max Tolerance, in model units.  The default is 500 m.", GH_ParamAccess.item);
            pManager[4].Optional = true;
            pManager.AddCurveParameter("Falloff Curve", "FC", "The shape of the falloff: how the tolerance grows across the Falloff Distance.  " +
                "Draw it from left to right: its left end stands for the edge of the Keep Regions, its right end for the Falloff Distance; " +
                "its bottom for Tolerance and its top for Max Tolerance.  Only its shape counts: it is stretched to fit, so any size works.  " +
                "A curve that stays low at first and rises late keeps more detail near the regions; one that rises early drops detail sooner.  " +
                "The default is a straight line (the tolerance grows evenly).", GH_ParamAccess.item);
            pManager[5].Optional = true;
            pManager.AddBooleanParameter("Keep Outline", "KO", "Keep every point of the mesh's edges (the outer edge and the edges of any holes) " +
                "exactly as they are.  Turn this on when the decimated mesh must meet another mesh along its edge, for example tiles side by " +
                "side, or a site model cut to the same boundary.  Off (the default), the edges are simplified to the tolerance like the rest, " +
                "which keeps fewer points.", GH_ParamAccess.item, false);
            pManager[6].Optional = true;
            pManager.AddTextParameter("Image", "I", "Optional image file to drape on the decimated mesh in the preview and when baked, " +
                "such as the Image output of Slippy Raster or Mapbox Raster.  The decimated mesh keeps the texture coordinates of the " +
                "Topography Mesh, so an image draped on that (with the Image input of AWS, Mapbox or Import Topography) lines up " +
                "without an Image Frame.", GH_ParamAccess.item);
            pManager[7].Optional = true;
            pManager.AddCurveParameter("Image Frame", "IF", "Optional rectangle the image covers, such as the Image Frame output " +
                "of a raster component.  Only needed when the Topography Mesh has no texture coordinates, or to place the image anew.",
                GH_ParamAccess.item);
            pManager[8].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddMeshParameter("Decimated Mesh", "M", "The decimated mesh, made of triangles between original points.", GH_ParamAccess.item);
            pManager.AddTextParameter("Info", "I", "Points before and after, the largest and average height error left, and how long it took.", GH_ParamAccess.list);
        }

        /// <summary>What one background job hands back.</summary>
        private sealed class Result
        {
            public Mesh Mesh;
            public List<string> Info = new List<string>();
            public string Error;
        }

        private readonly BackgroundJobs<Result> _jobs;
        private bool _anyError;

        // ---- Progress preview: the surface so far, drawn in the viewport while a job runs (menu toggle, off by default) ----

        private bool _showPreview;
        private readonly Dictionary<string, Mesh> _previews = new Dictionary<string, Mesh>(); // latest preview of each running job
        private readonly object _previewLock = new object();
        private readonly HashSet<string> _keysThisSolve = new HashSet<string>();
        private static readonly Rhino.Display.DisplayMaterial PreviewMaterial = new Rhino.Display.DisplayMaterial(System.Drawing.Color.FromArgb(150, 170, 200), 0.3);

        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            Menu_AppendItem(menu, "Show Progress Preview", (s, e) =>
            {
                RecordUndoEvent("Show Progress Preview");
                _showPreview = !_showPreview;
                if (!_showPreview) ClearPreviews();
                ExpirePreview(true);
            }, true, _showPreview)
            .ToolTipText = "While it works, draw the surface so far in the viewport, about once a second.  It makes the work a little slower.";
        }

        public override bool Write(GH_IWriter writer)
        {
            writer.SetBoolean("ShowProgressPreview", _showPreview);
            return base.Write(writer);
        }

        public override bool Read(GH_IReader reader)
        {
            bool v = false;
            if (reader.TryGetBoolean("ShowProgressPreview", ref v)) _showPreview = v;
            return base.Read(reader);
        }

        private void ClearPreviews() { lock (_previewLock) _previews.Clear(); }

        private List<Mesh> CurrentPreviews() { lock (_previewLock) return _previews.Values.ToList(); }

        public override BoundingBox ClippingBox
        {
            get
            {
                var box = base.ClippingBox;
                foreach (var m in CurrentPreviews()) box.Union(m.GetBoundingBox(false));
                return box;
            }
        }

        // The draped image (Image input): the finished meshes drawn and baked with it.  Heron's DrapedImage, shared with
        // the topography components, does the work.
        private readonly DrapedImage _drape = new DrapedImage();

        public override void DrawViewportMeshes(IGH_PreviewArgs args)
        {
            if (!_drape.Any) base.DrawViewportMeshes(args);
            else if (!Hidden && !Locked) _drape.Draw(args);
            foreach (var m in CurrentPreviews()) args.Display.DrawMeshShaded(m, PreviewMaterial);
        }

        public override void DrawViewportWires(IGH_PreviewArgs args)
        {
            base.DrawViewportWires(args);
            foreach (var m in CurrentPreviews()) args.Display.DrawMeshWires(m, System.Drawing.Color.FromArgb(70, 90, 120));
        }

        public override void BakeGeometry(RhinoDoc doc, Rhino.DocObjects.ObjectAttributes att, List<Guid> obj_ids)
        {
            if (!_drape.Any) { base.BakeGeometry(doc, att, obj_ids); return; }
            if (doc == null || obj_ids == null) return;
            _drape.Bake(doc, att, obj_ids);
        }

        protected override void BeforeSolveInstance()
        {
            _drape.Clear();
            _anyError = false;
            _jobs.BeginSolve();
            _keysThisSolve.Clear();
            base.BeforeSolveInstance();
        }

        protected override void AfterSolveInstance()
        {
            _jobs.EndSolve();
            if (_jobs.AllDone) ClearPreviews(); // finished (or nothing running): the real meshes are shown instead
            else lock (_previewLock)            // previews of jobs that were replaced or stopped go too
                foreach (var k in _previews.Keys.Where(k => !_keysThisSolve.Contains(k)).ToList()) _previews.Remove(k);
            if (_jobs.Count == 0) Message = "";
            else if (!_jobs.AllDone) Message = _jobs.ProgressMessage();
            else Message = _anyError ? "Error" : "Done";
            base.AfterSolveInstance();
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            _jobs.CancelAll();
            base.RemovedFromDocument(document);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            Mesh mesh = null;
            var regionGoo = new List<IGH_GeometricGoo>();
            DA.GetData(0, ref mesh);
            DA.GetDataList(1, regionGoo);
            if (mesh == null || mesh.Vertices.Count < 3) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Topography Mesh is required."); return; }

            // Defaults are given in meters and turned into model units
            var doc = RhinoDoc.ActiveDoc;
            double perMeter = doc == null ? 1 : RhinoMath.UnitScale(UnitSystem.Meters, doc.ModelUnitSystem);
            double tol = 0.1 * perMeter, maxTol = 2 * perMeter, falloff = 500 * perMeter;
            DA.GetData(2, ref tol);
            DA.GetData(3, ref maxTol);
            DA.GetData(4, ref falloff);
            if (tol <= 0) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Tolerance must be more than 0."); return; }
            if (maxTol < tol)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Max Tolerance is less than Tolerance, so Tolerance was used for both.");
                maxTol = tol;
            }
            if (falloff < 0) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Falloff Distance must be 0 or more."); return; }
            Curve falloffCurve = null;
            DA.GetData(5, ref falloffCurve);
            bool keepOutline = false;
            DA.GetData(6, ref keepOutline);
            double[] shape = null;
            if (falloffCurve != null)
            {
                shape = FalloffShape(falloffCurve);
                if (shape == null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "The Falloff Curve has no width (left to right), so a straight line was used.");
            }

            // The regions as flat polylines (read here on the UI thread; the job only gets plain numbers)
            var regions = new List<TopographyDecimator.Region>();
            double curveTol = doc?.ModelAbsoluteTolerance ?? 0.01;
            foreach (var goo in regionGoo)
            {
                if (goo == null) continue;
                // Points first, but only real points: some other types (rectangles, for one) also turn into a point (their
                // center) when asked, so curves are tried before anything else is taken as a point
                if (goo is GH_Point ghp) { regions.Add(new TopographyDecimator.Region(new[] { ghp.Value }, false)); continue; }
                Curve crv = null;
                if (GH_Convert.ToCurve(goo, ref crv, GH_Conversion.Both) && crv != null)
                {
                    var flat = crv.DuplicateCurve();
                    flat.Transform(Transform.PlanarProjection(Plane.WorldXY));
                    if (!flat.TryGetPolyline(out Polyline pl))
                    {
                        var plc = flat.ToPolyline(curveTol, RhinoMath.ToRadians(2), 0, 0);
                        if (plc == null || !plc.TryGetPolyline(out pl)) { AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "A keep region could not be read and was skipped."); continue; }
                    }
                    bool closed = crv.IsClosed;
                    if (closed && pl.Count > 1 && pl[0].DistanceTo(pl[pl.Count - 1]) < curveTol) pl.RemoveAt(pl.Count - 1);
                    regions.Add(new TopographyDecimator.Region(pl, closed));
                    continue;
                }
                if (goo.CastTo(out Point3d pt)) { regions.Add(new TopographyDecimator.Region(new[] { pt }, false)); continue; }
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Keep Regions takes curves and points; a " + goo.TypeName + " was skipped.");
            }

            // Everything that changes the result, so the same inputs reuse the finished job
            string key = string.Join("|", MeshKey(mesh), keepOutline ? "keepOutline" : "simplifyOutline", F(tol), F(maxTol), F(falloff), shape == null ? "line" : string.Join(",", shape.Select(F)),
                string.Join(";", regions.Select(r => (r.Closed ? "c" : "o") + r.X.Length + ":" + F(r.X.Sum()) + "," + F(r.Y.Sum()) + "," + F(r.MinX) + "," + F(r.MaxY))));

            _keysThisSolve.Add(key);
            var source = mesh.DuplicateMesh(); // the job's own copy
            bool done = _jobs.Get(key, (ct, progress) =>
                {
                    var job = new TopographyDecimator
                    {
                        Source = source, Regions = regions, Tolerance = tol, MaxTolerance = maxTol, Falloff = falloff, FalloffShape = shape, KeepOutline = keepOutline,
                        WantPreview = () => _showPreview, // read each time, so the menu toggle works during a run
                        Preview = pm =>
                        {
                            if (ct.IsCancellationRequested) return;
                            lock (_previewLock) _previews[key] = pm;
                            // Redraw on the UI thread (the job itself runs in the background)
                            RhinoApp.InvokeOnUiThread((Action)(() => { if (_showPreview) Rhino.RhinoDoc.ActiveDoc?.Views.Redraw(); }));
                        }
                    };
                    job.Run(progress, ct);
                    return new Result { Mesh = job.Result, Info = job.Info };
                },
                ex => new Result { Error = ex.Message, Info = { "Error: " + ex.Message } },
                out Result result, out string progressText);

            if (!done) { DA.SetDataList(1, new[] { "Working in the background: " + progressText }); return; }
            lock (_previewLock) _previews.Remove(key);
            DA.SetDataList(1, result.Info);
            if (result.Error != null) { _anyError = true; AddRuntimeMessage(GH_RuntimeMessageLevel.Error, result.Error); return; }
            // A copy for each solve, so a new Image or Image Frame never changes the finished job's own mesh
            var outMesh = result.Mesh.DuplicateMesh();
            string image = null;
            Curve frameInput = null;
            DA.GetData(7, ref image);
            DA.GetData(8, ref frameInput);
            Polyline frame = null;
            if (frameInput != null)
            {
                frame = ImageFrame.FromCurve(frameInput);
                if (frame == null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Image Frame must be a rectangle (four corners).");
            }
            if (!string.IsNullOrWhiteSpace(image) && frame == null && outMesh.TextureCoordinates.Count != outMesh.Vertices.Count)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "The Topography Mesh has no texture coordinates, so the Image needs an Image Frame.");
            string imageWarning = _drape.Add(outMesh, frame, image);
            if (imageWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, imageWarning);
            DA.SetData(0, outMesh);
        }

        private static string F(double v) => v.ToString("R", CultureInfo.InvariantCulture);

        /// <summary>
        /// The Falloff Curve as a table of 257 heights from 0 to 1, for 257 evenly spaced steps from its left end to its right
        /// end (seen from above, in x and y of the world).  The curve is stretched to fill a unit square first, so only its
        /// shape counts.  A curve that doubles back is read along its length, keeping the highest value at each step.
        /// Null if the curve has no width.
        /// </summary>
        private static double[] FalloffShape(Curve c)
        {
            var box = c.GetBoundingBox(true);
            double w = box.Max.X - box.Min.X, h = box.Max.Y - box.Min.Y;
            if (w <= RhinoMath.ZeroTolerance) return null;
            const int steps = 256;
            var table = new double[steps + 1];
            for (int i = 0; i <= steps; i++) table[i] = double.NaN;
            // Many points along the curve, each dropped into the step it falls in
            var ts = c.DivideByCount(steps * 8, true);
            if (ts == null) return null;
            foreach (double t in ts)
            {
                var p = c.PointAt(t);
                int i = (int)Math.Round((p.X - box.Min.X) / w * steps);
                double v = h > RhinoMath.ZeroTolerance ? (p.Y - box.Min.Y) / h : 0;
                if (double.IsNaN(table[i]) || v > table[i]) table[i] = v;
            }
            // Fill any empty steps from their neighbors (a straight line between them)
            int last = -1;
            for (int i = 0; i <= steps; i++)
            {
                if (double.IsNaN(table[i])) continue;
                if (last < 0) for (int k = 0; k < i; k++) table[k] = table[i];
                else for (int k = last + 1; k < i; k++) table[k] = table[last] + (table[i] - table[last]) * (k - last) / (i - last);
                last = i;
            }
            for (int k = last + 1; k <= steps; k++) table[k] = table[last];
            return table;
        }

        /// <summary>
        /// A short fingerprint (checksum) of a mesh, so the same mesh reuses a finished job: its counts, then Rhino's own
        /// DataCRC, a CRC (cyclic redundancy check) of the whole mesh: vertices, faces, normals, colors and texture coordinates.
        /// About 0.17 s for 2.5 million points.
        /// </summary>
        private static string MeshKey(Mesh m) => m.Vertices.Count + "v" + m.Faces.Count + "f" + m.DataCRC(0).ToString("x");

        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_decimate_topography;

        public override Guid ComponentGuid => new Guid("C4E8A2D1-6F3B-4B97-8E15-3A9D7C0B52E6");
    }
}
