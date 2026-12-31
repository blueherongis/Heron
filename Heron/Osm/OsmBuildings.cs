// Makes buildings and building parts: their heights, their walls and the roof shapes Heron knows.
//
// How high a building or part goes, in this order:
// 1. the height tag
// 2. the number of floors, roof floors included, times 3 m
// 3. 6 m if there is nothing to go by
// A low building stays low.  The underside is min_height, or else the floors below it (building:min_level).  Heights are measured from the ground,
// so a part with min_height=20 and height=30 is 10 m tall.  Something tagged location=underground always stays flat.
//
// The roof shapes are still the ones Import OSM already had: pyramidal, dome, skillion and gabled, and only on parts.  Step 4 of the
// overhaul replaces them.  Here they always stay between the underside and the top.
// See https://wiki.openstreetmap.org/wiki/Simple_3D_Buildings for what the tags mean.

using System;
using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Geometry;

namespace Heron.Osm
{
    /// <summary>Where a building or part starts and ends, in the units of the model and measured from the ground.</summary>
    internal struct OsmHeights
    {
        public double From, To;

        /// <summary>False if the tags say nothing about the height, so that it is 6 m.</summary>
        public bool IsTagged;

        /// <summary>True for something underground, which stays flat.</summary>
        public bool IsUnderground;
    }

    internal sealed class OsmBuildings
    {
        private const double MetersPerFloor = 3, DefaultHeight = 6;

        private readonly OsmSettings _settings;
        private readonly OsmNotes _notes;

        public OsmBuildings(OsmSettings settings, OsmNotes notes) { _settings = settings; _notes = notes; }

        // ---------- Heights, in the units of the model ----------

        /// <summary>A length tag such as height or min_height.  Null if the feature doesn't have it or it can't be read.</summary>
        private double? Length(OsmFeature f, string key)
        {
            string text = f.Tag(key);
            if (text == null) return null;
            if (OsmText.Length(text, out double meters)) return meters * _settings.MetersToModel;
            _notes.Add("with a tag that can't be read, which was left out", f, key + "=" + text);
            return null;
        }

        /// <summary>The height of a number of floors, such as building:levels.  Null if the feature doesn't have it or it can't be read.</summary>
        private double? Floors(OsmFeature f, string key)
        {
            string text = f.Tag(key);
            if (text == null) return null;
            if (OsmText.Count(text, out double floors)) return floors * MetersPerFloor * _settings.MetersToModel;
            _notes.Add("with a tag that can't be read, which was left out", f, key + "=" + text);
            return null;
        }

        /// <summary>Works out where a building or part starts and ends.  The rules are at the top of this file.</summary>
        public OsmHeights Heights(OsmFeature f)
        {
            // An underground station would otherwise stand above the street, through the buildings on top of it.  It isn't built downward either, because
            // Multi Move to Topo sets the lowest point of a building on the terrain, which would lift the station out of the ground
            if (f.Tag("location") == "underground") return new OsmHeights { IsUnderground = true };

            double from = Length(f, "min_height") ?? Floors(f, "building:min_level") ?? 0;
            double? height = Length(f, "height");
            // Roof floors only count together with the floors below them.  Zero floors says nothing about the height
            double? floors = Floors(f, "building:levels");
            if (floors != null) floors += Floors(f, "roof:levels") ?? 0;
            if (floors <= 0) floors = null;

            double? to = height ?? floors;
            if (to == null) return new OsmHeights { From = from, To = from + DefaultHeight * _settings.MetersToModel };

            // A part that starts at 9 m can't end at 9 m or lower.  If the floors do end higher, they are used.  Otherwise the height or the floors
            // were most likely meant for the part alone, so they are counted from its underside
            if (from > 0 && to > 0 && to <= from + _settings.Tolerance)
            {
                _notes.Add("with a top that isn't above the underside, so the height was counted from the underside", f);
                to = floors > from + _settings.Tolerance ? floors : from + to;
            }
            return new OsmHeights { From = from, To = to.Value, IsTagged = true };
        }

