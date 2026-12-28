using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using LASzip.Net;
using Rhino.Geometry;

namespace Heron
{
    /// <summary>
    /// Imports a LAS or LAZ file as Rhino point clouds.  The file is read on several threads in the background.  Import LAZ Lite keeps
    /// the file's coordinates.  Import LAZ reprojects the points to HeronSRS and places them with the EarthAnchorPoint, as Import Vector does.
    /// </summary>
    ///How this file is organized:
    ///  1. Inputs and outputs (RegisterInputParams, RegisterOutputParams).
    ///  2. SolveInstance: runs each time Grasshopper solves.  It reads the inputs, reads the file's header right away so Info, SRS
    ///     and Extents show before Run, and, once Run is on, starts Import in the background.  When Import finishes, Grasshopper
    ///     solves again and SolveInstance hands out the finished point clouds.
    ///  3. Import: reads every point on several threads (see LasParallelReader) and builds the point clouds (see LasPointBuffer).
    ///  4. Helpers for the header, the EarthAnchorPoint and placing points in the model.
    ///"abstract" means this class is never put on the canvas itself: ImportLAZ and ImportLAZLite are small classes that build on it
    ///and only say whether to place the points with the EarthAnchorPoint (PlaceWithEap).
    public abstract class ImportLazBase : HeronBoxPreviewComponent
    {
        /// <summary>True to reproject to HeronSRS and place the points with the EarthAnchorPoint.</summary>
        ///Each component that builds on this class answers this with true (Import LAZ) or false (Import LAZ Lite)
        protected abstract bool PlaceWithEap { get; }

        ///The Point Cloud panel has three groups: importing and exporting, then working with clouds, then the LAStools programs
        public override GH_Exposure Exposure => GH_Exposure.primary;

        protected ImportLazBase(string name, string nickName, string description)
          : base(name, nickName, description, "Point Cloud")
        {
            ///Keeps track of the background work, so Grasshopper stays usable while a big file is read (see LasTools.cs)
            runs = new LasToolsRuns(this);
        }

        protected override void RegisterInputParams(GH_Component.GH_InputParamManager pManager)
        {
            ///The input descriptions say which coordinates the boundary and height range use
            string space = PlaceWithEap ? "model" : "the file's own";
            pManager.AddTextParameter("LAS/LAZ Point File", "filePath", "File location or URL of the LAS or LAZ source.", GH_ParamAccess.item);
            pManager.AddGeometryParameter("Clipping Boundary", "boundary", "Optional box or Brep, whose bounding box is used, or closed curves, " +
                "which are seen from above.  Curves inside other curves are holes.  Uses " + space + " coordinates.", GH_ParamAccess.list);
            pManager.AddIntervalParameter("Height Range", "zRange", "Optional range of heights to keep, in " + space + " coordinates.", GH_ParamAccess.item);
            pManager.AddIntegerParameter("Classes to Keep", "classes", "Optional classification numbers to keep, such as 2 for ground.  " +
                "If not given, all classes are kept.", GH_ParamAccess.list);
            pManager.AddBooleanParameter("Split by Class", "split", "Make a point cloud for each classification, in branches named by " +
                "the class number.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Keep LAS Data", "keepData", "Keep every point's LAS data (classification, returns, GPS time, " +
                "16-bit colors and so on) in each point cloud's user dictionary, so Export LAZ can write it back out and Color Point Cloud can color by it.  " +
                "Each point's value becomes its ID instead of its intensity, so its data stays with it when points are removed or the cloud is cropped.  " +
                "This uses about 30 more bytes of memory per point.", GH_ParamAccess.item, false);
            pManager.AddNumberParameter("Preview Point Size", "pointSize", "Point size for the preview point cloud.", GH_ParamAccess.item, 4);
            pManager.AddBooleanParameter("Run", "run", "Read the points.", GH_ParamAccess.item, false);
            ///Boundary, height range and classes can be left empty
            pManager[1].Optional = true;
            pManager[2].Optional = true;
            pManager[3].Optional = true;
        }

        protected override void RegisterOutputParams(GH_Component.GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Info", "info", "Information about the point cloud.", GH_ParamAccess.list);
            pManager.AddParameter(new Param_PointCloud(), "Point Clouds", "pointClouds", "Point clouds with colors.  Each point's value is its " +
                "intensity, or its ID if Keep LAS Data is on.  Details of the file are in each cloud's user dictionary under 'HeronLAS'.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Classes", "classes", "The classifications in each branch of Point Clouds, with their point counts.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Point Cloud SRS", "SRS", "Spatial reference system (SRS) of the LAS or LAZ file if provided in its header.", GH_ParamAccess.item);
            pManager.AddBoxParameter("Extents", "extents", "Bounding box of the point cloud, from the file's header.", GH_ParamAccess.item);
            ///Hiding these outputs' previews avoids drawing the clouds and the box twice: the component draws its own preview
            pManager.HideParameter(1);
            pManager.HideParameter(4);
        }

