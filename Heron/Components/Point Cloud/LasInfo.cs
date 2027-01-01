using System;
using System.Collections.Generic;
using System.IO;
using Grasshopper.Kernel;
using Rhino.Geometry;

namespace Heron
{
    /// <summary>Runs lasinfo from LAStools on a LAS or LAZ file.  Grasshopper stays usable while it runs.</summary>
    public class LasInfo : HeronComponent, IUsesHeronSrs
    {
        public LasInfo()
          : base("Las Info", "LasInfo",
              "Detailed information about a LAS or LAZ file, from lasinfo in LAStools by rapidlasso GmbH.",
              "Point Cloud")
        {
            runs = new LasToolsRuns(this);
        }

        protected override void RegisterInputParams(GH_Component.GH_InputParamManager pManager)
        {
            pManager.AddTextParameter("LAS/LAZ Point File", "filePath", "File location of the LAS or LAZ file.", GH_ParamAccess.item);
            pManager.AddTextParameter("Options", "options", "Optional lasinfo options, such as -cd to compute the point density, or -h to list them all in Info.  " +
                "Do not include -i, the file is already given.  Put paths with spaces in double quotes.  " +
                "See https://github.com/LAStools/LAStools/blob/master/bin/lasinfo_README.md", GH_ParamAccess.item);
            pManager[1].Optional = true;
        }

        protected override void RegisterOutputParams(GH_Component.GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Info", "info", "The lasinfo report.", GH_ParamAccess.item);
            pManager.AddBoxParameter("Extents", "extents", "Bounding box of the points, from the file's header, in the file's own coordinates.", GH_ParamAccess.item);
            pManager.AddBoxParameter("Model Extents", "modelExtents", "Bounding box of the points in the model, where Import LAZ places them with Heron's SRS " +
                "and Rhino's EarthAnchorPoint.  Use it to draw boundaries for Import LAZ.  Empty if the EarthAnchorPoint is not set or the file has no SRS.", GH_ParamAccess.item);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            ///Steps: 1. the file, 2. the extents from the header, at once, 3. start lasinfo in the background or pick up its report
            string filename = string.Empty;
            if (!DA.GetData(0, ref filename)) return;
            if (!File.Exists(filename))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Cannot find " + filename);
                return;
            }

            ///The extents come straight from the header, which is quick to read and does not wait for lasinfo
            var extents = ReadExtents(filename, out string srs);
            if (extents.IsValid)
            {
                DA.SetData(1, new Box(extents));
                ///Where Import LAZ would place the points in the model, so boundaries for Import LAZ can be drawn from it
                var modelExtents = ImportLazBase.ModelExtents(this, extents, srs, out string why);
                if (modelExtents.IsValid) DA.SetData(2, new Box(modelExtents));
                else AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "No Model Extents because " + why);
            }

            string options = string.Empty;
            DA.GetData(1, ref options);

            ///Step 3: -stdout makes lasinfo print its report to the output stream instead of the error stream
            var arguments = new List<string> { "-i", filename, "-stdout" };
            arguments.AddRange(LasTools.SplitOptions(options));

            ///The file's time is part of the key, so a changed file is read again
            string key = string.Join("\n", arguments) + "\n" + File.GetLastWriteTimeUtc(filename).Ticks;
            var result = runs.Get(key, cancel => LasTools.RunAsync("lasinfo", arguments, cancel), out string failure);

            if (failure != null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, failure); return; }
            if (result == null) return; // still running

            result.AddMessages(this, "lasinfo");
            ///lasinfo prints its help and version where it prints messages, not with the report
            DA.SetData(0, LasTools.AsksForHelp(arguments) ? result.Errors : result.Output);
        }

        /// <summary>The bounding box in the file's header, or an invalid box if the file has none, and the file's SRS.</summary>
        ///Reading the header with LASzip takes a moment, while lasinfo can take seconds for a big file
        private static BoundingBox ReadExtents(string filename, out string srs)
        {
            srs = "";
            var reader = new LASzip.Net.laszip();
            try
            {
                if (reader.open_reader(filename, out bool _) != 0) return BoundingBox.Unset;
                var h = reader.header;
                var box = new BoundingBox(h.min_x, h.min_y, h.min_z, h.max_x, h.max_y, h.max_z);
                srs = LasText.Srs(LasFileInfo.FromReader(reader, filename).Vlrs);
                bool empty = LasParallelReader.PointCount(reader) == 0 || (h.min_x == 0 && h.max_x == 0 && h.min_y == 0 && h.max_y == 0);
                reader.close_reader();
                return empty ? BoundingBox.Unset : box;
            }
            catch (Exception)
            {
                return BoundingBox.Unset;
            }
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

        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_las_info;

        public override Guid ComponentGuid => new Guid("A86AF936-3CCF-497A-A19F-DA8DF38C665D");
    }
}