        // ---------- Walls ----------

        /// <summary>
        /// Makes solids that go straight up, one for each piece of the footprint.  Gives nothing for a building without any height.
        /// </summary>
        public List<IGH_GeometricGoo> Solids(OsmFeature f, List<OsmPiece> pieces, OsmHeights heights)
        {
            double from = heights.From, to = heights.To;
            var solids = new List<IGH_GeometricGoo>();
            if (heights.IsUnderground) { _notes.Add("left flat because of being underground", f); return solids; }
            if (to - from <= _settings.Tolerance) { _notes.Add("not built because the height is 0", f); return solids; }
            foreach (var piece in pieces)
            {
                var solid = _settings.AsMesh ? Wrap(MeshSolid(piece, from, to)) : Wrap(BrepSolid(piece, from, to));
                if (solid != null) solids.Add(solid); else _notes.Add("not built as a building because Rhino could not make the solid", f);
            }
            return solids;
        }

        /// <summary>A closed mesh: the flat mesh of the footprint as the bottom and the top, and a wall along every open edge.</summary>
        private static Mesh MeshSolid(OsmPiece piece, double from, double to) => MeshSolid(piece, from, p => to, null);

        /// <summary>
        /// The same, for a top that isn't level.
        /// </summary>
        /// <param name="top">Gives the height of the top, or of the walls, for a corner.</param>
        /// <param name="peak">If given, there is no flat top.  Every edge at the top of the walls gets a triangle up to this point instead.</param>
        private static Mesh MeshSolid(OsmPiece piece, double from, Func<Point3d, double> top, Point3d? peak)
        {
            var flat = OsmRegion.ToMesh(piece);
            if (flat == null) return null;
            int n = flat.Vertices.Count;
            var mesh = new Mesh();
            mesh.Vertices.UseDoublePrecisionVertices = true;
            Point3d At(int i, double z) { var p = flat.Vertices.Point3dAt(i); return new Point3d(p.X, p.Y, p.Z + z); }
            var to = Enumerable.Range(0, n).Select(i => top(flat.Vertices.Point3dAt(i))).ToArray();
            for (int i = 0; i < n; i++) mesh.Vertices.Add(At(i, from));
            if (peak == null) for (int i = 0; i < n; i++) mesh.Vertices.Add(At(i, to[i]));

            // The sides of all triangles, with their direction.  A side used by two triangles runs one way in one and the other way in
            // the other.  A side that only runs one way is on the edge, and that is where the walls go
            var sides = new HashSet<(int, int)>();
            foreach (var f in flat.Faces)
            {
                int[] c = f.IsQuad ? new[] { f.A, f.B, f.C, f.D } : new[] { f.A, f.B, f.C };
                for (int k = 0; k < c.Length; k++) sides.Add((c[k], c[(k + 1) % c.Length]));
                if (f.IsQuad) mesh.Faces.AddFace(f.D, f.C, f.B, f.A); else mesh.Faces.AddFace(f.C, f.B, f.A);
                if (peak != null) continue;
                if (f.IsQuad) mesh.Faces.AddFace(f.A + n, f.B + n, f.C + n, f.D + n); else mesh.Faces.AddFace(f.A + n, f.B + n, f.C + n);
            }
            foreach (var (a, b) in sides)
            {
                if (sides.Contains((b, a))) continue;
                // Walls get corners of their own, so that Rhino shades the edges of the building sharp
                int first = mesh.Vertices.Count;
                foreach (var corner in Wall(At(a, from), At(b, from), At(b, to[b]), At(a, to[a]))) mesh.Vertices.Add(corner);
                if (mesh.Vertices.Count == first + 4) mesh.Faces.AddFace(first, first + 1, first + 2, first + 3);
                if (mesh.Vertices.Count == first + 3) mesh.Faces.AddFace(first, first + 1, first + 2);
                if (peak == null) continue;
                int slope = mesh.Vertices.Count;
                mesh.Vertices.Add(At(a, to[a])); mesh.Vertices.Add(At(b, to[b])); mesh.Vertices.Add(peak.Value);
                mesh.Faces.AddFace(slope, slope + 1, slope + 2);
            }
            mesh.Normals.ComputeNormals();
            return mesh.IsClosed ? mesh : null;
        }

