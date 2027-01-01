using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using Rhino.Collections;
using Rhino.Geometry;

namespace Heron
{
    /// <summary>Colors a point cloud by its colors, height, point values or any of the LAS data that Import LAZ keeps.</summary>
    ///How it works: each point gets a number for the chosen field (its height, intensity, class and so on).  The numbers are
    ///spread over the gradient's colors, from the bottom of the range to the top, and a new cloud is made with those colors.
    ///The points, their values (IDs) and the LAS data are copied unchanged, so Export LAZ still writes the original file's data.
    public class ColorPointCloud : HeronComponent
    {
        public ColorPointCloud()
          : base("Color Point Cloud", "ColorPC",
              "Color a point cloud by a field, such as elevation, intensity or classification, using a gradient of colors.  " +
              "Fields other than Elevation and Point Value need a point cloud from Import LAZ or Import LAZ Lite with Keep LAS Data on.", "Point Cloud")
        {
        }

        ///The choices for Color By
        private static readonly string[] Fields =
        {
            "Color", "Elevation", "Intensity", "Classification", "Return Number", "Number of Returns", "GPS Time", "Scan Angle",
            "Point Source ID", "User Data", "NIR", "Point Value"
        };

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddParameter(new Param_PointCloud(), "Point Cloud", "pointCloud", "Point cloud to color.", GH_ParamAccess.item);
            pManager.AddTextParameter("Color By", "colorBy", "The field to color by: " + string.Join(", ", Fields) + ".  " +
                "Color puts back the colors from the LAS or LAZ file.", GH_ParamAccess.item, "Elevation");
            pManager.AddColourParameter("Gradient", "gradient", "Colors from the lowest to the highest value, spaced evenly.  " +
                "Classification uses the usual colors for each class if no colors are given, and the others go from blue to red.", GH_ParamAccess.list);
            pManager.AddIntervalParameter("Range", "range", "The values that the gradient spans.  Values outside it get the first or last color.  " +
                "If not given, the lowest and highest values in the point cloud are used.", GH_ParamAccess.item);
            pManager[2].Optional = true;
            pManager[3].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddParameter(new Param_PointCloud(), "Point Cloud", "pointCloud", "The colored point cloud.  Its points, point values and LAS data are unchanged.", GH_ParamAccess.item);
            pManager.AddIntervalParameter("Range", "range", "The values that the gradient spans.", GH_ParamAccess.item);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            ///Steps: 1. the inputs, 2. which field, 3. each point's LAS data, 4. the colors, 5. the new point cloud
            PointCloud cloud = null;
            if (!DA.GetData(0, ref cloud) || cloud == null) return;
            string colorBy = "Elevation";
            DA.GetData(1, ref colorBy);
            var gradient = new List<Color>();
            DA.GetDataList(2, gradient);
            Interval range = Interval.Unset;
            bool rangeGiven = DA.GetData(3, ref range);

            ///Step 2: match what was typed to a field, ignoring case, spaces and punctuation, so "gps time" finds "GPS Time".  Z means Elevation.
            string field = Fields.FirstOrDefault(f => Simple(f) == Simple(colorBy) || (Simple(colorBy) == "z" && f == "Elevation"));
            if (field == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Cannot color by '" + colorBy + "'.  Use one of: " + string.Join(", ", Fields) + ".");
                return;
            }

            int n = cloud.Count;
            var points = cloud.GetPoints();
            ///Step 3: indexes says where each point's data is, found from its ID, so this works after points are removed or reordered
            var data = LasCloudData.Get(cloud, out int[] indexes, out int missing);
            if (data != null && missing > 0 && field != "Elevation" && field != "Point Value")
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, missing.ToString("N0") + " points have no LAS data in this point cloud, so they are gray.");

