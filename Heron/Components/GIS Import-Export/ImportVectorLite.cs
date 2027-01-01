// Import Vector Lite: reads vector files without Set SRS, Set EAP or an open Rhino file, so it also runs in Rhino Compute.
//
// It works in one of two ways:
// - Without location inputs, everything stays as it is in the file: its coordinates, such as degrees or feet, and its heights.
// - With an Earth Anchor Point, an SRS or both, everything is in meters in one map system.  LiteLocation.cs works out which one and where 0,0 is, in the
//   same way as for Import OSM Lite, so the two line up.
//
// The steps in SolveInstance:
// 1. Read the location inputs.
// 2. Pair each boundary with its files, open each file and go through its layers.
// 3. Let GDAL give the features that touch the boundary, and collect their shapes and values.
// 4. Turn the shapes into Grasshopper geometry (VectorShapes.cs).  FeatureGeometryParam.cs bakes them with their data.

using System;
using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using OSGeo.OGR;
using OSGeo.OSR;
using Rhino.Geometry;

namespace Heron
{
    public class ImportVectorLite : HeronComponent
    {
        /// <summary>1 mm.  Not the tolerance of the Rhino file, because there may not be one.</summary>
        private const double Tolerance = 0.001;

        /// <summary>A degree is about 100,000 meters.  Shapes in degrees are made this much larger while Rhino works on them, because a building is only 0.0001 degrees wide.</summary>
        private const double DegreeScale = 100000;

        public ImportVectorLite() : base("Import Vector Lite", "IVL", "A lite version of Import Vector that also runs without an open Rhino file, such as in Rhino Compute.  " +
            "It imports SHP, GeoJSON, GeoPackage, OSM, KML, MVT, GML and GDB.  The data keeps its own coordinates and units, or is placed in meters with an Earth Anchor Point, an SRS or both.  " +
            "Set SRS, Set EAP and the units of the Rhino file are not used.", "GIS Import | Export")
        {
        }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            int boundary = pManager.AddCurveParameter("Boundary", "boundary", "Closed curve(s) around the area to import, in the same coordinates as the result.  Features that touch the inside come in whole.  " +
                "Curves on the same branch are one boundary.  Without a boundary, everything in the file is imported.", GH_ParamAccess.tree);
            pManager.AddTextParameter("File Path", "filepath", "File path(s) for the vector data source(s).  Branches of File Path are matched one to one with branches of Boundary; " +
                "a single branch of either is used with every branch of the other.  Several files on one branch each get their own sub-branch.", GH_ParamAccess.tree);
            int anchor = pManager.AddPointParameter(LiteLocation.AnchorName, "eap", "Optional point with the longitude as X and the latitude as Y, in degrees, such as {-122.4058, 37.8024}.  This place goes to 0,0 " +
                "and everything is in meters, in its UTM zone or in the SRS input.  Draw the boundary around 0,0 then.  Without this and without an SRS, the data keeps the coordinates of the file.", GH_ParamAccess.item);
            int srs = pManager.AddTextParameter(LiteLocation.SrsName, "SRS", "Optional coordinate system to put the data in: a code such as EPSG:26910, or the WKT output of Set SRS.  " +
                "The results are always in meters, also if the coordinate system is in feet.  Heights come out in meters too if the file says what unit they are in.  They keep their vertical datum, also if this text ends with one.", GH_ParamAccess.item);
            pManager.AddParameter(VectorShapes.NewInput(), VectorShapes.InputName, "outputType", VectorShapes.InputHover, GH_ParamAccess.item);
            foreach (int optional in new[] { boundary, anchor, srs }) pManager[optional].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Info", "info", "What was imported from each file, one branch {input path;file} for each: the number of features, the layers with their coordinate system and heights, and notes such as features without a shape.", GH_ParamAccess.tree);
            pManager.AddCurveParameter("Data Extents", "extents", "Rectangle around all features of each layer, in the same coordinates as Feature Geometry.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Fields", "fields", "Names of the data fields, one branch {input path;file;layer} for each layer.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Values", "values", "Values of the fields, in the same order, one branch {input path;file;layer;feature} for each feature.  " +
                "A field without a value, which the feature doesn't have or which is empty in the database, is null, shown as <null> in a Panel, and keeps its place in the list.  An empty text stays empty.", GH_ParamAccess.tree);
            // A geometry output that bakes the values along with the shapes
            pManager.AddParameter(new FeatureGeometryParam(), "Feature Geometry", "featureGeomery", "The shapes of each feature, on the same branches as Values: points, curves for lines, and for polygons what Output Type says.  " +
                "With Points Only, the points of polygons and of features with several parts are on sub-branches of the feature.  " +
                "Baked from here or from the component, each object gets its fields and values as attribute user text.  If there is a field called name, in any capitals, it becomes the object's name.", GH_ParamAccess.tree);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            DA.GetDataTree("Boundary", out GH_Structure<GH_Curve> boundaries);
            DA.GetDataTree("File Path", out GH_Structure<GH_String> files);
            if (!VectorShapes.ReadInput(this, DA, out VectorOutput outputType)) return;
            if (!GdalConfiguration.Configure(this)) return;
            Message = "";