        /// <summary>
        /// The corners of a wall.  Where the wall has no height at one end, as at the low side of a sloped roof, that is a triangle.  Without
        /// any height at all it is nothing.
        /// </summary>
        private static List<Point3d> Wall(Point3d a, Point3d b, Point3d overB, Point3d overA)
        {
            var corners = new List<Point3d>();
            if (overA.Z <= a.Z && overB.Z <= b.Z) return corners;
            corners.Add(a); corners.Add(b);
            if (overB.Z > b.Z) corners.Add(overB);
            if (overA.Z > a.Z) corners.Add(overA);
            return corners;
        }

        private GeometryBase BrepSolid(OsmPiece piece, double from, double to)
        {
            if (piece.Holes.Count == 0)
            {
                var outline = Curve(piece.Outline, from);
                var solid = Extrusion.Create(outline, to - from, true);
                // Rhino sometimes goes down instead of up, see https://discourse.mcneel.com/t/heron-plugin-building-height-problem/164757/10
                if (solid != null && solid.PathTangent.Z < 0) solid = Extrusion.Create(outline, from - to, true);
                return solid;
            }
            // The flat region always faces up (see OsmRegion), so the solid always goes up too
            var flat = OsmRegion.ToBrep(piece, _settings.Tolerance);
            if (flat == null) return null;
            flat.Translate(0, 0, from);
            return Brep.CreateFromOffsetFace(flat.Faces[0], to - from, _settings.Tolerance, false, true);
        }

        private static PolylineCurve Curve(List<Point3d> outline, double z)
        {
            var line = new Polyline(outline.Select(p => new Point3d(p.X, p.Y, p.Z + z)));
            line.Add(line[0]);
            return line.ToPolylineCurve();
        }

        private static IGH_GeometricGoo Wrap(GeometryBase shape) => shape == null ? null : Grasshopper.Kernel.GH_Convert.ToGeometricGoo(shape);

        // ---------- Roofs ----------

        /// <summary>
        /// A building part with its roof, or null if it has none that Heron can build.  The part then keeps its flat top.
        /// </summary>
        public IGH_GeometricGoo WithRoof(OsmFeature f, OsmPiece footprint, OsmHeights heights)
        {
            string shape = f.Tag("roof:shape");
            if (footprint.Holes.Count > 0 || !(shape == "pyramidal" || shape == "dome" || shape == "skillion" || shape == "gabled")) return null;
            double from = heights.From, to = heights.To;
            if (to - from <= _settings.Tolerance) return null;

            // The roof takes up the top of the part.  The walls end where it starts
            double? roof = Length(f, "roof:height") ?? Floors(f, "roof:levels");
            if (roof > to - from + _settings.Tolerance) _notes.Add("with a roof taller than the part itself, so the roof was made to fit", f, "roof:height=" + f.Tag("roof:height"));
            double eaves = Math.Max(from, to - (roof ?? 0));
            if (eaves - from <= _settings.Tolerance) eaves = from;
            // Without a height for them, these two have no slope
            if ((shape == "skillion" || shape == "gabled") && !(roof > _settings.Tolerance)) return null;

            // Built close to 0,0,0 because of the size of map coordinates (see OsmRegion)
            var origin = (Vector3d)footprint.Outline[0];
            var local = new OsmPiece { Outline = footprint.Outline.Select(p => p - origin).ToList() };
            GeometryBase solid = null;
            try
            {
                switch (shape)
                {
                    case "pyramidal": solid = Pyramid(local, from, roof == null ? from : eaves, to); break;
                    case "dome": solid = Dome(local, from, to); break;
                    case "skillion": solid = Skillion(local, from, eaves, to, DirectionOf(f)); break;
                    case "gabled": solid = FromFaces(Gable(local, from, eaves, to, f.Tag("roof:orientation") == "across")); break;
                }
            }
            catch (Exception) { /* told below, and the flat top stays */ }
            if (solid != null)
            {
                // Only a closed solid that starts and ends where it should is good enough
                var box = solid.GetBoundingBox(true);
                bool closed = solid is Mesh mesh ? mesh.IsClosed : solid is Brep brep && brep.IsSolid;
                if (!closed || Math.Abs(box.Min.Z - from) > 2 * _settings.Tolerance || Math.Abs(box.Max.Z - to) > 2 * _settings.Tolerance) solid = null;
            }
            if (solid == null) { _notes.Add("with a roof that could not be built, so it is flat", f, shape); return null; }
            solid.Translate(origin);
            return Wrap(solid);
        }

