// Turns the shapes in vector data into Grasshopper geometry, for the components with an Output Type input: Import Vector, Import Vector Lite,
// Get REST Vector and Get WFS Vector.
//
// Points and lines stay points and lines.  A polygon becomes what the user picked:
//   0 Meshes       The mesh Heron has always made (see Convert.cs).  Its area is checked, because Rhino's patch sometimes gives a wrong one
//                  without saying so, for example when an outline crosses itself.  Only then it is built again with PolygonRegion.cs.
//   1 Surfaces     A trimmed surface (a Brep) with its holes, also made by PolygonRegion.
//   2 Outlines     The edges as closed polylines.
//   3 Points Only  The corner points, for lines too.
//
// PolygonRegion only knows flat outlines seen from above.  A roof or a wall that lies in one sloped plane is therefore turned until it is
// horizontal, built there, and turned back.  See the class Polygon below.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using OSGeo.OGR;
using Rhino.Geometry;

namespace Heron
{
    /// <summary>What a polygon becomes.  The numbers are saved in definitions, so they never change.</summary>
    internal enum VectorOutput { Meshes = 0, Surfaces = 1, Outlines = 2, PointsOnly = 3 }

    internal sealed class VectorShapes
    {
        // ---------- The Output Type input ----------

        public const string InputName = "Output Type";

        /// <summary>The text that shows when hovering over the input.  It is complete, because AI assistants choose a value by it.</summary>
        public const string InputHover = "What polygons become in Feature Geometry.\n" +
            "0 = Meshes (the default): one mesh for each polygon, with its holes.\n" +
            "1 = Surfaces: one flat, trimmed surface (Brep) for each polygon, with its holes.  Use it for areas, offsets or extrusions.  " +
            "Sloped polygons keep their heights.  A polygon that isn't flat stays a mesh.\n" +
            "2 = Outlines: closed polylines with the heights from the file, first the outline of a polygon (counterclockwise), then its holes (clockwise).\n" +
            "3 = Points Only: the corner points of polygons and also of lines, with a sub-branch for each part.\n" +
            "With 0, 1 and 2, points and lines in the file stay points and curves.";

        /// <summary>The input itself: a number with a default, whose right-click menu lists the four choices by name.</summary>
        public static Param_Integer NewInput()
        {
            var input = new Param_Integer();
            input.AddNamedValue("Meshes", (int)VectorOutput.Meshes);
            input.AddNamedValue("Surfaces", (int)VectorOutput.Surfaces);
            input.AddNamedValue("Outlines", (int)VectorOutput.Outlines);
            input.AddNamedValue("Points Only", (int)VectorOutput.PointsOnly);
            input.SetPersistentData((int)VectorOutput.Meshes);
            return input;
        }

        /// <summary>Reads the input.  Gives false, after saying so on the component, if the number isn't one of the four.</summary>
        public static bool ReadInput(GH_Component component, IGH_DataAccess DA, out VectorOutput output)
        {
            int number = 0;
            DA.GetData(InputName, ref number);
            output = (VectorOutput)number;
            if (Enum.IsDefined(typeof(VectorOutput), output)) return true;
            component.AddRuntimeMessage(GH_RuntimeMessageLevel.Error, InputName + " is " + number + ", but it can only be 0 (Meshes), 1 (Surfaces), 2 (Outlines) or 3 (Points Only).");
            return false;
        }

        // ---------- Field values ----------

        /// <summary>
        /// The values of all fields of a feature.  A field without a value gets a null, which a Panel shows as &lt;null&gt;: the feature doesn't have the
        /// field, or the field is empty in the database.  The null keeps its place in the list, so that the values still line up with the fields.  A text
        /// without letters is a value, so it stays an empty text.
        /// </summary>
        public static List<GH_String> ReadValues(Feature feature)
        {
            int count = feature.GetFieldCount();
            var values = new List<GH_String>(count);
            for (int i = 0; i < count; i++) values.Add(feature.IsFieldSetAndNotNull(i) ? new GH_String(feature.GetFieldAsString(i)) : null);
            return values;
        }

        // ---------- Extents ----------

