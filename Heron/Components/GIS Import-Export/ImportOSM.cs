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
                "is imported whole, except that a route or another group of separate lines only keeps the lines that touch it.  Curves on the same branch are one boundary, and a curve inside another one is a hole.  Without a boundary, Clipped decides what comes in.", GH_ParamAccess.tree);
            pManager.AddTextParameter("OSM Data Location", "filePath", "File paths of the OpenStreetMap files (.osm).  Branches of files are matched one to one with branches of Boundary; " +
                "a single branch of either is used with every branch of the other.  Several files on one branch each get their own sub-branch.  " +
                "A feature that is in two files comes in twice.", GH_ParamAccess.tree);
            pManager.AddBooleanParameter("Clipped", "clipped", "True (the default) imports only what touches or surrounds the boundary.  Without a boundary, only Extents and the names of the fields come in, " +
                "and the Info output gives the number of features.  Use that to look at a large file first, and to draw a boundary on its extents.  " +
                "False imports everything in the file, and the boundary isn't used.", GH_ParamAccess.item, true);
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
            pManager.AddCurveParameter("Extents", "extents", "Outline of the area each file covers, if the file says so in a 'bounds' element.  " +
                "If it doesn't, and only the extents are shown because there is no boundary, it is the outline around all points in the file.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Fields", "fields", "Names of the fields (tags) of each feature, after its OpenStreetMap id and type.  " +
                "Every feature is on a branch {input path;file;primary feature;feature}, such as {0;0;11;25} for a road.  Primary feature 11 is Highway.  The input " + OsmPrimaryFeatures.InputName + " lists them all.  " +
                "If only the extents are shown because there is no boundary, all field names in the file are on its branch {input path;file}, the most used ones first.", GH_ParamAccess.tree);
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
            var notImported = new Dictionary<string, HashSet<OsmFile>>();   // files that only show their extents, and why.  For one message at the end
            int boundaryCount = boundaries?.Branches.Count ?? 0, fileCount = files.Branches.Count;
            for (int pair = 0; pair < Math.Max(boundaryCount, fileCount); pair++)
            {
                int boundaryBranch = Math.Min(pair, boundaryCount - 1), fileBranch = Math.Min(pair, fileCount - 1);   // -1 if there are none
                if (fileBranch < 0) return;
                GH_Path pairPath = fileCount >= boundaryCount ? files.get_Path(fileBranch) : boundaries.get_Path(boundaryBranch);
                string why = null;   // why there is no boundary to clip with.  Null if there is one, or if Clipped is False
                settings.Boundary = clipped ? BoundaryFrom(boundaryBranch < 0 ? null : boundaries.Branches[boundaryBranch], settings.Tolerance, out why) : null;
                if (why != null && boundaryCount > 1) why += " on branch " + boundaries.get_Path(boundaryBranch);

                // Each file gets its number, also if it is the only one, so the branches are always equally long
                for (int i = 0; i < files.Branches[fileBranch].Count; i++)
                {
                    string path = files.Branches[fileBranch][i]?.Value;
                    if (path == null || !read.TryGetValue(path, out var file)) continue;   // ReadFiles said why
                    if (why != null)
                    {
                        // As in Import Vector: nothing is built, so that looking at a large file is quick
                        ShowExtents(file, Path.GetFileName(path), why, pairPath.AppendElement(i), settings, trees);
                        if (!notImported.TryGetValue(why, out var same)) notImported.Add(why, same = new HashSet<OsmFile>());
                        same.Add(file);
                        continue;
                    }
                    if (!places.TryGetValue(file, out var points)) places.Add(file, points = settings.Place(file.Lon.ToArray(), file.Lat.ToArray()));
                    ImportFile(file, points, Path.GetFileName(path), files.DataCount > 1 ? Path.GetFileName(path) + ": " : "", pairPath.AppendElement(i), settings, trees);
                }
            }

            foreach (var reason in notImported)
            {
                // A file with a problem already has a message of its own, and a boundary wouldn't help it
                int count = reason.Value.Where(f => f.Problem == null).Sum(f => OsmImport.Count(f, settings));
                if (reason.Value.All(f => f.Problem != null)) continue;
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, OnlyExtents(reason.Key) + "  " + (count == 0 ? "There are no features that pass the filters." :
                    "There " + (count == 1 ? "is 1 feature" : "are " + count.ToString("N0") + " features") + ".  " + (reason.Key.StartsWith(NotClosed) ? "Close the curve" : "Add a boundary") + ", or set Clipped to False to import " + (count == 1 ? "it." : "them all.")));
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

        /// <summary>Makes one boundary from the curves of a branch.  Gives null if there are none or they can't be used.  Then why says so.</summary>
        private static OsmBoundary BoundaryFrom(List<GH_Curve> curves, double tolerance, out string why)
        {
            why = null;
            if (curves == null || curves.All(c => c?.Value == null)) { why = "there is no boundary"; return null; }
            var boundary = OsmBoundary.From(curves.Select(c => c?.Value), tolerance);
            if (boundary == null) why = NotClosed;
            return boundary;
        }

        private const string NotClosed = "there is a boundary that is not a closed curve";

        private static string OnlyExtents(string why) => "Only the extents and fields are shown, because Clipped is True and " + why + ".";

        /// <summary>Shows only the area and the field names of a file, for when Clipped is True and there is no boundary to clip with.</summary>
        private static void ShowExtents(OsmFile file, string fileName, string why, GH_Path branch, OsmSettings settings, OsmTrees trees)
        {
            OsmImport.Look(file, settings, trees, branch);
            int count = OsmImport.Count(file, settings);
            var info = new List<string> { fileName + ": 0 of " + count.ToString("N0") + (count == 1 ? " feature" : " features") + " imported" };
            if (settings.About != null) info.Add(settings.About);
            info.Add(OnlyExtents(why));
            trees.Info.AppendRange(info.Select(line => new GH_String(line)), branch);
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

        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_import_osm;
    }

    /// <summary>Import OSM: places the data with Set SRS and the EarthAnchorPoint, in the units of the Rhino file.</summary>
    public class ImportOSM : ImportOsmBase, IUsesHeronSrs
    {
        public ImportOSM()
          : base("Import OSM", "ImportOSM",
              "Import an OpenStreetMap file (.osm): points, lines, regions and buildings.  " +
              "Use it for the buildings, roads, parks, water and trees of a site model.  Use Set EAP and Set SRS to place it in the model.")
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
            settings.Place = (lon, lat) => LiteLocation.ToPoints(lon, lat, srs, toModel);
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
            int anchor = pManager.AddPointParameter(LiteLocation.AnchorName, "eap", "Optional point with the longitude as X and the latitude as Y, in degrees, such as {-122.4058, 37.8024}.  This place goes to 0,0, " +
                "and its UTM zone is used.  Draw the boundary around 0,0 then.  Without it, the results are at their UTM coordinates, often millions of meters from 0,0.", GH_ParamAccess.item);
            int srs = pManager.AddTextParameter(LiteLocation.SrsName, "SRS", "Optional coordinate system to use instead of UTM: a code such as EPSG:26910, or the WKT output of Set SRS.  " +
                "The results are always in meters, also if the coordinate system is in feet.", GH_ParamAccess.item);
            pManager[anchor].Optional = true;
            pManager[srs].Optional = true;
        }

        internal override bool SetPlacement(IGH_DataAccess DA, OsmSettings settings, List<OsmFile> files)
        {
            // Without an anchor point, the first file with points in it decides the zone.  All files use the same one, so they fit together
            var middles = files.Select(MiddleOf).Where(p => p.IsValid).ToList();
            if (!LiteLocation.ReadAnchor(this, DA, out var anchor)) return false;
            if (!anchor.IsValid && middles.Count == 0)
            {
                // Nothing to place, and the user was told why
                settings.Place = (lon, lat) => lon.Select(_ => Point3d.Unset).ToArray();
                return true;
            }

            var location = LiteLocation.Read(this, DA, anchor, middles, files.Count > 1, "buildings need meters", true);
            if (location == null) return false;
            settings.About = location.About;
            settings.Place = (lon, lat) => LiteLocation.ToPoints(lon, lat, location.Srs, location.Move);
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