        /// <summary>The direction a roof slopes down to.  North if the tags don't say so.</summary>
        private Vector3d DirectionOf(OsmFeature f)
        {
            string text = f.Tag("roof:direction");
            double degrees = 0;
            if (text != null && !OsmText.Direction(text, out degrees)) _notes.Add("with a tag that can't be read, which was left out", f, "roof:direction=" + text);
            var direction = Vector3d.YAxis;
            direction.Rotate(RhinoMath.ToRadians(-degrees), Vector3d.ZAxis);
            return direction;
        }

        private GeometryBase Pyramid(OsmPiece piece, double from, double eaves, double to)
        {
            var peak = AreaMassProperties.Compute(Curve(piece.Outline, 0)).Centroid;
            peak.Z = to;
            if (_settings.AsMesh) return MeshSolid(piece, from, p => eaves, peak);
            var faces = new List<Brep> { OsmRegion.ToBrep(piece, _settings.Tolerance) };
            faces[0].Translate(0, 0, from);
            for (int i = 0; i < piece.Outline.Count; i++)
            {
                Point3d a = piece.Outline[i], b = piece.Outline[(i + 1) % piece.Outline.Count];
                if (eaves > from) faces.Add(Brep.CreateFromCornerPoints(Up(a, from), Up(b, from), Up(b, eaves), Up(a, eaves), _settings.Tolerance));
                faces.Add(Brep.CreateFromCornerPoints(Up(a, eaves), Up(b, eaves), peak, _settings.Tolerance));
            }
            return Join(faces);
        }

        /// <summary>A dome around the middle of the part, as wide as its first corner is far away.  If it isn't as tall as that, it is pressed flat.</summary>
        private GeometryBase Dome(OsmPiece piece, double from, double to)
        {
            var center = AreaMassProperties.Compute(Curve(piece.Outline, 0)).Centroid;
            double radius = center.DistanceTo(piece.Outline[0]), wall = Math.Max(0, to - from - radius), rise = to - from - wall;
            if (wall <= _settings.Tolerance) { wall = 0; rise = to - from; }
            if (_settings.AsMesh) return DomeMesh(center, piece.Outline[0] - center, from, from + wall, rise);

            Point3d start = Up(piece.Outline[0], from), spring = Up(start, from + wall), top = Up(center, from + wall + radius);
            Curve profile = new Arc(spring, Vector3d.ZAxis, top).ToNurbsCurve();
            profile.Transform(Transform.Scale(new Plane(spring, Vector3d.ZAxis), 1, 1, rise / radius));
            if (wall > 0) profile = Rhino.Geometry.Curve.JoinCurves(new[] { new Line(start, spring).ToNurbsCurve(), profile })[0];
            var brep = RevSurface.Create(profile, new Line(center, center + Vector3d.ZAxis)).ToBrep().CapPlanarHoles(_settings.Tolerance);
            if (brep != null && brep.SolidOrientation == BrepSolidOrientation.Inward) brep.Flip();
            return brep;
        }