        /// <summary>
        /// True if any feature of the layer has a shape.  A layer with a single point has extents without a width and a height, just like a layer with
        /// no shapes at all, such as a table.  This tells them apart.  It stops at the first shape, and the layer can then be read from the start.
        /// </summary>
        public static bool HasShapes(Layer layer)
        {
            if (layer.GetGeomType() == wkbGeometryType.wkbNone) return false;
            bool found = false;
            Feature feature;
            layer.ResetReading();
            while (!found && (feature = layer.GetNextFeature()) != null)
                using (feature)
                {
                    var shape = feature.GetGeometryRef();
                    found = shape != null && !shape.IsEmpty();
                }
            layer.ResetReading();
            return found;
        }

        /// <summary>True if a closed boundary doesn't touch the rectangle around a layer's shapes.  The rectangle of a single point has no size.</summary>
        public static bool IsOutside(Curve boundary, Rectangle3d extents, double tolerance)
        {
            if (extents.Width == 0 && extents.Height == 0)
                return boundary.Contains(extents.Corner(0), Plane.WorldXY, tolerance) == PointContainment.Outside;
            return Curve.PlanarClosedCurveRelationship(extents.ToNurbsCurve(), boundary, Plane.WorldXY, tolerance) == RegionContainment.Disjoint;
        }

        // ---------- Converting ----------

        private readonly VectorOutput _output;
        private readonly Transform _toModel;
        private readonly double _tolerance;
        // Polygons are built this much larger and then made small again.  See the constructor
        private readonly double _workScale;
        private readonly Transform _toWork;

        /// <summary>
        /// How many polygons of one feature need a note, and where the feature is in the tree.  Each feature has its own, and one thread converts a whole
        /// feature, so the threads never count in the same place.
        /// </summary>
        private sealed class FeatureNotes
        {
            public GH_Path Path;
            public int NotFlat, StayedMesh, Rebuilt, LeftOut;
            public bool Any => NotFlat + StayedMesh + Rebuilt + LeftOut > 0;
        }
        // Only the features that need a note, for each layer.  The key is the path of the layer as text, because a dictionary doesn't see two GH_Paths with
        // the same numbers as equal
        private readonly Dictionary<string, List<FeatureNotes>> _notes = new Dictionary<string, List<FeatureNotes>>();

        /// <param name="toModel">Moves and scales coordinates of the Heron SRS to the Rhino model.</param>
        /// <param name="tolerance">The tolerance of the Rhino file.  A polygon is flat if all its corners are this close to one plane.</param>
        /// <param name="workScale">Only for results in degrees.  A building is about 0.0001 degrees wide, which is less than a normal tolerance, so Rhino
        /// can't build it.  With 100,000, a degree is about as long as it is in meters while the polygons are built.</param>
        public VectorShapes(VectorOutput output, Transform toModel, double tolerance, double workScale = 1)
        {
            _output = output;
            _toModel = toModel;
            _tolerance = tolerance;
            _workScale = workScale;
            _toWork = workScale == 1 ? toModel : Transform.Scale(Point3d.Origin, workScale) * toModel;
        }

        /// <summary>Converts features and puts each one on its branch of the tree.  The GDAL shapes aren't needed after that, unless keep is true.</summary>
        /// <param name="cancel">For a background job: stops between two features.</param>
        public void ConvertAll(List<(GH_Path Path, Geometry Shape)> features, GH_Structure<IGH_GeometricGoo> tree, bool keep = false, CancellationToken cancel = default)
        {
            if (_output == VectorOutput.PointsOnly)
            {
                // Nothing to calculate, so several threads wouldn't help
                foreach (var (path, shape) in features)
                {
                    cancel.ThrowIfCancellationRequested();
                    AddPoints(shape, path, tree);
                    if (!keep) shape.Dispose();
                }
                return;
            }
            var notes = features.Select(f => new FeatureNotes { Path = f.Path }).ToArray();
            // The results are kept in the order of the features and only then put in the tree, because a tree can't be filled from several threads
            var goo = new List<IGH_GeometricGoo>[features.Count];
            Parallel.For(0, features.Count, new ParallelOptions { MaxDegreeOfParallelism = Threads, CancellationToken = cancel }, i =>
            {
                goo[i] = Convert(features[i].Shape, notes[i]);
                if (!keep) features[i].Shape.Dispose();
            });
            // A feature whose shape couldn't be built still gets its branch, so the branches line up with the values
            for (int i = 0; i < goo.Length; i++) tree.EnsurePath(features[i].Path).AddRange(goo[i]);
            foreach (var note in notes.Where(n => n.Any))
            {
                string layer = note.Path.CullElement().ToString();
                if (!_notes.TryGetValue(layer, out var list)) _notes.Add(layer, list = new List<FeatureNotes>());
                list.Add(note);
            }
        }

