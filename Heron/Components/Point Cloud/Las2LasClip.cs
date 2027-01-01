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
              "Point Cloud")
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
            ///Steps: 1. the inputs, 2. the boundary, 3. start the clip in the background or pick up its result, 4. the outputs.
            ///The clip itself is in PointCloud/LasClipCore.cs.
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
            DA.GetData(2, ref zRange);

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

            ///Step 2: boxes, Breps and curves become plain numbers (see PointCloud/LasBoundary.cs)
            var clipBoundary = LasBoundary.FromInputs(this, boundary, zRange);
            if (clipBoundary == null) return;

            ///The key holds everything that changes the result, including the source file's time
            string key = string.Join("|", filename, File.GetLastWriteTimeUtc(filename).Ticks, output, clipBoundary.Key);

            ///Step 3.  The code inside Task.Run(() => { ... }) runs on a background thread when Run is on.
            var result = runs.Get(key, run ? cancel => System.Threading.Tasks.Task.Run(() =>
            {
                var started = DateTime.UtcNow;
                try
                {
                    var clip = LasClipCore.Clip(filename, output, clipBoundary.MinX, clipBoundary.MinY, clipBoundary.MaxX, clipBoundary.MaxY,
                        clipBoundary.MinZ, clipBoundary.MaxZ, clipBoundary.Rings, null, cancel);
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

            ///Step 4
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

        public override GH_Exposure Exposure => GH_Exposure.tertiary;

        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_las2las_clip;

        public override Guid ComponentGuid => new Guid("2CB61DB7-D124-4EFF-86C8-05DAD4F9B38B");
    }
}