        /// <summary>A dome made of rings of flat faces, on a round wall.</summary>
        /// <param name="arm">From the center to the edge.</param>
        /// <param name="spring">The height where the wall ends and the dome starts.</param>
        private static Mesh DomeMesh(Point3d center, Vector3d arm, double from, double spring, double rise)
        {
            const int around = 36, rings = 9;
            var mesh = new Mesh();
            mesh.Vertices.UseDoublePrecisionVertices = true;
            // Adds a ring of corners, and gives the number of its first one
            int Ring(double scale, double z)
            {
                int first = mesh.Vertices.Count;
                for (int i = 0; i < around; i++)
                {
                    var spoke = arm * scale;
                    spoke.Rotate(i * 2 * Math.PI / around, Vector3d.ZAxis);
                    mesh.Vertices.Add(Up(center + spoke, z));
                }
                return first;
            }
            void Connect(int below, int above) { for (int i = 0; i < around; i++) mesh.Faces.AddFace(below + i, below + (i + 1) % around, above + (i + 1) % around, above + i); }
            void Close(int ring, double z, bool up)
            {
                int middle = mesh.Vertices.Add(Up(center, z));
                for (int i = 0; i < around; i++) mesh.Faces.AddFace(middle, ring + (up ? i : (i + 1) % around), ring + (up ? (i + 1) % around : i));
            }
            // The bottom, the wall and the dome don't share corners, so that Rhino shades the edges between them sharp
            Close(Ring(1, from), from, false);
            if (spring > from) Connect(Ring(1, from), Ring(1, spring));
            int last = Ring(1, spring);
            for (int r = 1; r < rings; r++)
            {
                double angle = r * Math.PI / 2 / rings;
                int next = Ring(Math.Cos(angle), spring + rise * Math.Sin(angle));
                Connect(last, next);
                last = next;
            }
            Close(last, spring + rise, true);
            mesh.Normals.ComputeNormals();
            return mesh;
        }

        private static Point3d Up(Point3d p, double z) => new Point3d(p.X, p.Y, z);

        /// <summary>
        /// A part with one sloped top.  The low side is level along the edge that faces the direction of the roof the most, and from there the top goes up to
        /// the corner that is farthest away from that edge.
        /// </summary>
        private GeometryBase Skillion(OsmPiece piece, double from, double eaves, double to, Vector3d direction)
        {
            Point3d center = AreaMassProperties.Compute(Curve(piece.Outline, 0)).Centroid;
            Line front = new Line();
            double frontAngle = RhinoMath.ToRadians(90);
            foreach (Line edge in Curve(piece.Outline, 0).ToPolyline().GetSegments())
            {
                double angle = Vector3d.VectorAngle(direction, edge.ClosestPoint(center, true) - center);
                if (angle < frontAngle) { front = edge; frontAngle = angle; }
            }
            if (front.Length == 0) return null;

            // Outlines run counterclockwise, so the inside is to the left of the edge
            var uphill = Vector3d.CrossProduct(Vector3d.ZAxis, front.Direction);
            uphill.Unitize();
            double Far(Point3d p) => (p - front.From) * uphill;
            double near = piece.Outline.Min(Far), far = piece.Outline.Max(Far);
            double Top(Point3d p) => eaves + (to - eaves) * (Far(p) - near) / (far - near);
            var mesh = MeshSolid(piece, from, Top, null);
            if (_settings.AsMesh) return mesh;

            // The walls get very low near the level edge, too low to join separate faces there.  So the Brep starts from the mesh, which is always closed,
            // and its triangles are merged into one face for each flat side
            var brep = Brep.CreateFromMesh((Mesh)mesh, true);
            brep?.MergeCoplanarFaces(_settings.Tolerance, _settings.AngleTolerance);
            return brep;
        }

