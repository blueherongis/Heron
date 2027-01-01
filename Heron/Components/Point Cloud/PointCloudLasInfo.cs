using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Parameters;
using Rhino.Collections;
using Rhino.Geometry;

namespace Heron
{
    /// <summary>Shows the LAS data that Import LAZ keeps in a point cloud, including one that was baked and referenced back from Rhino.</summary>
    ///Rhino's Properties panel does not show a point cloud's user dictionary, so this component reads it.  It changes nothing.
    ///What the user dictionary holds is listed above the LasCloudData class in PointCloud/LasCloudData.cs.
    public class PointCloudLasInfo : HeronComponent
    {
        public PointCloudLasInfo()
          : base("Point Cloud LAS Info", "PCLasInfo",
              "Show the LAS data a point cloud from Import LAZ or Import LAZ Lite carries: the file it came from, its point format, SRS and VLRs, " +
              "which fields each point keeps, and how many points still have their LAS data.  Works on baked point clouds referenced back from Rhino.", "Point Cloud")
        {
        }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddParameter(new Param_PointCloud(), "Point Cloud", "pointCloud", "Point cloud to look at.", GH_ParamAccess.item);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Info", "info", "A summary of the LAS data the point cloud carries.", GH_ParamAccess.list);
            pManager.AddTextParameter("Fields", "fields", "The LAS fields kept for each point.  Empty if Keep LAS Data was off.", GH_ParamAccess.list);
            pManager.AddTextParameter("Classes", "classes", "The classifications of the points that have LAS data, with their point counts.", GH_ParamAccess.list);
            pManager.AddTextParameter("SRS", "SRS", "The spatial reference system of the file the points came from.", GH_ParamAccess.item);
            pManager.AddIntegerParameter("Points With LAS Data", "lasPoints", "How many of the cloud's points have their LAS data.  " +
                "Points from another cloud, or whose point values were changed, do not.", GH_ParamAccess.item);
        }

        ///The names of the per-point lists in the user dictionary, and the names shown for them.  Where Color Point Cloud can color by a
        ///field, the same name is used, so a field from this list can be typed into its Color By.
        private static readonly (string Key, string Name)[] FieldNames =
        {
            ("Intensity", "Intensity"), ("ReturnNumber", "Return Number"), ("NumberOfReturns", "Number of Returns"),
            ("Classification", "Classification"), ("ClassificationFlags", "Classification Flags"), ("ScanFlags", "Scan Flags"),
            ("ScanAngle", "Scan Angle"), ("UserData", "User Data"), ("PointSourceId", "Point Source ID"), ("GpsTime", "GPS Time"),
            ("Red", "Color"), ("Nir", "NIR"), ("WavePacket", "Wave Packet"), ("ExtraBytes", "Extra Bytes")
        };

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            ///Steps: 1. the cloud, 2. the file details, 3. each point's data, 4. the outputs
            PointCloud cloud = null;
            if (!DA.GetData(0, ref cloud) || cloud == null) return;

            var info = new List<string> { "Points in the cloud: " + cloud.Count.ToString("N0") };

            ///Step 2: the file details are there whether or not Keep LAS Data was on
            var fileData = LasCloudData.GetFileData(cloud);
            if (fileData == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "This point cloud has no LAS data.  Only point clouds from Import LAZ or Import LAZ Lite carry it.");
                DA.SetDataList(0, info);
                DA.SetData(4, 0);
                return;
            }
            var file = LasFileInfo.FromDictionary(fileData);
            string srs = fileData.GetString("SRS", "");
            info.Add("Source: " + file.Source);
            info.Add("LAS version " + file.VersionMajor + "." + file.VersionMinor + ", point format " + file.PointFormat +
                " (" + file.RecordLength + " bytes per point)" + (string.IsNullOrEmpty(file.SystemIdentifier) ? "" : ", made by " + file.SystemIdentifier));
            info.Add("Scale: " + file.Scale + "  Offset: " + file.Offset);
            ///A WKT can be long, so only its name is shown here; the SRS output has all of it
            info.Add("SRS: " + (string.IsNullOrEmpty(srs) ? "none in the file" : SrsName(srs)));
            info.Add(LasCloudData.TryGetPlacement(fileData, out _, out string heronSrs, out _)
                ? "Placed in the model with the EarthAnchorPoint and HeronSRS " + SrsName(heronSrs) + " (Import LAZ)"
                : "In the file's own coordinates (Import LAZ Lite)");

            ///Step 3: each point's data.  Get works out which points still have their data, from their IDs (point values).
            var data = LasCloudData.Get(cloud, out int[] indexes, out int missing);
            var fields = new List<string>();
            var classes = new List<string>();
            int withData = 0;
            if (data == null)
            {
                info.Add("Each point's LAS data: not kept (Keep LAS Data was off).  Point values are intensity.");
            }
            else
            {
                withData = cloud.Count - missing;
                info.Add("Points with their LAS data: " + withData.ToString("N0") + (missing > 0 ? ", without: " + missing.ToString("N0") +
                    " (Export LAZ writes only their location and color)" : ""));
                fields = FieldNames.Where(f => data.ContainsKey(f.Key)).Select(f => f.Name).ToList();
                info.Add("Fields: " + string.Join(", ", fields));

                ///Count each class among the points that have data.  counts[c] is the number of points in class c.
                var classification = LasCloudData.Bytes(data, "Classification");
                if (classification != null)
                {
                    var counts = new int[256];
                    foreach (int k in indexes) if (k >= 0 && k < classification.Length) counts[classification[k]]++;
                    for (int c = 0; c < 256; c++)
                        if (counts[c] > 0) classes.Add(c + " " + LasFormat.ClassName(c, file.PointFormat) + ": " + counts[c].ToString("N0") + " points");
                }
            }

            info.Add("VLRs: " + file.Vlrs.Count);
            info.AddRange(file.Vlrs.Select(v => "  " + LasText.Describe(v, "VLR")));
            if (classes.Count > 0)
            {
                info.Add("-----Points by Classification-----");
                info.AddRange(classes);
            }

            ///Step 4
            if (missing > 0) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, missing.ToString("N0") + " points have no LAS data in this point cloud.  " +
                "They may have come from another point cloud, or their point values were changed.");
            DA.SetDataList(0, info);
            DA.SetDataList(1, fields);
            DA.SetDataList(2, classes);
            DA.SetData(3, srs);
            DA.SetData(4, withData);
        }

        /// <summary>The name in a WKT, such as WGS 84 from GEOGCS["WGS 84",...], or the text itself if it is short, such as EPSG:32610.</summary>
        private static string SrsName(string srs)
        {
            int start = srs.IndexOf("[\"", StringComparison.Ordinal);
            int end = start < 0 ? -1 : srs.IndexOf('"', start + 2);
            if (end > start) return srs.Substring(start + 2, end - start - 2);
            return srs.Length > 100 ? srs.Substring(0, 100) + "..." : srs;
        }

        public override GH_Exposure Exposure => GH_Exposure.secondary;

        protected override Bitmap Icon => Properties.Resources.icon_point_cloud_las_info;

        public override Guid ComponentGuid => new Guid("D1E57850-AC85-4992-BEBD-4AC6F23CB487");
    }
}