            var info = new VectorInfo(this);
            var converters = new List<VectorShapes>();
            var extents = new GH_Structure<GH_Curve>();
            var fields = new GH_Structure<GH_String>();
            var values = new GH_Structure<GH_String>();
            var geometry = new GH_Structure<IGH_GeometricGoo>();

            // The files are closed when this block ends, also if something goes wrong
            using (var sources = new Sources(this))
            {
                bool isPlaced = ReadLocation(DA, boundaries, files, sources, out LiteLocation location);

                // Nearly always one list.  Shapes are only kept apart if their heights are in different units, or if only some of them are in degrees
                var shapes = new Dictionary<(double HeightUnit, double WorkScale), List<(GH_Path, Geometry)>>();

                // Pair the branches of Boundary and File Path: branch 1 with branch 1, branch 2 with branch 2 and so on.  A tree with fewer branches
                // repeats its last branch for the rest.  Outputs follow the paths of the tree with more branches
                int boundaryCount = boundaries.Branches.Count, fileCount = files.Branches.Count;
                for (int pair = 0; pair < Math.Max(boundaryCount, fileCount); pair++)
                {
                    int boundaryBranch = Math.Min(pair, boundaryCount - 1), fileBranch = Math.Min(pair, fileCount - 1);   // -1 if there are none
                    if (fileBranch < 0) break;
                    GH_Path pairPath = fileCount >= boundaryCount ? files.get_Path(fileBranch) : boundaries.get_Path(boundaryBranch);
                    var boundary = new Boundary(this, boundaryBranch < 0 ? null : boundaries.Branches[boundaryBranch]);

                    // Each file gets its number, also if it is the only one, so the branches are always equally long
                    for (int i = 0; i < files.Branches[fileBranch].Count; i++)
                    {
                        string file = files.Branches[fileBranch][i]?.Value;
                        info.StartFile(pairPath.AppendElement(i), file);
                        if (string.IsNullOrWhiteSpace(file)) continue;
                        var source = isPlaced ? sources.Open(file) : null;
                        if (source == null)
                        {
                            // The message is already on the component.  Info says what is wrong with this file
                            if (sources.IsUnreadable(file, out string gdalSays)) info.SayUnreadable(file, gdalSays);
                            else info.Say("The location inputs can't be used.  The message on the component says why.");
                            continue;
                        }
                        info.Say(location?.About ?? "Coordinates are as in the file.");
                        if (boundary.Problem != null) info.Say(boundary.Problem);
                        if (boundary.IsEmpty) info.Say("There is no boundary, so everything in the file was imported.");
                        if (source.GetLayerCount() == 0) info.Say("There are no layers in this file.");
                        for (int layer = 0; layer < source.GetLayerCount(); layer++)
                            ReadLayer(source, layer, pairPath.AppendElement(i).AppendElement(layer), boundary, location, info, extents, fields, values, geometry, shapes);
                        sources.Close(file);
                    }
                }

                foreach (var group in shapes)
                {
                    // The heights are made meters here, together with the move to the model
                    var toModel = Transform.Scale(Plane.WorldXY, 1, 1, group.Key.HeightUnit) * (location?.Move ?? Transform.Identity);
                    var converter = new VectorShapes(outputType, toModel, Tolerance, group.Key.WorkScale);
                    converter.ConvertAll(group.Value, geometry);
                    converters.Add(converter);
                }
            }

