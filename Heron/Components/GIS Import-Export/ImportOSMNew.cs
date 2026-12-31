// The new versions of Import OSM and Import OSM Lite, which will replace the ones in ImportOSM.cs and ImportOSMLite.cs.  While they are
// being built, old and new are both on the GIS Import | Export tab, and the new ones have "New" in their name.
//
// How this file is organized:
// - ImportOsmBase has the inputs, the outputs and SolveInstance, which both components share.
// - ImportOSMNew and ImportOSMLiteNew only say where a latitude and longitude goes in the model.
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
            pManager.AddCurveParameter("Boundary", "boundary", "Closed curves around the area to import.  They can have any shape.  Everything that touches the inside, or goes around it, " +
                "is imported whole.  Curves on the same branch are one boundary, and a curve inside another one is a hole.  Without a boundary, everything in the file is imported.", GH_ParamAccess.tree);
            pManager.AddTextParameter("OSM Data Location", "filePath", "File paths of the OpenStreetMap files (.osm).  Branches of files are matched one to one with branches of Boundary; " +
                "a single branch of either is used with every branch of the other.  Several files on one branch each get their own sub-branch.  " +
                "A feature that is in two files comes in twice.", GH_ParamAccess.tree);
            // A number input whose right-click menu lists all the primary features with tick boxes
            pManager.AddParameter(new OsmPrimaryFeatureParam(), OsmPrimaryFeatures.InputName, OsmPrimaryFeatures.InputNickname, OsmPrimaryFeatures.Hover, GH_ParamAccess.list);
            pManager.AddTextParameter("Filter Fields", "filterFields", "Import only features that have one of these fields, such as highway, building or leisure.", GH_ParamAccess.list);
            pManager.AddTextParameter("Filter Field,Value", "filterFieldValue", "Import only features that have one of these fields with this value.  " +
                "Write the field, a comma and the value, such as 'addr:street,Main Street'.", GH_ParamAccess.list);
            pManager.AddBooleanParameter("Mesh", "mesh", "True (the default) gives regions, such as parks and lakes, and buildings as meshes.  False gives Breps.  " +
                "Regions are flat and keep their holes.", GH_ParamAccess.item, true);
            pManager.AddBooleanParameter("Clipped", "clipped", "True (the default) imports only what touches or surrounds the boundary.  False imports everything in the file.",
                GH_ParamAccess.item, true);

            pManager[0].Optional = true;
            pManager[2].Optional = true;
            pManager[3].Optional = true;
            pManager[4].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddCurveParameter("Extents", "extents", "Outline of the area each file covers, if the file says so in a 'bounds' element.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Fields", "fields", "Names of the fields (tags) of each feature, after its OpenStreetMap id and type.  " +
                "Every feature is on a branch {input path;file;primary feature;feature}, such as {0;0;11;25} for a road.  Primary feature 11 is Highway.  The input " + OsmPrimaryFeatures.InputName + " lists them all.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Values", "values", "Values of the fields, in the same order as Fields.", GH_ParamAccess.tree);
            pManager.AddGeometryParameter("Feature Geometry", "featureGeometry", "Points, lines and areas, on the same branches as Fields.  Areas are flat meshes or Breps.  " +
                "Lines, including walls and roads that go around, are curves.  The branches of building parts are empty.", GH_ParamAccess.tree);
            pManager.AddGeometryParameter("Buildings", "buildings", "Buildings and building parts as solids, on the same branches as Fields.  All are primary feature 6.  The parts of a building are on " +
                "sub-branches, such as {0;0;6;7;0} and {0;0;6;7;1} for the building on {0;0;6;7}.  Parts without a building have a branch like a building.", GH_ParamAccess.tree);
        }

        /// <summary>
        /// Fills in the settings that depend on the coordinate system: where a latitude and longitude goes, the units and the tolerance.
        /// Gives false, after saying why on the component, if that isn't possible.
        /// </summary>
        internal abstract bool SetPlacement(OsmSettings settings);

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            if (!DA.GetDataTree(1, out GH_Structure<GH_String> files)) return;
            DA.GetDataTree(0, out GH_Structure<GH_Curve> boundaries);
            var primary = new List<int>();
            var keys = new List<string>();
            var keyValues = new List<string>();
            bool mesh = true, clipped = true;
            DA.GetDataList(2, primary);
            DA.GetDataList(3, keys);
            DA.GetDataList(4, keyValues);
            DA.GetData(5, ref mesh);
            DA.GetData(6, ref clipped);

            if (!GdalConfiguration.Configure(this)) return;
            var settings = new OsmSettings { AsMesh = mesh };
            if (!SetPlacement(settings)) return;
            if (!SetFilters(settings, primary, keys, keyValues)) return;

            // Pair the branches of files and boundaries the way Import Vector does: branch 1 with branch 1, branch 2 with branch 2 and so on.
            // A tree with fewer branches repeats its last branch for the rest.  Outputs follow the paths of the tree with more branches
            var trees = new OsmTrees();
            var read = new Dictionary<string, (OsmFile File, Point3d[] Places)>();
            int boundaryCount = boundaries?.Branches.Count ?? 0, fileCount = files.Branches.Count;
            for (int pair = 0; pair < Math.Max(boundaryCount, fileCount); pair++)
            {
                int boundaryBranch = Math.Min(pair, boundaryCount - 1), fileBranch = Math.Min(pair, fileCount - 1);   // -1 if there are none
                if (fileBranch < 0) return;
                GH_Path pairPath = fileCount >= boundaryCount ? files.get_Path(fileBranch) : boundaries.get_Path(boundaryBranch);
                settings.Boundary = clipped ? BoundaryFrom(boundaryBranch < 0 ? null : boundaries.Branches[boundaryBranch], settings.Tolerance) : null;

                // Each file gets its number, also if it is the only one, so the branches are always equally long
                for (int i = 0; i < files.Branches[fileBranch].Count; i++)
                    ImportFile(files.Branches[fileBranch][i]?.Value, pairPath.AppendElement(i), settings, trees, read, files.DataCount > 1);
            }

            DA.SetDataTree(0, trees.Extents);
            DA.SetDataTree(1, trees.Fields);
            DA.SetDataTree(2, trees.Values);
            DA.SetDataTree(3, trees.Geometry);
            DA.SetDataTree(4, trees.Buildings);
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

        /// <summary>Imports one file with one boundary.  A file that can't be read gives a message, and the others still come in.</summary>
        /// <param name="read">The files read so far.  A file used with several boundaries is only read and placed once.</param>
        /// <param name="several">True to put the name of the file in messages.</param>
        private void ImportFile(string path, GH_Path branch, OsmSettings settings, OsmTrees trees, Dictionary<string, (OsmFile File, Point3d[] Places)> read, bool several)
        {
            void Tell(GH_RuntimeMessageLevel level, string text) => AddRuntimeMessage(level, several && !string.IsNullOrEmpty(path) ? Path.GetFileName(path) + ": " + text : text);

            string problem = string.IsNullOrWhiteSpace(path) ? "A file path is empty." : SourceFile.Problem(path) ?? (File.Exists(path) ? null : "There is no file at " + path);
            if (problem != null) { Tell(GH_RuntimeMessageLevel.Error, problem); return; }

            if (!read.TryGetValue(path, out var source))
            {
                try { source.File = OsmFile.Read(path); }
                catch (Exception ex) when (ex is InvalidOperationException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    Tell(GH_RuntimeMessageLevel.Error, ex.Message);
                    return;
                }
                source.Places = settings.Place(source.File.Lon.ToArray(), source.File.Lat.ToArray());
                read.Add(path, source);
                if (source.File.Problem != null) Tell(GH_RuntimeMessageLevel.Warning, source.File.Problem);
                if (!string.IsNullOrEmpty(source.File.Remark)) Tell(GH_RuntimeMessageLevel.Warning, "The server that made this file wrote: " + source.File.Remark);
            }

            int before = trees.Fields.PathCount;
            string notes = OsmImport.Run(source.File, source.Places, settings, trees, branch).Text();
            if (notes != null) Tell(GH_RuntimeMessageLevel.Warning, notes);
            // Say why nothing came in, unless one of the warnings above already does
            if (trees.Fields.PathCount == before && source.File.Problem == null && (notes == null || settings.Boundary != null))
                Tell(GH_RuntimeMessageLevel.Warning, source.File.Features.Count == 0 ? "The file is empty." :
                    settings.Boundary != null ? "Nothing was imported.  Check that the boundary is where the data is, and the primary features and filters." :
                    "Nothing was imported: nothing in the file is one of the primary features to keep and has tags that match the filters.");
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

        protected override System.Drawing.Bitmap Icon => Properties.Resources.shp;
    }

    /// <summary>Import OSM: places the data with Set SRS and the EarthAnchorPoint, in the units of the Rhino file.</summary>
    public class ImportOSMNew : ImportOsmBase, IUsesHeronSrs
    {
        public ImportOSMNew()
          : base("Import OSM New", "ImportOSM",
              "Import an OpenStreetMap file (.osm): points, lines, regions and buildings.  Use Set EAP and Set SRS to place it in the model.")
        {
        }

        internal override bool SetPlacement(OsmSettings settings)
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

    /// <summary>Import OSM Lite: keeps to Web Mercator meters, so it needs no location and no open Rhino file.</summary>
    public class ImportOSMLiteNew : ImportOsmBase
    {
        public ImportOSMLiteNew()
          : base("Import OSM Lite New", "IOL",
              "A lite version of Import OSM that also runs without an open Rhino file, such as in Rhino Compute.  Everything is in meters in Web Mercator (EPSG:3857), " +
              "and the boundary has to be too.  Set EAP and Set SRS are not used.")
        {
        }

        internal override bool SetPlacement(OsmSettings settings)
        {
            settings.Place = (lon, lat) => ToPoints(lon, lat, "EPSG:3857", Transform.Identity);
            Message = "EPSG:3857";
            return true;
        }

        public override Guid ComponentGuid => new Guid("C94D2E17-83AF-4F6B-B1D5-7A20E6F8439C");
    }
}
