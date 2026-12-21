using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace Heron
{
    /// <summary>
    /// Clips a LAS or LAZ file to a box or to closed curves and writes the points inside to a new file.  Uses Heron's LASzip library
    /// rather than a LAStools program, because las2las only clips to boxes.  Grasshopper stays usable while it runs.
    /// </summary>
    public class Las2LasClip : HeronComponent
    {
        public Las2LasClip()
          : base("Las2Las Clip", "Las2LasClip",
              "Clip a LAS or LAZ file to a box or closed curves, keeping every point's attributes and the file's coordinate system.",
              "LAStools")
        {
            runs = new LasToolsRuns(this);
        }

        protected override void RegisterInputParams(GH_Component.GH_InputParamManager pManager)
        {
            pManager.AddTextParameter("LAS/LAZ Point File", "filePath", "File location of the LAS or LAZ source.", GH_ParamAccess.item);
            pManager.AddGeometryParameter("Clipping Boundary", "boundary", "A box or Brep, whose bounding box is used, or closed curves, " +
                "which are seen from above.  Curves inside other curves are holes.  Use the file's own coordinates, as Import LAZ does.", GH_ParamAccess.list);
            pManager.AddIntervalParameter("Height Range", "zRange", "Optional range of heights to keep.  " +
                "For a box or Brep, its own heights are used if this is not given.", GH_ParamAccess.item);
            pManager.AddTextParameter("Output File", "outputFile", "Optional file to write.  The extension sets the format, .laz or .las.  " +
                "If not given, a .laz file ending in _clipped is written next to the source.", GH_ParamAccess.item);
            pManager.AddBooleanParameter("Run", "run", "Clip the file and write the output file.", GH_ParamAccess.item, false);
            pManager[2].Optional = true;
            pManager[3].Optional = true;
        }

        protected override void RegisterOutputParams(GH_Component.GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Output File", "outputFile", "The clipped file.", GH_ParamAccess.item);
            pManager.AddTextParameter("Info", "info", "How many points were read and kept.", GH_ParamAccess.item);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            string filename = string.Empty;
            if (!DA.GetData(0, ref filename)) return;
            if (!File.Exists(filename))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Cannot find " + filename);
                return;
            }

            var boundary = new List<IGH_GeometricGoo>();
            if (!DA.GetDataList(1, boundary)) return;

            Interval zRange = Interval.Unset;
            bool hasZ = DA.GetData(2, ref zRange) && zRange.IsValid;

            string output = string.Empty;
            DA.GetData(3, ref output);
            if (string.IsNullOrWhiteSpace(output))
                output = Path.Combine(Path.GetDirectoryName(filename), Path.GetFileNameWithoutExtension(filename) + "_clipped.laz");
            if (!output.EndsWith(".laz", StringComparison.OrdinalIgnoreCase) && !output.EndsWith(".las", StringComparison.OrdinalIgnoreCase))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "The output file must end in .laz or .las.");
                return;
            }
            if (!Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(output))))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "The folder for " + output + " does not exist.");
                return;
            }
            if (string.Equals(Path.GetFullPath(output), Path.GetFullPath(filename), StringComparison.OrdinalIgnoreCase))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "The output file cannot be the source file.");
                return;
            }

            bool run = false;
            DA.GetData(4, ref run);

            ///Closed curves become outlines seen from above; anything else adds its bounding box
            double tolerance = Rhino.RhinoDoc.ActiveDoc?.ModelAbsoluteTolerance ?? 0.01;
            var rings = new List<double[]>();
            var bbox = BoundingBox.Empty;
            bool hasCurves = false, hasBoxes = false;
            foreach (var goo in boundary)
            {
                if (goo == null) continue;
                if (goo.CastTo(out Curve curve) && curve != null)
                {
                    if (!curve.IsClosed)
                    {
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Skipped a curve that is not closed.");
                        continue;
                    }
                    var polyline = curve.ToPolyline(tolerance, Rhino.RhinoMath.ToRadians(1), 0, 0);
                    if (polyline == null || !polyline.TryGetPolyline(out Polyline pl) || pl.Count < 4) continue;
                    var ring = new double[(pl.Count - 1) * 2];
                    for (int i = 0; i < pl.Count - 1; i++) { ring[2 * i] = pl[i].X; ring[2 * i + 1] = pl[i].Y; }
                    rings.Add(ring);
                    bbox.Union(curve.GetBoundingBox(true));
                    hasCurves = true;
                }
                else
                {
                    var gb = goo.Boundingbox;
                    if (!gb.IsValid) continue;
                    bbox.Union(gb);
                    hasBoxes = true;
                }
            }
            if (hasCurves && hasBoxes)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Use either closed curves or boxes and Breps as the boundary, not both.");
                return;
            }
            if (!bbox.IsValid || (hasCurves && rings.Count == 0))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "No usable clipping boundary.  Use a box, a Brep or closed curves.");
                return;
            }
            double minZ = hasZ ? zRange.Min : hasCurves ? double.NegativeInfinity : bbox.Min.Z;
            double maxZ = hasZ ? zRange.Max : hasCurves ? double.PositiveInfinity : bbox.Max.Z;
            double minX = bbox.Min.X, minY = bbox.Min.Y, maxX = bbox.Max.X, maxY = bbox.Max.Y;

            ///The key holds everything that changes the result, including the source file's time
            string key = string.Join("|", filename, File.GetLastWriteTimeUtc(filename).Ticks, output, minX, minY, maxX, maxY, minZ, maxZ,
                string.Join(";", rings.Select(r => string.Join(",", r))));

            var result = runs.Get(key, run ? cancel => System.Threading.Tasks.Task.Run(() =>
            {
                var started = DateTime.UtcNow;
                try
                {
                    var clip = LasClipCore.Clip(filename, output, minX, minY, maxX, maxY, minZ, maxZ, hasCurves ? rings : null, null, cancel);
                    return new LasToolsResult
                    {
                        StartedUtc = started,
                        Output = "Read " + clip.Read.ToString("N0") + " points and kept " + clip.Kept.ToString("N0") + ".",
                        Errors = string.Join("\n", clip.Warnings.Select(w => "WARNING: " + w))
                    };
                }
                catch (Exception)
                {
                    ///Do not leave a half-written file behind
                    try { File.Delete(output); } catch (Exception) { }
                    throw;
                }
            }, cancel) : null, out string failure);

            if (failure != null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, failure); return; }
            if (result == null) return; // not run yet, or still running

            result.AddMessages(this, "Clip");
            DA.SetData(1, result.Output);
            if (File.Exists(output)) DA.SetData(0, output);
            if (result.Output.EndsWith("kept 0."))
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "No points are inside the boundary.");
        }

        private readonly LasToolsRuns runs;

        protected override void BeforeSolveInstance()
        {
            base.BeforeSolveInstance();
            runs.BeforeSolution();
        }

        protected override void AfterSolveInstance()
        {
            runs.AfterSolution();
            base.AfterSolveInstance();
        }

        public override GH_Exposure Exposure => GH_Exposure.primary;

        protected override System.Drawing.Bitmap Icon => Properties.Resources.shp;

        public override Guid ComponentGuid => new Guid("2CB61DB7-D124-4EFF-86C8-05DAD4F9B38B");
    }
}