            VectorShapes.AddWarnings(this, converters.ToArray());
            DA.SetDataTree(0, info.ToTree(converters.ToArray()));
            DA.SetDataTree(1, extents);
            DA.SetDataTree(2, fields);
            DA.SetDataTree(3, values);
            DA.SetDataTree(4, geometry);
            Params.Output.OfType<FeatureGeometryParam>().First().RememberFeatures(geometry, fields, values, "name");
        }

        /// <summary>
        /// Reads the two location inputs.  location is null if neither is used, and the data then keeps its own coordinates.  Gives false, after saying why on the
        /// component, if the inputs can't be used.
        /// </summary>
        private bool ReadLocation(IGH_DataAccess DA, GH_Structure<GH_Curve> boundaries, GH_Structure<GH_String> files, Sources sources, out LiteLocation location)
        {
            location = null;
            if (!LiteLocation.ReadAnchor(this, DA, out Point3d anchor)) return false;
            string srs = null;
            DA.GetData(LiteLocation.SrsName, ref srs);
            if (!anchor.IsValid && string.IsNullOrWhiteSpace(srs)) return true;

            // The middle of the data gives the UTM zone if there is no anchor point, and a warning if the data is far away from it.  With both an anchor and a
            // boundary it isn't needed: only what is in the boundary comes in, and a file of a whole country can have its middle anywhere
            var middles = new List<Point3d>();
            if (!anchor.IsValid || boundaries.DataCount == 0)
                foreach (string file in files.AllData(true).Select(f => (f as GH_String)?.Value).Distinct())
                {
                    var source = sources.Open(file);
                    for (int i = 0; i < (source?.GetLayerCount() ?? 0); i++)
                    {
                        var middle = MiddleOf(source, source.GetLayerByIndex(i));
                        if (middle.IsValid) middles.Add(middle);
                    }
                }
            if (!anchor.IsValid && middles.Count == 0)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "The data can't be placed, because no file has shapes at a known place.");
                return false;
            }
            location = LiteLocation.Read(this, DA, anchor, middles, files.DataCount > 1, "the results are in meters", false);
            return location != null;
        }

        /// <summary>The middle of a layer as a longitude and latitude.  Point3d.Unset if it has no shapes, or if its coordinates can't be converted.</summary>
        private static Point3d MiddleOf(DataSource source, Layer layer)
        {
            var box = new Envelope();
            layer.GetExtent(box, 1);
            if (box.MinX == box.MaxX && box.MinY == box.MaxY && !VectorShapes.HasShapes(layer)) return Point3d.Unset;
            using (var srs = LiteLocation.Horizontal(SrsOf(source, layer, out _)))
            using (var wgs = new SpatialReference(""))
            {
                wgs.SetFromUserInput("WGS84");
                using (var transform = new OSGeo.OSR.CoordinateTransformation(srs, wgs))
                {
                    var p = new[] { (box.MinX + box.MaxX) / 2, (box.MinY + box.MaxY) / 2, 0 };
                    try { transform.TransformPoint(p); } catch (ApplicationException) { return Point3d.Unset; }
                    return Math.Abs(p[0]) <= 180 && Math.Abs(p[1]) <= 90 ? new Point3d(p[0], p[1], 0) : Point3d.Unset;   // infinite if it can't be converted
                }
            }
        }

        /// <summary>Reads one layer: its extents and field names, and then the values and shapes of the features that touch the boundary.</summary>
        private void ReadLayer(DataSource source, int number, GH_Path path, Boundary boundary, LiteLocation location, VectorInfo info, GH_Structure<GH_Curve> extents, GH_Structure<GH_String> fields,
            GH_Structure<GH_String> values, GH_Structure<IGH_GeometricGoo> geometry, Dictionary<(double, double), List<(GH_Path, Geometry)>> shapes)
        {
            var layer = source.GetLayerByIndex(number);
            info.StartLayer(path);
            if (layer == null) { info.Warn("Layer " + number + " of this file couldn't be read.", GH_RuntimeMessageLevel.Error); return; }
            string name = "Layer #" + number;
            long total = layer.GetFeatureCount(1);
            info.Count(0, total);

            var fileSrs = SrsOf(source, layer, out string aboutSrs);
            info.Say(name + " " + layer.GetName() + ": " + total.ToString("N0") + (total == 1 ? " feature, " : " features, ") + aboutSrs);

            // With a location, X and Y go from the file's map system to the one of the location.  Heights don't take part in that: PROJ would treat them differently
            // from one system to the next.  They are only multiplied, if the file says what unit they are in
            SpatialReference from = null, to = null;
            double heightUnit = 1;
            bool unitKnown = false;
            if (location != null)
            {
                from = LiteLocation.Horizontal(fileSrs);
                to = new SpatialReference("");
                to.SetFromUserInput(location.Srs);
                unitKnown = LiteLocation.HeightUnit(fileSrs, out heightUnit);
            }
            // Degrees only stay degrees without a location
            double workScale = location == null && fileSrs.IsGeographic() == 1 ? DegreeScale : 1;
            Transform toModel = location?.Move ?? Transform.Identity;

            // The rectangle around the data.  Turned to another map system it is a little skewed, so this is the rectangle around that
            var box = new Envelope();
            layer.GetExtent(box, 1);
            Rectangle3d rectangle;
            using (var ring = new Geometry(wkbGeometryType.wkbLinearRing))
            {
                foreach (var (x, y) in new[] { (box.MinX, box.MinY), (box.MaxX, box.MinY), (box.MaxX, box.MaxY), (box.MinX, box.MaxY), (box.MinX, box.MinY) }) ring.AddPoint_2D(x, y);
                if (location != null)
                {
                    ring.AssignSpatialReference(from);
                    try { ring.TransformTo(to); }
                    catch (ApplicationException)
                    {
                        // Such as the whole world in UTM.  The features in the boundary can still be fine
                        info.Say(name + " covers more than " + location.Label + " can show, so there are no Data Extents for it.");
                        ring.Empty();
                    }
                }
                var corners = new BoundingBox(Enumerable.Range(0, ring.GetPointCount()).Select(i => { var p = new Point3d(ring.GetX(i), ring.GetY(i), 0); p.Transform(toModel); return p; }));
                rectangle = corners.IsValid ? new Rectangle3d(Plane.WorldXY, corners.Min, corners.Max) : Rectangle3d.Unset;
            }
            if (rectangle.IsValid) extents.Append(new GH_Curve(rectangle.ToNurbsCurve()), path); else extents.EnsurePath(path);

            var definition = layer.GetLayerDefn();
            fields.AppendRange(Enumerable.Range(0, definition.GetFieldCount()).Select(i => new GH_String(definition.GetFieldDefn(i).GetNameRef())), path);

            // A layer without any shapes, such as a table, can't be clipped.  Its values still come in.  A layer with a single point has extents without a size too, but it has a shape
            if (!boundary.IsEmpty && (box.MinX != box.MaxX || box.MinY != box.MaxY || VectorShapes.HasShapes(layer)))
            {
                if (rectangle.IsValid && boundary.IsOutside(rectangle, workScale))
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "One or more clipping boundaries may be outside the bounds of the vector datasource.");
                    info.Say(name + " may be outside the boundary.");
                }
                using (var filter = boundary.ForGdal(toModel, workScale))
                {
                    filter.AssignSpatialReference(location == null ? fileSrs : to);
                    if (location != null)
                        try { filter.TransformTo(from); }
                        catch (ApplicationException)
                        {
                            info.Warn(name + " wasn't imported, because the boundary can't be converted to the coordinate system of the file.  Is it drawn in meters, around 0,0 if there is an Earth Anchor Point?", GH_RuntimeMessageLevel.Error);
                            return;
                        }
                    layer.SetSpatialFilter(filter);   // from here on, GDAL only gives the features that touch the boundary
                }
            }

            if (!shapes.TryGetValue((heightUnit, workScale), out var list)) shapes.Add((heightUnit, workScale), list = new List<(GH_Path, Geometry)>());
            int noShape = 0, notPlaced = 0, count = 0;
            bool anyHeights = false;
            using (var move = location == null ? null : new SharedTransform(to))
            {
                Feature feature;
                while ((feature = layer.GetNextFeature()) != null)
                    using (feature)
                    {
                        var featurePath = path.AppendElement(count++);
                        var own = VectorShapes.ReadValues(feature);
                        if (own.Count > 0) values.AppendRange(own, featurePath);

                        // A feature can have values but no shape (issue #52).  Its branch in Feature Geometry is empty then, so the branches still line up
                        var shape = feature.GetGeometryRef();
                        if (shape == null || shape.IsEmpty()) { geometry.EnsurePath(featurePath); noShape++; continue; }

                        // A copy to work with.  Arcs, as in some geodatabases, become short straight lines
                        var copy = shape.GetLinearGeometry(0, null);
                        if (location != null)
                        {
                            anyHeights |= copy.Is3D() != 0;
                            copy.AssignSpatialReference(from);
                            try { move.Convert(copy); }
                            catch (ApplicationException) { copy.Dispose(); geometry.EnsurePath(featurePath); notPlaced++; continue; }
                        }
                        list.Add((featurePath, copy));
                    }
            }

            info.Count(count, total);
            if (noShape > 0)
                info.SayNoGeometry(name + " has ", noShape, "Values");
            if (notPlaced > 0)
                info.Warn(name + " has " + notPlaced + (notPlaced == 1 ? " feature" : " features") + " outside the area that " + location.Label +
                    " can be used for.  Their branches in Feature Geometry are empty.");
            if (anyHeights)
                info.Say(name + (!unitKnown ? ": the heights are as in the file, because it doesn't say what unit they are in." :
                    (heightUnit == 1 ? ": the heights are in meters" : ": the heights were multiplied by " + heightUnit.ToString("0.#########", System.Globalization.CultureInfo.InvariantCulture) + " to get meters") + ".  They keep the vertical datum of the file."));
        }

        // ---------- Coordinate systems ----------

        /// <summary>The coordinate system of a layer.  If the file doesn't say, it is longitude and latitude, except for map tiles (MVT), which are always in Web Mercator.</summary>
        /// <param name="about">Which one, for the Info output.</param>
        private static SpatialReference SrsOf(DataSource source, Layer layer, out string about)
        {
            var own = layer.GetSpatialRef();
            bool isUsable = false;
            try { isUsable = own != null && own.Validate() == 0; } catch (ApplicationException) { }
            if (isUsable)
            {
                about = "in " + SrsText.Label(own);
                return own;
            }
            string assumed = own == null && source.GetDriver().GetName() == "MVT" ? "EPSG:3857" : "WGS84";
            about = "in " + assumed + (own == null ? ", because the file doesn't name a coordinate system" : ", because the coordinate system of the file is unknown or unsupported");
            var srs = new SpatialReference("");
            srs.SetFromUserInput(assumed);
            return srs;
        }

        // ---------- Files ----------

        /// <summary>
        /// The open files.  A large GeoJSON takes seconds to open, and the location inputs need a look at all files first, so a file stays open until it has been imported.
        /// </summary>
        private sealed class Sources : IDisposable
        {
            private readonly GH_Component _component;
            private readonly Dictionary<string, DataSource> _open = new Dictionary<string, DataSource>();
            // The files that can't be read, with what GDAL says about them
            private readonly Dictionary<string, string> _failed = new Dictionary<string, string>();
            private readonly List<string> _temporary = new List<string>();

            public Sources(GH_Component component) { _component = component; }

            /// <summary>Opens a file, or gives the one that is open already.  Null, after saying so on the component, if it can't be read.</summary>
            public DataSource Open(string file)
            {
                if (string.IsNullOrWhiteSpace(file) || _failed.ContainsKey(file)) return null;
                if (_open.TryGetValue(file, out var source)) return source;
                string why = null;
                try { source = file.EndsWith("gml", StringComparison.OrdinalIgnoreCase) ? OpenGml(file) : Ogr.Open(file, 0); }
                catch (ApplicationException e) { why = e.Message; }   // told below
                if (source != null) { _open.Add(file, source); return source; }
                _failed.Add(file, why);
                _component.AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "The vector datasource was unreadable by this component. It may not a valid file type for this component or otherwise null/empty.");
                return null;
            }

            /// <summary>True if a file was tried and couldn't be opened.  gdalSays can be null.</summary>
            public bool IsUnreadable(string file, out string gdalSays) => _failed.TryGetValue(file, out gdalSays);

            public void Close(string file)
            {
                if (!_open.Remove(file, out var source)) return;
                source.Dispose();
            }

            /// <summary>GML files, such as city models, are first copied to a GeoPackage in memory, without the layers and fields that are empty.</summary>
            private DataSource OpenGml(string file)
            {
                string copy = "/vsimem/heron_gml_" + Guid.NewGuid().ToString("N") + ".gpkg";
                _temporary.Add(copy);
                using (var data = OSGeo.GDAL.Gdal.OpenEx(file, 0, null, new[] { "REMOVE_UNUSED_LAYERS=YES", "REMOVE_UNUSED_FIELDS=YES" }, null))
                {
                    if (data == null) return null;
                    using (var options = new OSGeo.GDAL.GDALVectorTranslateOptions(new string[0]))
                        OSGeo.GDAL.Gdal.wrapper_GDALVectorTranslateDestName(copy, data, options, null, null)?.Dispose();
                }
                return Ogr.Open(copy, 0);
            }

            public void Dispose()
            {
                foreach (string file in _open.Keys.ToList()) Close(file);
                foreach (string copy in _temporary)
                    try { OSGeo.GDAL.Gdal.Unlink(copy); } catch (ApplicationException) { /* it was never made */ }
            }
        }

        // ---------- Boundaries ----------

        /// <summary>The curves of one branch as one boundary.</summary>
        private sealed class Boundary
        {
            private readonly List<Curve> _curves;
            private readonly bool _usable = true;

            public bool IsEmpty => _curves.Count == 0;
            /// <summary>What is wrong with the curves, or null.</summary>
            public string Problem { get; }

            public Boundary(GH_Component component, List<GH_Curve> curves)
            {
                _curves = (curves ?? new List<GH_Curve>()).Select(c => c?.Value).ToList();
                Problem = _curves.Any(c => c == null) ? "One or more clipping boundaries is null. Make sure all boundaries are closed and valid." :
                    _curves.Any(c => !c.IsValid) ? "Clipping boundary is not valid." :
                    _curves.Any(c => !c.IsClosed) ? "Clipping boundaries must be closed curves." : null;
                if (Problem == null) return;
                _usable = false;
                component.AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, Problem);
                component.AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Unable to create clipping boundary from input curves.");
            }

            private IEnumerable<Curve> Scaled(double scale) => _curves.Select(c => { var copy = c.DuplicateCurve(); copy.Scale(scale); return copy; });

            /// <summary>True if one of the curves doesn't touch the rectangle around the data.</summary>
            public bool IsOutside(Rectangle3d extents, double workScale)
            {
                if (!_usable) return false;
                extents.Transform(Transform.Scale(Point3d.Origin, workScale));
                return Scaled(workScale).Any(c => VectorShapes.IsOutside(c, extents, Tolerance));
            }

            /// <summary>The boundary as a GDAL polygon.  It is empty if the curves can't be used, and then nothing is imported.</summary>
            /// <param name="toModel">From the coordinates GDAL needs to the coordinates the boundary is drawn in.</param>
            public Geometry ForGdal(Transform toModel, double workScale)
            {
                // Rhino makes a mesh of the area inside the curves, and GDAL gets the faces of that mesh.  Curved boundaries become short straight lines this way
                var mesh = new Mesh();
                if (_usable)
                    foreach (var brep in Brep.CreatePlanarBreps(Scaled(workScale), Tolerance) ?? new Brep[0])
                        mesh.Append(Mesh.CreateFromBrep(brep, MeshingParameters.Default));
                toModel.TryGetInverse(out Transform back);
                return Heron.Convert.MeshToMultiPolygon(mesh, back * Transform.Scale(Point3d.Origin, 1 / workScale));
            }
        }

        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_import_vector_lite;

        public override Guid ComponentGuid => new Guid("493284A4-62A3-4C5D-A95E-7B9DA261C918");
    }
}