        /// <summary>What the background import hands back: the header, how many points were read and kept, and the point clouds.</summary>
        ///"sealed" only means no other class builds on this one
        private sealed class ImportResult
        {
            public HeaderSummary Header;
            public long Read;
            public long Kept;
            ///What the heights are, and a warning if some couldn't be converted
            public string Heights, HeightWarning;
            ///One entry per output branch: the branch number (the class number when splitting, otherwise 0), its cloud, and lines like "2 Ground: 26,107 points"
            public readonly List<(int Branch, PointCloud Cloud, List<string> Classes)> Clouds = new List<(int, PointCloud, List<string>)>();
        }

        /// <summary>What the file's header tells us, read without reading any points.</summary>
        private sealed class HeaderSummary
        {
            public List<string> Info = new List<string>();
            public string Srs = "";
            ///The box shown in the Extents output: in the file's coordinates for Lite, or in the model's for Import LAZ
            public BoundingBox Extents = BoundingBox.Unset;
            /// <summary>The extents in the file's own coordinates, before any placement in the model.</summary>
            public BoundingBox FileExtents = BoundingBox.Unset;
            public int PointFormat;
        }

        /// <summary>How file coordinates become model coordinates: a reprojection to HeronSRS, then the EarthAnchorPoint's transform.</summary>
        internal sealed class Placement
        {
            public string FileSrs;
            public string HeronSrs;
            public Transform ToModel;
            ///The vertical datum set in Set SRS, to convert the file's heights to (if the file says which datum they are in), or 0 not to
            public int VerticalDatum;
            ///Set if some heights couldn't be converted (see HeightConverter.Describe)
            public volatile string HeightWarning, HeightLine;
            ///A text that changes whenever the placement changes, so a new placement starts a new import
            public string Key => FileSrs + "|" + HeronSrs + "|" + VerticalDatum + "|" + string.Join(",", ToModel.ToFloatArray(true));

            /// <summary>Converts points in place.  Makes its own GDAL transformation, so each thread can use it.</summary>
            public void Apply(double[] x, double[] y, double[] z, int count)
            {
                if (count == 0) return;
                ///Step 0: heights from the file's vertical datum to the one set in Set SRS, while the points are still in the file's
                ///coordinates and height unit (see VerticalDatums.cs).  Nothing changes if the file doesn't say which datum it uses.
                if (VerticalDatum != 0)
                {
                    using (var file = new OSGeo.OSR.SpatialReference(""))
                    {
                        file.SetFromUserInput(FileSrs);
                        using (var heights = new HeightConverter(file, VerticalDatum))
                        {
                            heights.Convert(x, y, z, count);
                            string line = heights.Describe(out string warning);
                            ///Keep the line that has a warning, if any piece of the file had one
                            if (warning != null) { HeightWarning = warning; HeightLine = line; }
                            else if (HeightLine == null) HeightLine = line;
                        }
                    }
                }
                ///Step 1: reproject from the file's SRS to HeronSRS with GDAL, unless they are the same
                ///("using" frees GDAL's memory for these objects as soon as the block ends)
                if (FileSrs != HeronSrs)
                {
                    using (var from = new OSGeo.OSR.SpatialReference(""))
                    using (var to = new OSGeo.OSR.SpatialReference(""))
                    {
                        from.SetFromUserInput(FileSrs);
                        to.SetFromUserInput(HeronSrs);
                        using (var transformation = new OSGeo.OSR.CoordinateTransformation(from, to))
                            transformation.TransformPoints(count, x, y, z);

                        ///Heights are not reprojected, so convert them from the file's units (such as US feet) to HeronSRS's
                        double zScale = HeightScale(from, to);
                        if (zScale != 1) for (int i = 0; i < count; i++) z[i] *= zScale;
                    }
                }
                ///Step 2: move, turn and scale from HeronSRS into the model with the EarthAnchorPoint's transform.
                ///This is what Point3d.Transform does, written out so it can run on plain arrays of numbers quickly.
                var t = ToModel;
                for (int i = 0; i < count; i++)
                {
                    double px = x[i], py = y[i], pz = z[i];
                    double w = t.M30 * px + t.M31 * py + t.M32 * pz + t.M33;
                    x[i] = (t.M00 * px + t.M01 * py + t.M02 * pz + t.M03) / w;
                    y[i] = (t.M10 * px + t.M11 * py + t.M12 * pz + t.M13) / w;
                    z[i] = (t.M20 * px + t.M21 * py + t.M22 * pz + t.M23) / w;
                }
            }
        }

        /// <summary>
        /// Meters per height unit: the vertical system's unit for a compound SRS (such as NAVD88 in US feet), the linear unit for a
        /// projected one, or 1 for a geographic one.
        /// </summary>
        internal static double HeightUnits(OSGeo.OSR.SpatialReference srs)
        {
            if (srs.IsCompound() == 1)
            {
                double units = srs.GetTargetLinearUnits("VERT_CS");
                if (units > 0) return units;
            }
            return srs.IsProjected() == 1 ? srs.GetLinearUnits() : 1.0;
        }

