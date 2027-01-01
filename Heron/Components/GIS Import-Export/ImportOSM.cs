// Import OSM and Import OSM Lite.  The versions before them are in the Deprecated folder, for definitions that were saved with those.
//
// How this file is organized:
// - ImportOsmBase has the inputs, the outputs and SolveInstance, which both components share.
// - ImportOSM and ImportOSMLite only say where a latitude and longitude goes in the model.
// The reading and the geometry are in the Osm folder; OsmImport.cs there is the place to start.
//
// "abstract" means ImportOsmBase is never put on the canvas itself.  It only holds what the other two have in common.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using Heron.Osm;
using Rhino;
using Rhino.Geometry;

namespace Heron
{
    public abstract class ImportOsmBase : HeronComponent
    {
        protected ImportOsmBase(string name, string nickname, string description) : base(name, nickname, description, "GIS Import | Export") { }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            int boundary = pManager.AddCurveParameter("Boundary", "boundary", "Closed curves around the area to import.  They can have any shape.  Everything that touches the inside, or goes around it, " +
                "is imported whole, except that a route or another group of separate lines only keeps the lines that touch it.  Curves on the same branch are one boundary, and a curve inside another one is a hole.  Without a boundary, everything in the file is imported.", GH_ParamAccess.tree);
            pManager.AddTextParameter("OSM Data Location", "filePath", "File paths of the OpenStreetMap files (.osm).  Branches of files are matched one to one with branches of Boundary; " +
                "a single branch of either is used with every branch of the other.  Several files on one branch each get their own sub-branch.  " +
                "A feature that is in two files comes in twice.", GH_ParamAccess.tree);
            pManager.AddBooleanParameter("Clipped", "clipped", "True (the default) imports only what touches or surrounds the boundary.  False imports everything in the file.",
                GH_ParamAccess.item, true);
            AddLocationInputs(pManager);
            // A number input whose right-click menu lists all the primary features with tick boxes
            int primary = pManager.AddParameter(new OsmPrimaryFeatureParam(), OsmPrimaryFeatures.InputName, OsmPrimaryFeatures.InputNickname, OsmPrimaryFeatures.Hover, GH_ParamAccess.list);
            int fields = pManager.AddTextParameter("Filter Fields", "filterFields", "Import only features that have one of these fields, such as highway, building or leisure.", GH_ParamAccess.list);
            int fieldValues = pManager.AddTextParameter("Filter Field,Value", "filterFieldValue", "Import only features that have one of these fields with this value.  " +
                "Write the field, a comma and the value, such as 'addr:street,Main Street'.", GH_ParamAccess.list);
            int solids = pManager.AddBooleanParameter("Solids", "solids", "True (the default) gives buildings and other structures with a height as closed solids.  False gives their flat outlines, " +
                "on the same branches, for example for a figure-ground plan, for footprint areas, or to extrude them to your own heights.  " +
                "The parts of a building are then left out, whatever Parts says, so that nothing overlaps.", GH_ParamAccess.item, true);
            pManager.AddBooleanParameter("Parts", "parts", "True (the default) builds the parts of a building that has them, such as a tower and its base.  Where the parts leave a gap, " +
                "a simple shape with the building's own height fills it.  False gives one simple shape for each building, without its parts.", GH_ParamAccess.item, true);
            pManager.AddBooleanParameter("Mesh", "mesh", "True (the default) gives regions, such as parks and lakes, and buildings as meshes.  False gives Breps.  " +
                "Regions are flat and keep their holes.", GH_ParamAccess.item, true);

            foreach (int optional in new[] { boundary, primary, fields, fieldValues, solids }) pManager[optional].Optional = true;
        }