            ///Step 4
            Color[] colors;
            if (field == "Color")
            {
                colors = FileColors(cloud, data, indexes, out string problem);
                if (colors == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, problem); return; }
            }
            else
            {
                var values = Values(field, cloud, points, data, indexes, out string problem);
                if (values == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, problem); return; }
                ///Without a Range, use the lowest and highest values (NaN means a point with no value, and is skipped)
                if (!rangeGiven)
                {
                    double min = double.MaxValue, max = double.MinValue;
                    foreach (double v in values) if (!double.IsNaN(v)) { if (v < min) min = v; if (v > max) max = v; }
                    range = min <= max ? new Interval(min, max) : new Interval(0, 1);
                }
                bool classes = field == "Classification" && gradient.Count == 0;
                if (gradient.Count == 0) gradient = new List<Color> { Color.FromArgb(43, 131, 186), Color.FromArgb(171, 221, 164), Color.FromArgb(255, 255, 191), Color.FromArgb(253, 174, 97), Color.FromArgb(215, 25, 28) };
                colors = classes ? ByClass(values) : ByGradient(values, gradient, range);
                DA.SetData(1, range);
            }

            ///A new cloud is made from arrays, which is much faster than setting each point's color
            ///Step 5
            var colored = new PointCloud();
            var normals = cloud.ContainsNormals ? cloud.GetNormals() : new Vector3d[n];
            var pointValues = cloud.ContainsPointValues ? cloud.GetPointValues() : new double[n];
            colored.AddRange(points, normals, colors, pointValues);
            if (!cloud.ContainsNormals) colored.ClearNormals();
            if (!cloud.ContainsPointValues) colored.ClearPointValues();
            ///Copy the LAS data, so Export LAZ and other Color Point Cloud components can still use it
            colored.UserDictionary.AddContentsFrom(cloud.UserDictionary);
            DA.SetData(0, new GH_PointCloud(colored));
        }

        ///Only the letters, in lower case: "GPS Time" and "gps_time" both become "gpstime"
        private static string Simple(string text) => new string((text ?? "").Where(char.IsLetter).ToArray()).ToLowerInvariant();

        ///The color for points that have no value for the field
        private static readonly Color Gray = Color.FromArgb(128, 128, 128);

        /// <summary>Each point's value for a field, NaN where it has none, or null with the reason.</summary>
        private static double[] Values(string field, PointCloud cloud, Point3d[] points, ArchivableDictionary data, int[] indexes, out string problem)
        {
            problem = null;
            int n = points.Length;
            var values = new double[n];
            if (field == "Elevation")
            {
                for (int i = 0; i < n; i++) values[i] = points[i].Z;
                return values;
            }
            ///Without Keep LAS Data, Import LAZ puts each point's intensity in its point value, so that is used for Intensity
            if (field == "Point Value" || (field == "Intensity" && data == null && LasCloudData.GetFileData(cloud) != null))
            {
                ///Without Keep LAS Data, Import LAZ puts intensity in each point's value
                if (!cloud.ContainsPointValues) { problem = "The point cloud has no point values."; return null; }
                return cloud.GetPointValues();
            }
            if (data == null)
            {
                problem = "Coloring by " + field + " needs a point cloud from Import LAZ or Import LAZ Lite with Keep LAS Data on.";
                return null;
            }

            ///get is a small function that gives the value at position k in the chosen field's list.  Picking it once here, rather
            ///than checking the field for every point, keeps the loop below quick.
            Func<int, double> get = null;
            switch (field)
            {
                case "Intensity": { var a = LasCloudData.Shorts(data, "Intensity"); if (a != null) get = k => (ushort)a[k]; break; }
                case "Classification": { var a = LasCloudData.Bytes(data, "Classification"); if (a != null) get = k => a[k]; break; }
                case "Return Number": { var a = LasCloudData.Bytes(data, "ReturnNumber"); if (a != null) get = k => a[k]; break; }
                case "Number of Returns": { var a = LasCloudData.Bytes(data, "NumberOfReturns"); if (a != null) get = k => a[k]; break; }
                case "GPS Time": { var a = LasCloudData.Doubles(data, "GpsTime"); if (a != null) get = k => a[k]; break; }
                case "Scan Angle":
                    {
                        ///Formats 6 and up store the angle in steps of 0.006 degrees
                        var a = LasCloudData.Shorts(data, "ScanAngle");
                        double step = data.GetInteger("PointFormat", 0) >= 6 ? 0.006 : 1;
                        if (a != null) get = k => a[k] * step;
                        break;
                    }
                case "Point Source ID": { var a = LasCloudData.Shorts(data, "PointSourceId"); if (a != null) get = k => (ushort)a[k]; break; }
                case "User Data": { var a = LasCloudData.Bytes(data, "UserData"); if (a != null) get = k => a[k]; break; }
                case "NIR": { var a = LasCloudData.Shorts(data, "Nir"); if (a != null) get = k => (ushort)a[k]; break; }
            }
            if (get == null)
            {
                problem = "The point cloud's LAS data has no " + field + ".";
                return null;
            }
            ///A point without LAS data (indexes[i] is -1) gets NaN, "not a number", and is colored gray
            for (int i = 0; i < n; i++) values[i] = indexes[i] >= 0 ? get(indexes[i]) : double.NaN;
            return values;
        }

        /// <summary>The colors from the file, or the cloud's own colors for points without LAS data.</summary>
        private static Color[] FileColors(PointCloud cloud, ArchivableDictionary data, int[] indexes, out string problem)
        {
            problem = null;
            var red = data == null ? null : LasCloudData.Shorts(data, "Red");
            var green = data == null ? null : LasCloudData.Shorts(data, "Green");
            var blue = data == null ? null : LasCloudData.Shorts(data, "Blue");
            if (red == null || green == null || blue == null)
            {
                problem = data == null ? "Coloring by Color needs a point cloud from Import LAZ or Import LAZ Lite with Keep LAS Data on."
                    : "The point cloud's LAS data has no colors.";
                return null;
            }
            bool sixteenBit = red.Any(v => (ushort)v > 255) || green.Any(v => (ushort)v > 255) || blue.Any(v => (ushort)v > 255);
            ///LAS colors may be 0-65,535 or 0-255; shifting right by 8 bits divides by 256
            int shift = sixteenBit ? 8 : 0;
            ///Getting a cloud's colors is slow, so only when some points need them
            var own = cloud.ContainsColors && indexes.Any(k => k < 0) ? cloud.GetColors() : null;
            var colors = new Color[indexes.Length];
            var made = new Dictionary<int, Color>();
            for (int i = 0; i < colors.Length; i++)
            {
                int k = indexes[i];
                if (k < 0) { colors[i] = own != null ? own[i] : Gray; continue; }
                int argb = unchecked((int)0xFF000000) | (Math.Min(255, (ushort)red[k] >> shift) << 16) | (Math.Min(255, (ushort)green[k] >> shift) << 8) | Math.Min(255, (ushort)blue[k] >> shift);
                ///Making a Color is slow in Rhino for Mac, so each distinct color is only made once
                if (!made.TryGetValue(argb, out var color)) made[argb] = color = Color.FromArgb(argb);
                colors[i] = color;
            }
            return colors;
        }

        ///Making a Color is slow in Rhino for Mac, so the gradient is worked out once as 256 colors, and each point picks one
        private static Color[] ByGradient(double[] values, List<Color> gradient, Interval range)
        {
            ///256 steps of the gradient, made once
            var steps = new Color[256];
            for (int s = 0; s < steps.Length; s++)
            {
                ///Where step s falls between the gradient's colors: a is the color before it, b the color after, and f how far between them
                double t = s / 255.0 * (gradient.Count - 1);
                int a = Math.Min((int)t, gradient.Count - 1), b = Math.Min(a + 1, gradient.Count - 1);
                double f = t - a;
                Color ca = gradient[a], cb = gradient[b];
                steps[s] = Color.FromArgb((int)Math.Round(ca.R + (cb.R - ca.R) * f), (int)Math.Round(ca.G + (cb.G - ca.G) * f), (int)Math.Round(ca.B + (cb.B - ca.B) * f));
            }
            double low = range.Min, span = range.Max - range.Min;
            ///A range given from high to low turns the gradient around
            bool reversed = range.T0 > range.T1;
            var colors = new Color[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                double v = values[i];
                if (double.IsNaN(v)) { colors[i] = Gray; continue; }
                ///t goes from 0 at the bottom of the range to 1 at the top
                double t = span > 0 ? (v - low) / span : 0.5;
                if (reversed) t = 1 - t;
                colors[i] = steps[(int)Math.Round(Math.Max(0, Math.Min(1, t)) * 255)];
            }
            return colors;
        }

        /// <summary>The usual colors for the ASPRS classes.</summary>
        private static Color[] ByClass(double[] values)
        {
            ///Classes not listed here are light gray
            var palette = new Color[256];
            for (int c = 0; c < palette.Length; c++) palette[c] = Color.FromArgb(200, 200, 200);
            palette[0] = Color.FromArgb(160, 160, 160); // Never classified
            palette[1] = Color.FromArgb(200, 200, 200); // Unclassified
            palette[2] = Color.FromArgb(166, 118, 64);  // Ground
            palette[3] = Color.FromArgb(190, 230, 120); // Low vegetation
            palette[4] = Color.FromArgb(100, 190, 60);  // Medium vegetation
            palette[5] = Color.FromArgb(30, 120, 40);   // High vegetation
            palette[6] = Color.FromArgb(220, 60, 50);   // Building
            palette[7] = Color.FromArgb(255, 0, 255);   // Low point (noise)
            palette[8] = Color.FromArgb(255, 200, 0);   // Model key point
            palette[9] = Color.FromArgb(40, 110, 230);  // Water
            palette[10] = Color.FromArgb(120, 80, 40);  // Rail
            palette[11] = Color.FromArgb(70, 70, 70);   // Road surface
            palette[12] = Color.FromArgb(255, 160, 200); // Overlap
            palette[13] = Color.FromArgb(255, 220, 0);  // Wire guard
            palette[14] = Color.FromArgb(255, 140, 0);  // Wire conductor
            palette[15] = Color.FromArgb(150, 0, 200);  // Transmission tower
            palette[16] = Color.FromArgb(0, 200, 200);  // Wire-structure connector
            palette[17] = Color.FromArgb(150, 150, 255); // Bridge deck
            palette[18] = Color.FromArgb(255, 0, 128);  // High noise
            var colors = new Color[values.Length];
            for (int i = 0; i < values.Length; i++)
                ///"& 255" keeps the class number within 0-255
                colors[i] = double.IsNaN(values[i]) ? Gray : palette[(int)values[i] & 255];
            return colors;
        }

        public override GH_Exposure Exposure => GH_Exposure.secondary;

        protected override Bitmap Icon => Properties.Resources.icon_color_point_cloud;

        public override Guid ComponentGuid => new Guid("299B2F8A-2858-4E3C-88AD-DC1F78BF1F84");
    }
}