        /// <summary>
        /// The factor that converts heights from one SRS to another.  GDAL only changes heights itself when both have a vertical system,
        /// so otherwise their units are converted here.
        /// </summary>
        internal static double HeightScale(OSGeo.OSR.SpatialReference from, OSGeo.OSR.SpatialReference to) =>
            from.IsCompound() == 1 && to.IsCompound() == 1 ? 1.0 : HeightUnits(from) / HeightUnits(to);

        /// <summary>
        /// Runs each time Grasshopper solves the component.  Reading the points can take seconds, so it happens in the background
        /// (see the runs.Get call below) and this method finishes straight away; when the points are ready, Grasshopper solves again.
        /// </summary>
        protected override void SolveInstance(IGH_DataAccess DA)
        {
            ///Step 1: the file or URL
            string filename = string.Empty;
            if (!DA.GetData(0, ref filename)) return;
            bool webSource = filename.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || filename.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            if (!webSource && !File.Exists(filename))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Cannot find " + filename);
                return;
            }

            ///Step 2: the boundary and height range.  LasBoundary turns boxes, Breps and curves into simple numbers the reader can test quickly.
            var boundaryInput = new List<IGH_GeometricGoo>();
            DA.GetDataList(1, boundaryInput);
            Interval zRange = Interval.Unset;
            DA.GetData(2, ref zRange);
            var boundary = LasBoundary.FromInputs(this, boundaryInput, zRange);
            if (boundary == null) return;

            ///Step 3: the classes to keep.  keepClass[c] is true for each class c to keep, which is quicker to check for millions of points than searching a list.
            var classesToKeep = new List<int>();
            DA.GetDataList(3, classesToKeep);
            bool[] keepClass = null;
            if (classesToKeep.Count > 0)
            {
                keepClass = new bool[256];
                foreach (int c in classesToKeep)
                {
                    if (c < 0 || c > 255) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Classes are numbered 0 to 255, so " + c + " is left out.");
                    else keepClass[c] = true;
                }
            }

            ///Step 4: the rest of the inputs
            bool split = false;
            DA.GetData(4, ref split);
            bool keepData = false;
            DA.GetData(5, ref keepData);
            double pointSize = 4;
            DA.GetData(6, ref pointSize);
            bool run = false;
            DA.GetData(7, ref run);