        /// <summary>Inputs for the location.  Only Lite has them, because Import OSM gets its location from Set SRS and Set EAP.</summary>
        protected virtual void AddLocationInputs(GH_InputParamManager pManager) { }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Info", "info", "What was imported from each file, and a list of the features that need a look, such as a roof that could not be built.  " +
                "Each one has its branch in the other outputs, its OpenStreetMap id and its name.", GH_ParamAccess.tree);
            pManager.AddCurveParameter("Extents", "extents", "Outline of the area each file covers, if the file says so in a 'bounds' element.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Fields", "fields", "Names of the fields (tags) of each feature, after its OpenStreetMap id and type.  " +
                "Every feature is on a branch {input path;file;primary feature;feature}, such as {0;0;11;25} for a road.  Primary feature 11 is Highway.  The input " + OsmPrimaryFeatures.InputName + " lists them all.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Values", "values", "Values of the fields, in the same order as Fields.", GH_ParamAccess.tree);
            // A geometry output that bakes the tags along with the shapes
            pManager.AddParameter(new FeatureGeometryParam(), "Feature Geometry", "featureGeometry", "Points, lines, areas and buildings, on the same branches as Fields.  Areas are flat meshes or Breps.  " +
                "Lines, including walls and roads that go around, are curves.  Buildings, towers, chimneys and bridge piers are closed solids, or flat if they can't be built or if Solids is False.  " +
                "To get only the buildings, put 6 in " + OsmPrimaryFeatures.InputName + " or pick the branches {input path;file;6;feature}.  The parts of a building are on " +
                "sub-branches, such as {0;0;6;7;0} and {0;0;6;7;1} for the building on {0;0;6;7}.  The building's own branch then has what fills the gap between the parts, or nothing.  " +
                "Parts without a building have a branch like a building.  " +
                "Baked from here or from the component, each object gets its fields and values as attribute user text, and its name and color.", GH_ParamAccess.tree);
            pManager.AddColourParameter("Colors", "colors", "One color for each item of Feature Geometry, on the same branches, for Color Preview or for baking.  " +
                "The color comes from the feature's own building:colour and roof:colour tags.  A part without them uses those of its building.  " +
                "Without any, it is the color of the standard map on openstreetmap.org, and gray if the map has none.  White streets are gray lines, so that they can be seen.  " +
                "Buildings have the color of their walls.  Every mesh also stores its color, a building those of its walls and roof, so it stays after Multi Move to Topo " +
                "and after baking.  To change it, use Grasshopper's Mesh Colours before baking, because in Rhino the stored colors win over any other.  With Mesh off, Breps store no color.  " +
                "After a move, Heron's Color Preview shows them with light and shadow.  Grasshopper's Custom Preview leaves out these meshes in Rendered and Arctic.", GH_ParamAccess.tree);
        }

        /// <summary>
        /// Fills in the settings that depend on the coordinate system: where a latitude and longitude goes, the units and the tolerance.
        /// Gives false, after saying why on the component, if that isn't possible.
        /// </summary>
        /// <param name="files">All files that could be read, in the order of the input.  There is at least one.</param>
        internal abstract bool SetPlacement(IGH_DataAccess DA, OsmSettings settings, List<OsmFile> files);

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            // The inputs are read by name, so their order can change without mixing them up
            if (!DA.GetDataTree("OSM Data Location", out GH_Structure<GH_String> files)) return;
            DA.GetDataTree("Boundary", out GH_Structure<GH_Curve> boundaries);
            var primary = new List<int>();
            var keys = new List<string>();
            var keyValues = new List<string>();
            bool mesh = true, clipped = true, parts = true, solids = true;
            DA.GetData("Clipped", ref clipped);
            DA.GetDataList(OsmPrimaryFeatures.InputName, primary);
            DA.GetDataList("Filter Fields", keys);
            DA.GetDataList("Filter Field,Value", keyValues);
            DA.GetData("Mesh", ref mesh);
            DA.GetData("Parts", ref parts);
            DA.GetData("Solids", ref solids);

            if (!GdalConfiguration.Configure(this)) return;
            // All files are read first, because where Lite puts them depends on where they are
            var read = ReadFiles(files);
            var settings = new OsmSettings { AsMesh = mesh, Parts = parts, Solids = solids };
            if (read.Count == 0 || !SetPlacement(DA, settings, read.Values.ToList())) return;
            if (!SetFilters(settings, primary, keys, keyValues)) return;

            // Pair the branches of files and boundaries the way Import Vector does: branch 1 with branch 1, branch 2 with branch 2 and so on.
            // A tree with fewer branches repeats its last branch for the rest.  Outputs follow the paths of the tree with more branches
            var trees = new OsmTrees();
            var places = new Dictionary<OsmFile, Point3d[]>();   // a file used with several boundaries is only placed once
            int boundaryCount = boundaries?.Branches.Count ?? 0, fileCount = files.Branches.Count;
            for (int pair = 0; pair < Math.Max(boundaryCount, fileCount); pair++)
            {
                int boundaryBranch = Math.Min(pair, boundaryCount - 1), fileBranch = Math.Min(pair, fileCount - 1);   // -1 if there are none
                if (fileBranch < 0) return;
                GH_Path pairPath = fileCount >= boundaryCount ? files.get_Path(fileBranch) : boundaries.get_Path(boundaryBranch);
                settings.Boundary = clipped ? BoundaryFrom(boundaryBranch < 0 ? null : boundaries.Branches[boundaryBranch], settings.Tolerance) : null;

                // Each file gets its number, also if it is the only one, so the branches are always equally long
                for (int i = 0; i < files.Branches[fileBranch].Count; i++)
                {
                    string path = files.Branches[fileBranch][i]?.Value;
                    if (path == null || !read.TryGetValue(path, out var file)) continue;   // ReadFiles said why
                    if (!places.TryGetValue(file, out var points)) places.Add(file, points = settings.Place(file.Lon.ToArray(), file.Lat.ToArray()));
                    ImportFile(file, points, Path.GetFileName(path), files.DataCount > 1 ? Path.GetFileName(path) + ": " : "", pairPath.AppendElement(i), settings, trees);
                }
            }

            DA.SetDataTree(0, trees.Info);
            DA.SetDataTree(1, trees.Extents);
            DA.SetDataTree(2, trees.Fields);
            DA.SetDataTree(3, trees.Values);
            DA.SetDataTree(4, trees.Geometry);
            DA.SetDataTree(5, trees.Colors);
            Params.Output.OfType<FeatureGeometryParam>().First().Remember(trees.Geometry, trees.Fields, trees.Values, trees.Colors, "name");
            _preview.Add(trees);
        }

        // ---------- The preview, in color ----------

        private readonly OsmPreview _preview = new OsmPreview();

        // Grasshopper calls this before every run, and also when the component can't run any more
        public override void ClearData()
        {
            base.ClearData();
            _preview.Clear();
        }

        // These replace Grasshopper's own preview, so Feature Geometry isn't drawn a second time in red
        public override void DrawViewportMeshes(IGH_PreviewArgs args)
        {
            if (!Hidden && !Locked) _preview.DrawMeshes(args, Attributes.Selected);
        }

        public override void DrawViewportWires(IGH_PreviewArgs args)
        {
            if (!Hidden && !Locked) _preview.DrawWires(args, Attributes.Selected);
        }

        /// <summary>Reads the filters.  Gives false if none of the primary features to keep exist, because importing everything would be a surprise.</summary>
        private bool SetFilters(OsmSettings settings, List<int> primary, List<string> keys, List<string> keyValues)
        {
            foreach (int number in primary)
            {
                if (OsmPrimaryFeatures.Exists(number)) settings.PrimaryFeatures.Add(number);
                else AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, OsmPrimaryFeatures.NoSuch(number));
            }
            if (primary.Count > 0 && settings.PrimaryFeatures.Count == 0) return false;

            settings.Keys.AddRange(keys.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()));
            foreach (string text in keyValues.Where(k => !string.IsNullOrWhiteSpace(k)))
            {
                // Only the first comma separates, because the value can have commas of its own
                string[] pair = text.Split(new[] { ',' }, 2);
                if (pair.Length == 2) settings.KeyValues.Add(new KeyValuePair<string, string>(pair[0].Trim(), pair[1].Trim()));
                else AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "The filter '" + text + "' was not used, because it has no comma between the field and the value.");
            }
            return true;
        }

        /// <summary>Makes one boundary from the curves of a branch.  Gives null, which means everything, if there are none or they can't be used.</summary>
        private OsmBoundary BoundaryFrom(List<GH_Curve> curves, double tolerance)
        {
            if (curves == null || curves.Count == 0)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "There is no boundary, so everything in the file was imported.");
                return null;
            }
            var boundary = OsmBoundary.From(curves.Select(c => c?.Value), tolerance);
            if (boundary == null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "A boundary is not a closed curve, so everything in its file was imported.");
            return boundary;
        }

        /// <summary>Reads each file once.  A file that can't be read gives a message, and the others still come in.</summary>
        private Dictionary<string, OsmFile> ReadFiles(GH_Structure<GH_String> files)
        {
            var read = new Dictionary<string, OsmFile>();
            foreach (string path in files.AllData(false).Select(p => (p as GH_String)?.Value ?? "").Distinct())
            {
                string name = files.DataCount > 1 && !string.IsNullOrWhiteSpace(path) ? Path.GetFileName(path) + ": " : "";
                string problem = string.IsNullOrWhiteSpace(path) ? "A file path is empty." : SourceFile.Problem(path) ?? (File.Exists(path) ? null : "There is no file at " + path);
                if (problem != null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, name + problem); continue; }
                try
                {
                    var file = OsmFile.Read(path);
                    read.Add(path, file);
                    if (file.Problem != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, name + file.Problem);
                    if (!string.IsNullOrEmpty(file.Remark)) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, name + "The server that made this file wrote: " + file.Remark);
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is IOException || ex is UnauthorizedAccessException) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, name + ex.Message); }
            }
            return read;
        }

        /// <summary>Imports one file with one boundary.</summary>
        /// <param name="places">The model points of the file's points.</param>
        /// <param name="fileName">The file's name, for Info.</param>
        /// <param name="name">What messages start with, to tell several files apart.</param>
        private void ImportFile(OsmFile file, Point3d[] places, string fileName, string name, GH_Path branch, OsmSettings settings, OsmTrees trees)
        {
            int before = trees.Fields.PathCount;
            var notes = OsmImport.Run(file, places, settings, trees, branch);
            int count = trees.Fields.PathCount - before;
            // Info is on the branch of the file, {input path;file}, with one line per item so that it reads well in a Panel
            var info = new List<string> { fileName + ": " + count + (count == 1 ? " feature" : " features") + " imported" };
            if (settings.About != null) info.Add(settings.About);
            trees.Info.AppendRange(info.Concat(notes.Lines()).Select(line => new GH_String(line)), branch);
            // Say why nothing came in, unless the file's own warning already does
            if (count == 0 && file.Problem == null && notes.Any && settings.Boundary == null)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, name + "Nothing was imported.  The Info output says why.");
            else if (count == 0 && file.Problem == null)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, name + (file.Features.Count == 0 ? "The file is empty." :
                    settings.Boundary != null ? "Nothing was imported.  Check that the boundary is where the data is, and the primary features and filters." :
                    "Nothing was imported: nothing in the file is one of the primary features to keep and has tags that match the filters."));
        }

        /// <summary>
        /// Converts longitudes and latitudes to a coordinate system, and then moves them with a transform.  A point that can't be converted
        /// becomes Point3d.Unset, which the import treats as missing.
        /// </summary>
        internal static Point3d[] ToPoints(double[] lon, double[] lat, string srs, Transform move)
        {
            var points = new Point3d[lon.Length];
            if (points.Length == 0) return points;
            using (var from = new OSGeo.OSR.SpatialReference(""))
            using (var to = new OSGeo.OSR.SpatialReference(""))
            {
                from.SetFromUserInput("WGS84");
                to.SetFromUserInput(srs);
                using (var transformation = new OSGeo.OSR.CoordinateTransformation(from, to))
                {
                    // All at once is much faster than one by one.  GDAL writes the results over the numbers it is given
                    double[] x = (double[])lon.Clone(), y = (double[])lat.Clone(), z = new double[lon.Length];
                    try { transformation.TransformPoints(x.Length, x, y, z); }
                    catch (ApplicationException) { /* points it can't convert have infinite numbers, which are checked below */ }
                    for (int i = 0; i < points.Length; i++)
                    {
                        points[i] = new Point3d(x[i], y[i], z[i]);
                        if (double.IsInfinity(x[i]) || double.IsNaN(x[i]) || double.IsInfinity(y[i]) || double.IsNaN(y[i])) points[i] = Point3d.Unset;
                        else points[i].Transform(move);
                    }
                }
            }
            return points;
        }

        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_import_osm;
    }

    /// <summary>Import OSM: places the data with Set SRS and the EarthAnchorPoint, in the units of the Rhino file.</summary>
    public class ImportOSM : ImportOsmBase, IUsesHeronSrs
    {
        public ImportOSM()
          : base("Import OSM", "ImportOSM",
              "Import an OpenStreetMap file (.osm): points, lines, regions and buildings.  Use Set EAP and Set SRS to place it in the model.")
        {
        }

        internal override bool SetPlacement(IGH_DataAccess DA, OsmSettings settings, List<OsmFile> files)
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Heron's Spatial Reference System (SRS): " + HeronSRS.Instance.SRS);
            Transform toModel;
            string srs = HeronSRS.Instance.SRS;
            using (var heron = new OSGeo.OSR.SpatialReference(""))
            {
                heron.SetFromUserInput(srs);
                Message = SrsText.Label(heron);
                if (ModelLocation.IsMissing(this)) return false;
                toModel = Heron.Convert.GetUserSRSToHeronSRSTransform(heron);
            }
            settings.Place = (lon, lat) => ToPoints(lon, lat, srs, toModel);
            settings.MetersToModel = RhinoMath.UnitScale(UnitSystem.Meters, RhinoDoc.ActiveDoc.ModelUnitSystem);
            settings.Tolerance = DocumentTolerance();
            settings.AngleTolerance = DocumentAngleTolerance();
            return true;
        }

        public override Guid ComponentGuid => new Guid("6E1B7C5A-2D0F-4B83-9A64-51C7E0B3F2D8");
    }

    /// <summary>
    /// Import OSM Lite: works in meters in a map system of its own, so it needs no location and no open Rhino file.  It uses nothing from Set SRS or
    /// Set EAP by itself, because those settings are shared by everything that runs in the same Rhino.
    /// </summary>
    public class ImportOSMLite : ImportOsmBase
    {
        public ImportOSMLite()
          : base("Import OSM Lite", "IOL",
              "A lite version of Import OSM that also runs without an open Rhino file, such as in Rhino Compute.  Everything is in meters, in the UTM zone the data is in, " +
              "and the boundary has to be too.  Set EAP and the units of the Rhino file are not used.")
        {
        }

        protected override void AddLocationInputs(GH_InputParamManager pManager)
        {
            int anchor = pManager.AddPointParameter("Earth Anchor Point", "eap", "Optional point with the longitude as X and the latitude as Y, in degrees, such as {-122.4058, 37.8024}.  This place goes to 0,0, " +
                "and its UTM zone is used.  Draw the boundary around 0,0 then.  Without it, the results are at their UTM coordinates, often millions of meters from 0,0.", GH_ParamAccess.item);
            int srs = pManager.AddTextParameter("SRS", "SRS", "Optional coordinate system to use instead of UTM: a code such as EPSG:26910, or the WKT output of Set SRS.  " +
                "The results are always in meters, also if the coordinate system is in feet.", GH_ParamAccess.item);
            pManager[anchor].Optional = true;
            pManager[srs].Optional = true;
        }

        internal override bool SetPlacement(IGH_DataAccess DA, OsmSettings settings, List<OsmFile> files)
        {
            // Without an anchor point, the first file with points in it decides the zone.  All files use the same one, so they fit together
            var middles = files.Select(MiddleOf).Where(p => p.IsValid).ToList();
            Point3d anchor = Point3d.Unset;
            if (DA.GetData("Earth Anchor Point", ref anchor))
            {
                if (!anchor.IsValid || Math.Abs(anchor.X) > 180 || Math.Abs(anchor.Y) > 90)
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Earth Anchor Point needs the longitude as X, from -180 to 180, and the latitude as Y, from -90 to 90." +
                        (Math.Abs(anchor.X) <= 90 && Math.Abs(anchor.Y) <= 180 ? "  Are the two switched?" : ""));
                    return false;
                }
            }
            else if (middles.Count == 0) return true;   // nothing to place, and the user was told why

            var center = anchor.IsValid ? anchor : middles[0];
            int zone = Utm.Zone(center.X, center.Y);
            string srs = "EPSG:" + Utm.Epsg(zone, center.Y), name = "UTM zone " + zone + (center.Y < 0 ? "S" : "N") + " (" + srs + ")";
            double toMeters = 1;
            Message = "UTM " + zone + (center.Y < 0 ? "S" : "N");

            string text = null;
            bool own = DA.GetData("SRS", ref text) && !string.IsNullOrWhiteSpace(text);
            if (own)
            {
                // Set SRS text can end with a vertical datum, such as +NAVD88.  Everything here is on the ground, so only the first half counts
                HeronSRS.Split(text, out string horizontal, out _);
                using (var given = new OSGeo.OSR.SpatialReference(""))
                {
                    bool isRead = false;
                    try { isRead = given.SetFromUserInput(horizontal) == 0; } catch (ApplicationException) { /* told below */ }
                    if (!isRead) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "SRS is not a coordinate system that can be read.  Use a code such as EPSG:26910, or the WKT output of Set SRS."); return false; }
                    if (given.IsProjected() == 1)
                    {
                        srs = horizontal;
                        toMeters = given.GetLinearUnits();
                        Message = SrsText.Label(given);
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, settings.About = "Coordinates are in meters, in " + Message + " from the SRS input." +
                            (Math.Abs(toMeters - 1) > 1e-9 ? "  That system uses " + given.GetLinearUnitsName() + ", so its coordinates were multiplied by " + toMeters.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture) + ".  The boundary has to be in meters too." : ""));
                    }
                    else
                    {
                        own = false;
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "The SRS " + SrsText.Label(given) + " is not used, because it is in degrees and buildings need meters.  " + name + " was used instead.");
                    }
                }
            }
            if (!own) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, settings.About = "Coordinates are in meters, in " + name + ", the zone of the " + (anchor.IsValid ? "Earth Anchor Point." : files.Count > 1 ? "first file." : "file."));

            var move = Transform.Scale(Point3d.Origin, toMeters);
            if (anchor.IsValid)
            {
                var origin = ToPoints(new[] { anchor.X }, new[] { anchor.Y }, srs, Transform.Identity)[0];
                if (!origin.IsValid) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Earth Anchor Point is outside the area that " + Message + " can be used for."); return false; }
                move *= Transform.Translation(-origin.X, -origin.Y, 0);
            }
            settings.Place = (lon, lat) => ToPoints(lon, lat, srs, move);

            // UTM stretches lengths by about 1% at 10 degrees from the middle of its zone, and more beyond that
            if (!own && middles.Any(p => Math.Abs(Utm.FromMiddle(p.X, zone)) > 10))
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Some of the data is far away from " + name + ", so its size and shape are off there." + (anchor.IsValid ? "  Check the Earth Anchor Point: the longitude is X and the latitude is Y." : ""));
            return true;
        }

        /// <summary>The middle of a file as a longitude and latitude: of the area it says it covers, or else of its points.</summary>
        private static Point3d MiddleOf(OsmFile file)
        {
            if (file.Lon.Count == 0) return Point3d.Unset;
            var b = file.Bounds ?? new[] { file.Lon.Min(), file.Lat.Min(), file.Lon.Max(), file.Lat.Max() };
            return new Point3d((b[0] + b[2]) / 2, (b[1] + b[3]) / 2, 0);
        }

        // The icon on the Heron tab and on the canvas
        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_import_osm_lite;

        public override Guid ComponentGuid => new Guid("C94D2E17-83AF-4F6B-B1D5-7A20E6F8439C");
    }
}