        /// <summary>
        /// How many threads convert at the same time.  One processor is left for the rest of the computer.  More than four don't make it faster:
        /// they wait for each other, probably because all of them keep asking for memory.  At least 1, because .NET doesn't accept 0.
        /// </summary>
        private static int Threads => Math.Max(1, Math.Min(4, Environment.ProcessorCount - 1));

        /// <summary>
        /// The shape of one feature, for every output type except Points Only.  Arcs must already be short straight lines (GetLinearGeometry).
        /// Several threads can use this at once, each with its own geometry.
        /// </summary>
        private List<IGH_GeometricGoo> Convert(Geometry shape, FeatureNotes notes)
        {
            var goo = new List<IGH_GeometricGoo>();
            if (shape.IsEmpty()) return goo;
            // GDAL has up to four versions of each type: with and without heights and measures.  Flattened, they are the same
            switch (Ogr.GT_Flatten(shape.GetGeometryType()))
            {
                case wkbGeometryType.wkbGeometryCollection:
                    for (int i = 0; i < shape.GetGeometryCount(); i++) goo.AddRange(Convert(shape.GetGeometryRef(i), notes));
                    break;

                case wkbGeometryType.wkbPolygon:
                case wkbGeometryType.wkbTriangle:
                    AddPolygons(new[] { shape }, false, goo, notes);
                    break;

                case wkbGeometryType.wkbMultiPolygon:
                case wkbGeometryType.wkbPolyhedralSurface:
                case wkbGeometryType.wkbTIN:
                    AddPolygons(Enumerable.Range(0, shape.GetGeometryCount()).Select(shape.GetGeometryRef).ToArray(), true, goo, notes);
                    break;

                default:   // points and lines
                    goo.AddRange(Heron.Convert.GetGoo(shape, _toModel));
                    break;
            }
            return goo;
        }

        /// <param name="several">True if they are the parts of a multipolygon.</param>
        private void AddPolygons(Geometry[] shapes, bool several, List<IGH_GeometricGoo> goo, FeatureNotes notes)
        {
            int before = goo.Count;
            BuildPolygons(shapes, several, goo, notes);
            if (_workScale == 1) return;
            var back = Transform.Scale(Point3d.Origin, 1 / _workScale);
            for (int i = before; i < goo.Count; i++) goo[i] = goo[i].Transform(back);
        }

        private void BuildPolygons(Geometry[] shapes, bool several, List<IGH_GeometricGoo> goo, FeatureNotes notes)
        {
            var meshes = new List<Mesh>();
            foreach (var shape in shapes)
            {
                if (shape.IsEmpty()) continue;
                var polygon = new Polygon(shape, _toWork, _tolerance);
                if (polygon.Rings.Count == 0) { notes.LeftOut++; continue; }   // fewer than three different corners

                if (_output == VectorOutput.Outlines)
                {
                    goo.AddRange(polygon.Outlines().Select(line => new GH_Curve(line)));
                    continue;
                }

                if (_output == VectorOutput.Surfaces)
                {
                    var breps = polygon.IsPlanar ? polygon.ToBreps() : null;
                    if (breps != null) { goo.AddRange(breps.Select(b => new GH_Brep(b))); continue; }
                }

                var mesh = MeshOf(shape, polygon, notes);
                if (mesh == null) notes.LeftOut++;
                else if (_output == VectorOutput.Surfaces)
                {
                    if (polygon.IsPlanar) notes.StayedMesh++; else notes.NotFlat++;
                    goo.Add(new GH_Mesh(mesh));
                }
                else meshes.Add(mesh);
            }
            if (meshes.Count == 0) return;
            if (!several) { goo.Add(new GH_Mesh(meshes[0])); return; }

            // The meshes of a multipolygon are joined and split where they don't touch, the way Heron has always done it.  Joining can lose digits
            // far away from 0,0,0.  If that changes the area, the separate meshes are used
            var joined = Heron.Convert.JoinPolygonMeshes(meshes).SplitDisjointPieces();
            double area = meshes.Sum(m => Area(m, null));
            goo.AddRange((joined != null && Near(joined.Sum(m => Area(m, null)), area) ? joined : meshes.ToArray()).Select(m => new GH_Mesh(m)));
        }