        /// <summary>The faces of a part with two sloped sides that meet in a ridge.  Only for outlines with four sides.</summary>
        private List<Point3d[]> Gable(OsmPiece piece, double from, double eaves, double to, bool across)
        {
            // Leave out corners that hardly turn.  The angle is based on the Notre-Dame de Paris case
            Polyline outline = Curve(piece.Outline, 0).ToPolyline();
            outline.MergeColinearSegments(_settings.AngleTolerance * 5, true);
            if (outline.Count != 5) return null;
            double one = outline[0].DistanceTo(outline[1]), two = outline[1].DistanceTo(outline[2]);
            if (one == two) return null;
            // The ridge runs along the longer sides, or across them if the tags say so.  c[0] to c[1] is the first side that it runs along
            int first = one > two != across ? 0 : 1;
            var c = Enumerable.Range(0, 4).Select(i => outline[(first + i) % 4]).ToArray();
            // With the ends of the ridge added there are six corners.  Those two are only at the top: at the bottom they are in the middle of a wall
            Point3d end = Up((c[1] + c[2]) / 2, to), start = Up((c[3] + c[0]) / 2, to);
            var faces = new List<Point3d[]> { new[] { Up(c[3], from), Up(c[2], from), Up(c[1], from), Up(c[0], from) } };
            if (eaves > from)
            {
                faces.Add(new[] { Up(c[0], from), Up(c[1], from), Up(c[1], eaves), Up(c[0], eaves) });
                faces.Add(new[] { Up(c[2], from), Up(c[3], from), Up(c[3], eaves), Up(c[2], eaves) });
                faces.Add(new[] { Up(c[1], from), Up(c[2], from), Up(c[2], eaves), Up(c[1], eaves) });
                faces.Add(new[] { Up(c[3], from), Up(c[0], from), Up(c[0], eaves), Up(c[3], eaves) });
            }
            faces.Add(new[] { Up(c[1], eaves), Up(c[2], eaves), end });
            faces.Add(new[] { Up(c[3], eaves), Up(c[0], eaves), start });
            faces.Add(new[] { Up(c[0], eaves), Up(c[1], eaves), end, start });
            faces.Add(new[] { Up(c[2], eaves), Up(c[3], eaves), start, end });
            return faces;
        }

        /// <summary>A flat or slightly bent face with three or four corners.</summary>
        private Brep FaceOf(IReadOnlyList<Point3d> c) =>
            c.Count == 3 ? Brep.CreateFromCornerPoints(c[0], c[1], c[2], _settings.Tolerance) : c.Count == 4 ? Brep.CreateFromCornerPoints(c[0], c[1], c[2], c[3], _settings.Tolerance) : null;

        /// <summary>A solid from faces with three or four corners that all face out.</summary>
        private GeometryBase FromFaces(List<Point3d[]> faces)
        {
            if (faces == null) return null;
            if (!_settings.AsMesh)
                return Join(faces.Select(FaceOf));
            var mesh = new Mesh();
            mesh.Vertices.UseDoublePrecisionVertices = true;
            foreach (var f in faces)
            {
                int first = mesh.Vertices.Count;
                foreach (var p in f) mesh.Vertices.Add(p);
                if (f.Length == 3) mesh.Faces.AddFace(first, first + 1, first + 2); else mesh.Faces.AddFace(first, first + 1, first + 2, first + 3);
            }
            mesh.Normals.ComputeNormals();
            return mesh;
        }

        private Brep Join(IEnumerable<Brep> faces)
        {
            // The list and KeepAlive hold on to the faces until Rhino is done with them.  Otherwise .NET can free them halfway, which crashes Rhino
            var list = faces.Where(b => b != null).ToList();
            var solids = Brep.CreateSolid(list, _settings.Tolerance);
            GC.KeepAlive(list);
            return solids != null && solids.Length == 1 ? solids[0] : null;
        }
    }
}