            ///Step 5 (Import LAZ only): check that the points can be placed in the model
            ///Placing the points needs Rhino's EarthAnchorPoint, so it is worked out here on the UI thread
            Transform toModel = Transform.Identity;
            string heronSrs = null;
            if (PlaceWithEap)
            {
                if (Rhino.RhinoDoc.ActiveDoc == null)
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "There is no Rhino document, so the EarthAnchorPoint cannot be used.  Use Import LAZ Lite instead.");
                    return;
                }
                if (!GdalConfiguration.Configure(this)) return;
                heronSrs = SrsToWkt(HeronSRS.Instance.SRS);
                if (string.IsNullOrEmpty(heronSrs))
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "HeronSRS is not a valid SRS: " + HeronSRS.Instance.SRS);
                    return;
                }
            }
            ///Lite never needs the EarthAnchorPoint, so for it this is always true
            bool eapSet = !PlaceWithEap || Rhino.RhinoDoc.ActiveDoc.EarthAnchorPoint.EarthLocationIsSet();

            ///Step 6: read the file's header.  A URL is only read here if it was downloaded before.
            ///A local file's header, or a downloaded one's, is read straight away, so Info, SRS and Extents show before Run
            string localPath = webSource ? DownloadPath(filename) : filename;
            bool haveFile = webSource ? IsDownloaded(localPath) : File.Exists(localPath);
            if (!haveFile && !eapSet)
            {
                ///Setting the EarthAnchorPoint needs the file's SRS, so the file is downloaded first
                if (!run)
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Rhino's EarthAnchorPoint is not set.  Run will download the file and set it to the center of the file's extents.");
                    return;
                }
                ///Download in the background.  runs.Get returns null while it is still downloading, and Grasshopper solves again when it is done.
                ///"cancel => ..." is a lambda: a small unnamed function handed to runs.Get, which calls it to start the work.
                var download = runs.Get("download|" + filename, cancel => System.Threading.Tasks.Task.Run(() =>
                {
                    HeronHttp.DownloadFile(filename, localPath, WebErrors.LasProblem);
                    return new LasToolsResult();
                }, cancel), out string downloadFailure);
                if (downloadFailure != null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, downloadFailure); return; }
                if (download == null) return; // still downloading
            }
            HeaderSummary header = null;
            if (haveFile)
            {
                header = ReadHeader(localPath, out string error);
                if (header == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, error); return; }
                ///Kept for the "Set Heron SRS to this data's SRS" menu item (Import LAZ only)
                if (PlaceWithEap) _dataSrs = SrsToWkt(header.Srs);
            }

            Placement placement = null;
            if (PlaceWithEap)
            {
                ///Step 7 (Import LAZ only): set the EarthAnchorPoint if needed, then work out how file coordinates become model coordinates
                if (!eapSet)
                {
                    ///Only Run changes the Rhino document
                    if (!run)
                    {
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Rhino's EarthAnchorPoint is not set.  Run will set it to the center of the file's extents.");
                        if (header != null) DA.SetDataList(0, header.Info);
                        DA.SetData(3, string.IsNullOrEmpty(header?.Srs) ? "Data does not have associated spatial reference system (SRS)." : header.Srs);
                        return;
                    }
                    if (!SetEarthAnchorPoint(header)) return;
                    eapNoteFile = filename;
                }
                ///The note stays until the file changes, so it is still shown when the points arrive
                if (eapNote != null && eapNoteFile == filename) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, eapNote);
                using (var heron = new OSGeo.OSR.SpatialReference(""))
                {
                    heron.SetFromUserInput(heronSrs);
                    toModel = Convert.GetUserSRSToHeronSRSTransform(heron);
                }
                if (header != null)
                {
                    placement = MakePlacement(header, heronSrs, toModel, out string problem);
                    if (placement == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, problem); return; }
                    ///Show the extents where the points will land in the model
                    header.Extents = PlaceBox(header.Extents, placement);
                }
            }
            if (header != null) ShowHeader(DA, header);
            List<string> info = header?.Info;

            ///Step 8: start the import, or pick up its result.
            ///The key describes everything that affects the result.  If any input changes, the key changes, the old import is cancelled and a
            ///new one starts.  If nothing changed, runs.Get hands back the finished result instead of reading the file again.
            string key = string.Join("|", filename, webSource ? 0 : File.GetLastWriteTimeUtc(filename).Ticks, boundary.Key,
                string.Join(",", classesToKeep), split, keepData, placement?.Key ?? (PlaceWithEap ? heronSrs + "|" + string.Join(",", toModel.ToFloatArray(true)) : ""));
            ///With Run off, no work is given (null), so nothing starts.  "out string failure" is a second answer from runs.Get: the error, if the import failed.
            var result = runs.Get(key, run ? cancel => System.Threading.Tasks.Task.Run(() =>
                new LasToolsResult { Payload = Import(filename, webSource, boundary, keepClass, split, keepData, heronSrs, toModel, cancel) }, cancel) : null,
                out string failure);

            if (failure != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Error, failure);
            if (failure != null || result == null)
            {
                ///Not run yet, still running or failed: show the header details only
                if (info != null) DA.SetDataList(0, info);
                return;
            }

            ///Step 9: the import is finished, so hand out its results
            var import = (ImportResult)result.Payload;
            if (header == null) ShowHeader(DA, import.Header);

            info = new List<string>(import.Header.Info)
            {
                "Read " + import.Read.ToString("N0") + " points and kept " + import.Kept.ToString("N0") + "."
            };
            if (import.Heights != null) info.Add(import.Heights);
            if (import.HeightWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, import.HeightWarning);
            ///GH_Structure is a Grasshopper data tree: one branch per class when splitting, otherwise one branch {0}
            var clouds = new GH_Structure<GH_PointCloud>();
            var classes = new GH_Structure<GH_String>();
            foreach (var (branch, cloud, classLines) in import.Clouds)
            {
                var path = new GH_Path(branch);
                clouds.Append(new GH_PointCloud(cloud), path);
                classes.AppendRange(classLines.Select(c => new GH_String(c)), path);
                AddPreviewItem(cloud, pointSize);
            }
            info.Add("-----Points by Classification-----");
            info.AddRange(classes.AllData(true).Select(g => g.ToString()));
            info.Add("----------------------------------");
            if (import.Kept == 0)
            {
                ///A boundary drawn around the file's own coordinates, such as Las Info's extents, misses the points once they are placed in the model
                var f = import.Header.FileExtents;
                bool aroundFile = PlaceWithEap && f.IsValid && boundary.MinX <= f.Max.X && boundary.MaxX >= f.Min.X && boundary.MinY <= f.Max.Y && boundary.MaxY >= f.Min.Y
                    && !(double.IsInfinity(boundary.MinX) && double.IsInfinity(boundary.MaxX));
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, aroundFile
                    ? "No points were kept.  The boundary seems to be in the file's own coordinates, but Import LAZ places the points in the model with " +
                      "HeronSRS and the EarthAnchorPoint, so the boundary must be in model coordinates.  Use this component's Extents output to draw it, " +
                      "or use Import LAZ Lite to keep the file's coordinates."
                    : "No points were kept.  Check the boundary, height range and classes.");
            }

            DA.SetDataList(0, info);
            DA.SetDataTree(1, clouds);
            DA.SetDataTree(2, classes);
        }

        /// <summary>Sets the SRS and Extents outputs, and adds the extents to the preview and to Zoom Extents.</summary>
        private void ShowHeader(IGH_DataAccess DA, HeaderSummary header)
        {
            DA.SetData(3, string.IsNullOrEmpty(header.Srs) ? "Data does not have associated spatial reference system (SRS)." : header.Srs);
            if (header.Extents.IsValid)
            {
                DA.SetData(4, new Box(header.Extents));
                AddPreviewItem(header.Extents);
                _box.Union(header.Extents);
            }
        }

        /// <summary>Where a URL is downloaded to: the PointCloud subfolder of the Heron cache (see HeronCache.cs), under a name made from the whole address, so it is downloaded once.</summary>
        private static string DownloadPath(string url)
        {
            string folder = Path.Combine(HeronCache.Root, "PointCloud");
            Directory.CreateDirectory(folder);
            string hash = System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(url))).Substring(0, 12);
            return Path.Combine(folder, hash + "_" + Path.GetFileName(new Uri(url).LocalPath));
        }

        /// <summary>
        /// Sets Rhino's EarthAnchorPoint to the center of the file's extents, so the points land around Rhino's origin.  False, with an error, if it cannot.
        /// </summary>
        /// <remarks>
        /// Import Vector uses the origin of the data's SRS instead, which is often hundreds or thousands of kilometers from the data.  Point clouds
        /// that far from Rhino's origin can display with jitter, so the center of the data is used here.
        /// </remarks>
        private bool SetEarthAnchorPoint(HeaderSummary header)
        {
            string fileSrs = SrsToWkt(header?.Srs);
            if (string.IsNullOrEmpty(fileSrs))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Rhino's EarthAnchorPoint is not set, and the file has no SRS to set it from.  " +
                    "Set it with the Set EarthAnchorPoint component, or use Import LAZ Lite to keep the file's coordinates.");
                return false;
            }
            try
            {
                using (var source = new OSGeo.OSR.SpatialReference(fileSrs))
                using (var wgs84 = new OSGeo.OSR.SpatialReference(OSGeo.OSR.Osr.SRS_WKT_WGS84_LAT_LONG))
                using (var center = new OSGeo.OGR.Geometry(OSGeo.OGR.wkbGeometryType.wkbPoint))
                {
                    ///The middle of the file's box, at height 0, in the file's own coordinates
                    var box = header.FileExtents;
                    if (!box.IsValid) throw new InvalidOperationException("the file has no extents");
                    center.AddPoint((box.Min.X + box.Max.X) / 2, (box.Min.Y + box.Max.Y) / 2, 0.0);
                    center.AssignSpatialReference(source);

                    ///Convert it to WGS84 longitude (X) and latitude (Y), which is what the EarthAnchorPoint uses
                    if (center.TransformTo(wgs84) != 0) throw new InvalidOperationException("the center cannot be converted to latitude and longitude");
                    double lat = center.GetY(0), lon = center.GetX(0);
                    if (double.IsNaN(lat) || double.IsInfinity(lat) || Math.Abs(lat) > 90 || double.IsNaN(lon) || double.IsInfinity(lon))
                        throw new InvalidOperationException("the center cannot be converted to latitude and longitude");
                    var eap = new Rhino.DocObjects.EarthAnchorPoint { EarthBasepointLatitude = lat, EarthBasepointLongitude = lon };
                    Rhino.RhinoDoc.ActiveDoc.EarthAnchorPoint = eap;
                    eapNote = "The earth anchor point was not previously set and has now been set to the center " +
                        "of the file's extents: latitude " + lat.ToString("0.######") + ", longitude " + lon.ToString("0.######") + ".";
                    return true;
                }
            }
            catch (Exception e)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Rhino's EarthAnchorPoint is not set, and could not be set from the file's SRS: " + e.Message +
                    ".  Set it with the Set EarthAnchorPoint component, or use Import LAZ Lite to keep the file's coordinates.");
                return false;
            }
        }

        /// <summary>The placement for a file, or null with the reason if the file has no SRS to reproject from.</summary>
        ///"out string problem" lets the method hand back a second answer, the reason, along with its result
        private static Placement MakePlacement(HeaderSummary header, string heronSrs, Transform toModel, out string problem)
        {
            problem = null;
            string fileSrs = SrsToWkt(header.Srs);
            if (string.IsNullOrEmpty(fileSrs))
            {
                problem = "The file has no spatial reference system (SRS), so it cannot be placed with HeronSRS and the EarthAnchorPoint.  Use Import LAZ Lite instead.";
                return null;
            }
            return new Placement { FileSrs = fileSrs, HeronSrs = heronSrs, ToModel = toModel, VerticalDatum = HeronSRS.Instance.VerticalDatum };
        }

        /// <summary>The box around a file box's corners once they are placed in the model.</summary>
        private static BoundingBox PlaceBox(BoundingBox box, Placement placement)
        {
            if (!box.IsValid) return box;
            var corners = box.GetCorners();
            var x = corners.Select(c => c.X).ToArray();
            var y = corners.Select(c => c.Y).ToArray();
            var z = corners.Select(c => c.Z).ToArray();
            placement.Apply(x, y, z, corners.Length);
            return new BoundingBox(Enumerable.Range(0, corners.Length).Select(i => new Point3d(x[i], y[i], z[i])));
        }

        /// <summary>
        /// A box in a file's own coordinates, placed in the model with HeronSRS and the EarthAnchorPoint as Import LAZ places the points,
        /// or an invalid box with the reason it cannot be placed.  Needs a Rhino document, so call it on the UI thread.
        /// </summary>
        internal static BoundingBox ModelExtents(GH_Component component, BoundingBox fileBox, string fileSrs, out string why)
        {
            why = null;
            if (!fileBox.IsValid) { why = "the file has no extents."; return BoundingBox.Unset; }
            var doc = Rhino.RhinoDoc.ActiveDoc;
            if (doc == null) { why = "there is no Rhino document."; return BoundingBox.Unset; }
            if (!doc.EarthAnchorPoint.EarthLocationIsSet()) { why = "Rhino's EarthAnchorPoint is not set."; return BoundingBox.Unset; }
            if (!GdalConfiguration.Configure(component)) { why = "GDAL could not be loaded."; return BoundingBox.Unset; }
            string heronSrs = SrsToWkt(HeronSRS.Instance.SRS);
            if (string.IsNullOrEmpty(heronSrs)) { why = "HeronSRS is not a valid SRS: " + HeronSRS.Instance.SRS; return BoundingBox.Unset; }
            string fileWkt = SrsToWkt(fileSrs);
            if (string.IsNullOrEmpty(fileWkt)) { why = "the file has no spatial reference system (SRS)."; return BoundingBox.Unset; }
            Transform toModel;
            using (var heron = new OSGeo.OSR.SpatialReference(""))
            {
                heron.SetFromUserInput(heronSrs);
                toModel = Convert.GetUserSRSToHeronSRSTransform(heron);
            }
            return PlaceBox(fileBox, new Placement { FileSrs = fileWkt, HeronSrs = heronSrs, ToModel = toModel });
        }

        /// <summary>WKT for an SRS given as WKT, EPSG:1234 or a name such as WGS84, or null if GDAL cannot read it.</summary>
        ///WKT (well-known text) is the long form of an SRS, such as PROJCS["NAD83 / Oregon LCC (m)",...].  Using it everywhere means
        ///two SRSs can be compared as text, and a file's SRS from its header can be handed straight to GDAL.
        internal static string SrsToWkt(string srs)
        {
            if (string.IsNullOrWhiteSpace(srs)) return null;
            try
            {
                using (var reference = new OSGeo.OSR.SpatialReference(""))
                {
                    if (reference.SetFromUserInput(srs) != 0) return null;
                    reference.ExportToWkt(out string wkt, null);
                    return wkt;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>True if a URL's file is in the cache and is a point cloud.  Earlier versions could keep a web page there; that is downloaded again.</summary>
        private static bool IsDownloaded(string path) => File.Exists(path) && WebErrors.LasProblem(path) == null;

        /// <summary>Reads the points on several threads.  Runs in the background.</summary>
        ///"static" means it uses nothing from the component itself, which keeps it safe to run on background threads.
        ///"cancel" is checked as it goes, so a changed input or a closed document stops it early.
        private static ImportResult Import(string filename, bool webSource, LasBoundary boundary, bool[] keepClass, bool split, bool keepData,
            string heronSrs, Transform toModel, CancellationToken cancel)
        {
            ///Step 1: download a URL once into Heron's temporary folder
            string path = filename;
            if (webSource)
            {
                path = DownloadPath(filename);
                if (!IsDownloaded(path)) HeronHttp.DownloadFile(filename, path, WebErrors.LasProblem);
            }
            cancel.ThrowIfCancellationRequested();

            ///Step 2: the header again, for a URL that was only just downloaded
            var result = new ImportResult { Header = ReadHeader(path, out string error) };
            if (result.Header == null) throw new InvalidOperationException(error);
            Placement placement = null;
            if (heronSrs != null)
            {
                placement = MakePlacement(result.Header, heronSrs, toModel, out string problem);
                if (placement == null) throw new InvalidOperationException(problem);
                result.Header.Extents = PlaceBox(result.Header.Extents, placement);
            }

            ///Step 3: what every point needs: the file's details, and the scale and offset.  LAS files store each coordinate as a whole
            ///number, and the real coordinate is that number times the scale plus the offset.
            LasFileInfo fileInfo;
            double xs, ys, zs, xo, yo, zo;
            int format;
            var reader = new laszip();
            if (reader.open_reader(path, out bool _) != 0) throw new InvalidOperationException("Could not open " + path + ": " + reader.get_error());
            try
            {
                fileInfo = LasFileInfo.FromReader(reader, filename);
                var h = reader.header;
                xs = h.x_scale_factor; ys = h.y_scale_factor; zs = h.z_scale_factor;
                xo = h.x_offset; yo = h.y_offset; zo = h.z_offset;
                format = h.point_data_format;
            }
            ///"finally" closes the file even if something above went wrong
            finally { reader.close_reader(); }

            ///Step 4: the test for whether a point is kept.  Inside is a small function defined inside this method.
            var tester = boundary.Rings != null ? new LasClipCore.RingTester(boundary.Rings) : null;
            bool Inside(double x, double y, double z) =>
                x >= boundary.MinX && x <= boundary.MaxX && y >= boundary.MinY && y <= boundary.MaxY && z >= boundary.MinZ && z <= boundary.MaxZ &&
                (tester == null || tester.Inside(x, y));
            ///The kept points, one buffer per branch, sorted by branch number
            var buffers = new SortedDictionary<int, LasPointBuffer>();

            ///Step 5: read the points.  LasParallelReader splits the file into blocks and gives each block to a worker thread.
            ///The first function below runs on a worker thread for each block: it reads n points starting at point number start.
            ///The second function runs once per block, in file order, to gather the blocks' points together.
            LasParallelReader.Read(path, (blockReader, start, n) =>
            {
                ///This block's kept points, one buffer per branch.  Each thread fills its own, so the threads never share a list.
                var block = new Dictionary<int, LasPointBuffer>();
                ///LASzip reuses this one point object: each read_point fills it with the next point's values
                var p = blockReader.point;
                ///With a placement, points are kept in file coordinates first, then placed and tested together
                var all = placement != null ? new LasPointBuffer(keepData) : null;
                for (long i = 0; i < n; i++)
                {
                    if (blockReader.read_point() != 0) throw new InvalidOperationException("Could not read point " + (start + i) + ": " + blockReader.get_error());
                    int classification = format >= 6 ? p.extended_classification : p.classification;
                    if (keepClass != null && !keepClass[classification]) continue;
                    double x = p.X * xs + xo, y = p.Y * ys + yo, z = p.Z * zs + zo;
                    if (all != null) { all.Add(p, new Point3d(x, y, z), format); continue; }
                    if (!Inside(x, y, z)) continue;

                    int branch = split ? classification : 0;
                    if (!block.TryGetValue(branch, out var buffer)) block[branch] = buffer = new LasPointBuffer(keepData);
                    buffer.Add(p, new Point3d(x, y, z), format);
                }
                ///Reprojecting is much faster for many points at once, so with a placement the whole block is reprojected together and only then
                ///tested against the boundary, which is in model coordinates
                if (all != null)
                {
                    int count = all.Count;
                    var px = new double[count]; var py = new double[count]; var pz = new double[count];
                    for (int i = 0; i < count; i++) { px[i] = all.Points[i].X; py[i] = all.Points[i].Y; pz[i] = all.Points[i].Z; }
                    placement.Apply(px, py, pz, count);
                    for (int i = 0; i < count; i++)
                    {
                        if (!Inside(px[i], py[i], pz[i])) continue;
                        all.Points[i] = new Point3d(px[i], py[i], pz[i]);
                        int branch = split ? all.Classification[i] : 0;
                        if (!block.TryGetValue(branch, out var buffer)) block[branch] = buffer = new LasPointBuffer(keepData);
                        buffer.AddFrom(all, i);
                    }
                }
                ///Hand back how far through the file this block goes, and its points
                return (start + n, block);
            },
            ///Runs for each finished block, in file order, so the points keep the file's order
            block =>
            {
                foreach (var pair in block.Item2)
                {
                    if (!buffers.TryGetValue(pair.Key, out var buffer)) buffers[pair.Key] = buffer = new LasPointBuffer(keepData);
                    buffer.AddRange(pair.Value);
                    result.Kept += pair.Value.Count;
                }
                result.Read = block.Item1;
            }, cancel);

            ///The LAS standard stores 16-bit colors, but many files hold 8-bit values, so only scale down if a value is above 255
            bool colorsAre16Bit = buffers.Values.Any(b => b.Red.Any(v => v > 255) || b.Green.Any(v => v > 255) || b.Blue.Any(v => v > 255));

            ///Step 6: turn each branch's buffer into a Rhino point cloud, and count the points in each class for the Classes output
            foreach (var pair in buffers)
            {
                cancel.ThrowIfCancellationRequested();
                var classLines = pair.Value.Classification.GroupBy(c => c).OrderBy(g => g.Key)
                    .Select(g => g.Key + " " + LasFormat.ClassName(g.Key, format) + ": " + g.Count().ToString("N0") + " points").ToList();
                var cloud = pair.Value.ToPointCloud(fileInfo, colorsAre16Bit);
                ///Remember the placement in the cloud, so Export LAZ can move the points back to the file's coordinates
                if (placement != null) LasCloudData.SetPlacement(cloud, placement.FileSrs, placement.HeronSrs, placement.ToModel, placement.VerticalDatum);
                result.Clouds.Add((pair.Key, cloud, classLines));
            }
            ///What the heights are (see VerticalDatums.cs)
            if (placement != null && placement.VerticalDatum != 0)
            {
                using (var file = new OSGeo.OSR.SpatialReference(""))
                {
                    file.SetFromUserInput(placement.FileSrs);
                    using (var heights = new HeightConverter(file, placement.VerticalDatum)) result.Heights = placement.HeightLine ?? heights.Describe(out _);
                }
                result.HeightWarning = placement.HeightWarning;
            }
            return result;
        }

        /// <summary>The header details shown in Info, the SRS and the extents.  Null if the file cannot be read.</summary>
        ///Reading the header only takes a moment, even for a huge file, because no points are read
        private static HeaderSummary ReadHeader(string path, out string error)
        {
            error = null;
            var reader = new laszip();
            if (reader.open_reader(path, out bool compressed) != 0)
            {
                error = "Could not read " + path + ": " + reader.get_error();
                return null;
            }
            try
            {
                var h = reader.header;
                var summary = new HeaderSummary { PointFormat = h.point_data_format };
                var info = summary.Info;
                ///LAS 1.4 files keep larger point counts in separate header fields, which PointCount checks
                long count = LasParallelReader.PointCount(reader);
                int returns = h.number_of_points_by_return.Count(r => r > 0);
                if (h.version_minor >= 4) returns = Math.Max(returns, h.extended_number_of_points_by_return.Count(r => r > 0));

                info.Add("Points: " + count.ToString("N0"));
                info.Add("Returns: " + returns);
                info.Add("File source ID: " + h.file_source_ID);
                info.Add("LAS/LAZ Version: " + h.version_major + "." + h.version_minor + (compressed ? " (compressed)" : ""));
                info.Add("Point data format: " + h.point_data_format);
                info.Add("Created on: " + h.file_creation_day + " day of " + h.file_creation_year);
                info.Add("Created with: " + LasText.Clean(h.generating_software));

                ///VLRs (variable length records) are extra records in the header, such as the SRS
                var fileInfo = LasFileInfo.FromReader(reader, path);
                foreach (var vlr in h.vlrs ?? new List<laszip_vlr>()) info.Add(LasText.Describe(vlr, "VLR"));
                foreach (var evlr in reader.evlrs ?? new List<laszip_evlr>())
                {
                    var asVlr = fileInfo.Vlrs.FirstOrDefault(v => v.record_id == evlr.record_id && v.data == evlr.data);
                    if (asVlr != null) info.Add(LasText.Describe(asVlr, "EVLR"));
                }

                summary.Srs = LasText.Srs(fileInfo.Vlrs);

                if (count > 0)
                {
                    summary.Extents = summary.FileExtents = new BoundingBox(h.min_x, h.min_y, h.min_z, h.max_x, h.max_y, h.max_z);
                    info.Add("Bounding box in the file: {" + summary.Extents.Min + "} to {" + summary.Extents.Max + "}");
                }

                ///"out bool _" means we don't need that second answer
                reader.has_spatial_index(out bool indexed, out bool _);
                info.Add(indexed ? "File has spatial indexing" : "File does not have spatial indexing");
                return summary;
            }
            finally
            {
                reader.close_reader();
            }
        }

        ///The background work, and the EarthAnchorPoint note that stays shown until the file changes
        private readonly LasToolsRuns runs;
        private string eapNote, eapNoteFile;

        ///Grasshopper calls these before and after it solves the component for all of its inputs
        protected override void BeforeSolveInstance()
        {
            base.BeforeSolveInstance();
            _box = BoundingBox.Empty;
            runs.BeforeSolution();
        }

        protected override void AfterSolveInstance()
        {
            runs.AfterSolution();
            base.AfterSolveInstance();
        }

        ///Zoom Extents works from the file's extents, before and after Run
        private BoundingBox _box = BoundingBox.Empty;
        public override BoundingBox ClippingBox => _box.IsValid ? _box : base.ClippingBox;

        protected override System.Drawing.Bitmap Icon => Properties.Resources.shp;

        ///The coordinate system of the last file read, as WKT
        private string _dataSrs;

        protected override void AppendAdditionalComponentMenuItems(System.Windows.Forms.ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            ///Import LAZ Lite keeps the file's coordinates, so the Heron SRS doesn't matter to it
            if (!PlaceWithEap) return;
            var item = Menu_AppendItem(menu, "Set Heron SRS to this data's SRS", (s, e) => SetSRS.SetFromData(this, _dataSrs, 0, false), !string.IsNullOrEmpty(_dataSrs));
            item.ToolTipText = "Sets the Heron SRS, and its vertical datum if the data names one, to those of this component's data, so the other Heron components match it.  " +
                "Any Set SRS component on the canvas is updated too.";
        }
    }
}