        /// <summary>The mesh Heron has always made for a polygon if its area is right, or else a new one.  Null if neither works.</summary>
        private Mesh MeshOf(Geometry shape, Polygon polygon, FeatureNotes notes)
        {
            Mesh usual = null;
            try { usual = Heron.Convert.OgrPolygonToMesh(shape, _toWork, _tolerance); }
            catch (Exception) { }   // Rhino can't make a closed line of some broken outlines.  The new mesh below then replaces it
            if (usual != null && usual.Faces.Count == 0) usual = null;

            // Polygons without an area (or thinner than the tolerance) have nothing to compare with
            if (polygon.Pieces.Count == 0) return usual;
            // The area alone isn't enough for an outline that crosses itself: for a figure 8, Rhino can give one large triangle with the area of the two
            // small ones.  Such a mesh misses a corner
            if (usual != null && Near(Area(usual, polygon.Normal), polygon.Area) && (!polygon.IsRepaired || HasAllCorners(usual, polygon))) return usual;
            var better = polygon.ToMesh();
            if (better == null) return usual;
            if (_output == VectorOutput.Meshes) notes.Rebuilt++;   // for Surfaces there is already another note
            // The usual mesh faces down if the outline is clockwise, as in shapefiles.  The new one does the same, so all meshes of a file face one way
            if (usual != null && FacesDown(usual, polygon.Normal)) better.Flip(true, true, true);
            return better;
        }

        /// <summary>True if two areas are the same, to one part in a million.</summary>
        private static bool Near(double area, double other) => Math.Abs(area - other) <= other * 1e-6 + 1e-9;

        private static bool FacesDown(Mesh mesh, Vector3d up)
        {
            mesh.FaceNormals.ComputeFaceNormals();
            return mesh.FaceNormals.Sum(n => n * up) < 0;
        }

        private bool HasAllCorners(Mesh mesh, Polygon polygon) => polygon.Rings.All(ring => ring.All(p =>
            Enumerable.Range(0, mesh.Vertices.Count).Any(i => mesh.Vertices.Point3dAt(i).DistanceTo(p) <= _tolerance)));

        /// <summary>
        /// The area of a mesh, or with a direction, the area seen from there.  Only seen from a direction can the mesh of a polygon that isn't flat
        /// be checked: its real area depends on how it was cut into triangles, but the area it covers doesn't.
        /// </summary>
        private static double Area(Mesh mesh, Vector3d? from)
        {
            double Triangle(Point3d a, Point3d b, Point3d c)
            {
                var cross = Vector3d.CrossProduct(b - a, c - a);   // its length is twice the area
                return (from == null ? cross.Length : Math.Abs(cross * from.Value)) / 2;
            }
            double sum = 0;
            foreach (var f in mesh.Faces)
            {
                Point3d a = mesh.Vertices.Point3dAt(f.A), c = mesh.Vertices.Point3dAt(f.C);
                sum += Triangle(a, mesh.Vertices.Point3dAt(f.B), c);
                if (f.IsQuad) sum += Triangle(a, c, mesh.Vertices.Point3dAt(f.D));
            }
            return sum;
        }

        /// <summary>
        /// Adds the corner points of a feature, for Points Only.  The points of a simple line are on the feature's own branch, those of its parts on
        /// sub-branches {...;feature;part}, and those of a multipolygon on {...;feature;polygon;ring}.
        /// </summary>
        public void AddPoints(Geometry shape, GH_Path path, GH_Structure<IGH_GeometricGoo> tree)
        {
            // A shape either has parts, or points of its own.  The parts can have parts again, so this method calls itself for each
            int parts = shape.GetGeometryCount();
            for (int i = 0; i < parts; i++) AddPoints(shape.GetGeometryRef(i), path.AppendElement(i), tree);
            if (parts > 0 || shape.IsEmpty()) return;
            int count = shape.GetPointCount();
            var points = new List<IGH_GeometricGoo>(count);
            for (int i = 0; i < count; i++)
            {
                var p = new Point3d(shape.GetX(i), shape.GetY(i), shape.GetZ(i));
                p.Transform(_toModel);
                points.Add(new GH_Point(p));
            }
            tree.AppendRange(points, path);
        }

        /// <summary>Shows on the component if polygons were left out, and on which branches.  Call it once, when all features are converted.</summary>
        /// <param name="shapes">Everything that converted features for this component.  Import Vector Lite can have several.</param>
        public static void AddWarnings(GH_Component component, params VectorShapes[] shapes)
        {
            const int Shown = 5;
            var all = Sorted(shapes.SelectMany(s => s._notes.Values).SelectMany(n => n), n => n.LeftOut);
            if (all.Count == 0) return;
            string branches = string.Join(", ", all.Take(Shown).Select(n => n.Path.ToString()));
            if (all.Count > Shown) branches += " and " + (all.Count - Shown).ToString("N0") + " more, listed in Info";
            component.AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, LeftOutText(all.Sum(n => n.LeftOut)) + "  " + (all.Count == 1 ? "Branch: " : "Branches: ") + branches);
        }

        /// <summary>
        /// Lines for the Info output: which polygons of one layer didn't become what was asked for.  After each sentence come the branches of their features,
        /// one on each line, so that they are easy to find in Feature Geometry and in the values.
        /// </summary>
        /// <param name="layer">The path of its features, without their own number.</param>
        /// <param name="start">Goes before each sentence, such as "Layer #0: ".</param>
        public IEnumerable<string> Notes(GH_Path layer, string start = "")
        {
            if (!_notes.TryGetValue(layer.ToString(), out var notes)) return Enumerable.Empty<string>();
            return Lines(notes, start, n => n.NotFlat, n => Polygons(n, "isn't flat, so it stays a mesh.", "aren't flat, so they stay meshes.") +
                    "  A surface needs all corners in one plane, within a tolerance of " + (_tolerance / _workScale).ToString("0.###############", System.Globalization.CultureInfo.InvariantCulture) + ".")
                .Concat(Lines(notes, start, n => n.StayedMesh, n => Polygons(n, "couldn't be made into a surface, so it stays a mesh.", "couldn't be made into surfaces, so they stay meshes.")))
                .Concat(Lines(notes, start, n => n.Rebuilt, n => Polygons(n, "was", "were") + " built in another way, because the usual mesh failed or had the wrong area.  A common reason is an outline that crosses itself."))
                .Concat(Lines(notes, start, n => n.LeftOut, LeftOutText));
        }

        /// <summary>One kind of note: the sentence, and then at most 100 branches.</summary>
        private static IEnumerable<string> Lines(List<FeatureNotes> notes, string start, Func<FeatureNotes, int> count, Func<int, string> sentence)
        {
            const int Listed = 100;
            var all = Sorted(notes, count);
            if (all.Count == 0) yield break;
            yield return start + sentence(all.Sum(count));
            // A multipolygon is one feature, so several of its polygons can be on the same branch
            foreach (var note in all.Take(Listed)) yield return "   " + note.Path + (count(note) > 1 ? " (" + count(note) + " polygons)" : "");
            if (all.Count > Listed) yield return "   and " + (all.Count - Listed).ToString("N0") + " more branches";
        }

        /// <summary>The features with this kind of note, in the order of the tree, so that the list is the same in every run.</summary>
        private static List<FeatureNotes> Sorted(IEnumerable<FeatureNotes> notes, Func<FeatureNotes, int> count) => notes.Where(n => count(n) > 0).OrderBy(n => n.Path).ToList();

        private static string LeftOutText(int n) => Polygons(n, "was", "were") + " left out, because there is nothing to build: no area, or fewer than three different corners.";

        private static string Polygons(int n, string one, string more) => n.ToString("N0") + (n == 1 ? " polygon " + one : " polygons " + more);

        // ---------- One polygon ----------

        /// <summary>A polygon in the Rhino model, and the same polygon turned until it is horizontal, which PolygonRegion can work with.</summary>
        private sealed class Polygon
        {
            /// <summary>The outline and then the holes, without the first corner repeated at the end.  Empty if there is no outline.</summary>
            public readonly List<List<Point3d>> Rings = new List<List<Point3d>>();
            /// <summary>True if all corners are in one plane, within the tolerance.</summary>
            public readonly bool IsPlanar = true;
            /// <summary>The direction the polygon faces: up, unless it is vertical.</summary>
            public readonly Vector3d Normal = Vector3d.ZAxis;

            private readonly double _tolerance;
            private readonly List<List<Point3d>> _flat;   // the rings, turned to horizontal
            private readonly Transform _back = Transform.Identity;
            private List<PolygonPiece> _pieces;

            public Polygon(Geometry shape, Transform toModel, double tolerance)
            {
                _tolerance = tolerance;
                _flat = Rings;
                for (int i = 0; i < shape.GetGeometryCount(); i++)
                {
                    var ring = Read(shape.GetGeometryRef(i), toModel);
                    if (ring.Count >= 3) Rings.Add(ring);
                    else if (i == 0) return;   // no outline, so the holes mean nothing
                }
                if (Rings.Count == 0) return;

                var corners = Rings.SelectMany(r => r).ToList();
                if (corners.Max(p => p.Z) - corners.Min(p => p.Z) <= tolerance) return;   // already horizontal, like nearly all map data

                // Finds the plane with the smallest distances to all corners (least squares).  That is done close to 0,0,0, where no digits are lost
                var origin = corners[0];
                if (Plane.FitPlaneToPoints(corners.Select(p => (Point3d)(p - origin)), out Plane plane) == PlaneFitResult.Failure) { IsPlanar = false; return; }
                plane.Origin += (Vector3d)origin;
                IsPlanar = corners.All(p => Math.Abs(plane.DistanceTo(p)) <= tolerance);
                // The plane can face either way.  It is made to face up.  A wall has no up, so it faces the side its outline is counterclockwise from
                bool vertical = Math.Abs(plane.Normal.Z) < 1e-6;
                if (vertical ? FlatOutline.SignedArea(Turned(Rings[0], Transform.PlaneToPlane(plane, Plane.WorldXY))) < 0 : plane.Normal.Z < 0) plane.Flip();
                Normal = plane.Normal;
                var turn = Transform.PlaneToPlane(plane, Plane.WorldXY);
                _back = Transform.PlaneToPlane(Plane.WorldXY, plane);
                _flat = Rings.Select(r => Turned(r, turn)).ToList();
            }

            /// <summary>The corners of a ring in the model.  The same corner twice in a row is kept once, because Rhino can't use lines without a length.</summary>
            private static List<Point3d> Read(Geometry ring, Transform toModel)
            {
                int count = ring.GetPointCount();
                var points = new List<Point3d>(count);
                for (int i = 0; i < count; i++)
                {
                    var p = new Point3d(ring.GetX(i), ring.GetY(i), ring.GetZ(i));
                    p.Transform(toModel);
                    if (points.Count == 0 || p.DistanceTo(points[points.Count - 1]) > Rhino.RhinoMath.ZeroTolerance) points.Add(p);
                }
                while (points.Count > 1 && points[0].DistanceTo(points[points.Count - 1]) <= Rhino.RhinoMath.ZeroTolerance) points.RemoveAt(points.Count - 1);
                return points;
            }

            private static List<Point3d> Turned(List<Point3d> ring, Transform turn) => ring.Select(p => { p.Transform(turn); return p; }).ToList();

            /// <summary>The flat regions of this polygon.  Usually one, but an outline like a figure 8 is repaired and gives two.  None if it has no area.</summary>
            public List<PolygonPiece> Pieces
            {
                get
                {
                    if (_pieces != null) return _pieces;
                    // The file says which ring is the outline: the first one
                    try { return _pieces = PolygonRegion.Make(_flat.Select((r, i) => new PolygonRing { Points = r, Role = i == 0 ? "outer" : "inner" }).ToList(), _tolerance); }
                    catch (ApplicationException) { return _pieces = new List<PolygonPiece>(); }   // GDAL couldn't repair it
                }
            }

            public double Area => Pieces.Sum(p => p.Area);

            /// <summary>True if the region isn't simply the rings as they are in the file.  A figure 8 becomes two pieces, for example.</summary>
            public bool IsRepaired => Pieces.Count != 1 || Pieces[0].Outline.Count != Rings[0].Count || Pieces[0].Holes.Count != Rings.Count - 1;

            /// <summary>One surface for each piece, or null if not all could be made.</summary>
            public List<Brep> ToBreps()
            {
                var breps = new List<Brep>();
                foreach (var piece in Pieces)
                {
                    var brep = PolygonRegion.ToBrepFast(piece, _tolerance) ?? PolygonRegion.ToBrep(piece, _tolerance);
                    if (brep == null) return null;
                    if (!_back.IsIdentity) brep.Transform(_back);
                    breps.Add(brep);
                }
                return breps.Count > 0 ? breps : null;
            }

            /// <summary>One mesh for all pieces together, or null if they couldn't be made.</summary>
            public Mesh ToMesh()
            {
                Mesh all = null;
                foreach (var piece in Pieces)
                {
                    var mesh = PolygonRegion.ToMesh(piece);
                    if (mesh == null) return null;
                    if (all == null) all = mesh; else all.Append(mesh);
                }
                if (all == null) return null;
                if (!IsPlanar)
                    // The flat mesh gets its own heights back, corner by corner
                    for (int i = 0; i < all.Vertices.Count; i++) all.Vertices.SetVertex(i, RealPlace(all.Vertices.Point3dAt(i)));
                else if (!_back.IsIdentity) all.Transform(_back);
                // Corners that are less than a hair apart were joined, which can leave a triangle without an area
                all.Faces.CullDegenerateFaces();
                // The same finish as the usual mesh.  An ngon is one large face, so that the triangles don't show
                all.Ngons.AddPlanarNgons(_tolerance);
                all.FaceNormals.ComputeFaceNormals();
                all.Normals.ComputeNormals();
                all.Compact();
                if (!all.IsValid) all.Ngons.Clear();   // the triangles are right, but Rhino couldn't join all of them into one face
                return all;
            }

            /// <summary>Where a corner of the flat mesh is in the model: on the side of the polygon that is closest to it when flat.</summary>
            private Point3d RealPlace(Point3d p)
            {
                double best = double.MaxValue;
                var place = p;
                for (int r = 0; r < _flat.Count; r++)
                    for (int i = 0; i < _flat[r].Count; i++)
                    {
                        int next = (i + 1) % _flat[r].Count;
                        Point3d a = _flat[r][i], b = _flat[r][next];
                        double distance = FlatOutline.Distance(p, a, b);
                        if (distance >= best) continue;
                        best = distance;
                        // How far along the side it is, from 0 to 1.  A corner gives 0 or 1, a point where the outline crosses itself something between
                        double x = b.X - a.X, y = b.Y - a.Y, length = x * x + y * y;
                        double t = length > 0 ? Math.Max(0, Math.Min(1, ((p.X - a.X) * x + (p.Y - a.Y) * y) / length)) : 0;
                        place = Rings[r][i] + t * (Rings[r][next] - Rings[r][i]);
                    }
                return place;
            }

            /// <summary>The edges with their real heights.  Seen from above, the outline is counterclockwise and the holes are clockwise.</summary>
            public IEnumerable<PolylineCurve> Outlines()
            {
                for (int i = 0; i < Rings.Count; i++)
                {
                    var line = new Polyline(Rings[i]);
                    line.Add(line[0]);
                    if (FlatOutline.SignedArea(_flat[i]) < 0 == (i == 0)) line.Reverse();
                    yield return line.ToPolylineCurve();
                }
            }
        }
    }
}
