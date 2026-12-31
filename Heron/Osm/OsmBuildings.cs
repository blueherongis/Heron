// Makes buildings and building parts: their heights, their walls and the roof shapes Heron knows.
//
// The rules for heights and roofs are the ones Import OSM already had, moved here so that both components share them.  Two things did
// change.  Numbers are read by OsmText, so 12.5m and 41'6" work and a height that can't be read no longer stops the import.  And units
// come in through OsmSettings, so roofs no longer get the units of another Rhino file.
// See https://wiki.openstreetmap.org/wiki/Simple_3D_Buildings for what the tags mean.

using System;
using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Geometry;

namespace Heron.Osm
{
    internal sealed class OsmBuildings
    {
        private const double MetersPerFloor = 3, DefaultHeight = 6;

        private readonly OsmSettings _settings;
        private readonly OsmNotes _notes;

        public OsmBuildings(OsmSettings settings, OsmNotes notes) { _settings = settings; _notes = notes; }

        // ---------- Heights, in the units of the model ----------

        /// <summary>The height of a length tag such as height or min_height.  0 if the feature doesn't have it or it can't be read.</summary>
        private double Length(OsmFeature f, string key)
        {
            string text = f.Tag(key);
            if (text == null) return 0;
            if (OsmText.Length(text, out double meters)) return meters * _settings.MetersToModel;
            _notes.Add("with a tag that can't be read, which was left out", f, key + "=" + text);
            return 0;
        }

        /// <summary>The height of a number of floors, such as building:levels.  0 if the feature doesn't have it or it can't be read.</summary>
        private double Floors(OsmFeature f, string key)
        {
            string text = f.Tag(key);
            if (text == null) return 0;
            if (OsmText.Number(text.Trim(), out double floors)) return Math.Max(0, floors) * MetersPerFloor * _settings.MetersToModel;
            _notes.Add("with a tag that can't be read, which was left out", f, key + "=" + text);
            return 0;
        }

        /// <summary>The height of the top: the height tag or the floors, whichever is more, and at least 6 m.</summary>
        private double Top(OsmFeature f) => Math.Max(DefaultHeight * _settings.MetersToModel, Math.Max(Length(f, "height"), Floors(f, "building:levels")));

        /// <summary>The height of the underside, for parts that start above the ground.</summary>
        private double Base(OsmFeature f) => f.Tag("building:min_level") != null ? Floors(f, "building:min_level") : Length(f, "min_height");

        // ---------- Walls ----------

        /// <summary>
        /// Makes solids that go straight up, one for each piece of the footprint.  Gives nothing for a building that would have no height.
        /// </summary>
        public List<IGH_GeometricGoo> Solids(OsmFeature f, List<OsmPiece> pieces)
        {
            double from = Base(f), to = Top(f);
            var solids = new List<IGH_GeometricGoo>();
            // Today's rule for a part that starts above its own top is to go down from there.  Step 3 of the overhaul replaces it
            if (from > to) (from, to) = (to, from);
            if (to - from <= _settings.Tolerance) { _notes.Add("not built as a building because it has no height", f); return solids; }
            foreach (var piece in pieces)
            {
                var solid = _settings.AsMesh ? Wrap(MeshSolid(piece, from, to)) : Wrap(BrepSolid(piece, from, to));
                if (solid != null) solids.Add(solid); else _notes.Add("not built as a building because Rhino could not make the solid", f);
            }
            return solids;
        }

        /// <summary>A closed mesh: the flat mesh of the footprint as the bottom and the top, and a wall along every open edge.</summary>
        private static Mesh MeshSolid(OsmPiece piece, double from, double to)
        {
            var flat = OsmRegion.ToMesh(piece);
            if (flat == null) return null;
            int n = flat.Vertices.Count;
            var mesh = new Mesh();
            mesh.Vertices.UseDoublePrecisionVertices = true;
            Point3d At(int i, double z) { var p = flat.Vertices.Point3dAt(i); return new Point3d(p.X, p.Y, p.Z + z); }
            for (int i = 0; i < n; i++) mesh.Vertices.Add(At(i, from));
            for (int i = 0; i < n; i++) mesh.Vertices.Add(At(i, to));

            // The sides of all triangles, with their direction.  A side used by two triangles runs one way in one and the other way in
            // the other.  A side that only runs one way is on the edge, and that is where the walls go
            var sides = new HashSet<(int, int)>();
            foreach (var f in flat.Faces)
            {
                int[] c = f.IsQuad ? new[] { f.A, f.B, f.C, f.D } : new[] { f.A, f.B, f.C };
                for (int k = 0; k < c.Length; k++) sides.Add((c[k], c[(k + 1) % c.Length]));
                if (f.IsQuad) { mesh.Faces.AddFace(f.D, f.C, f.B, f.A); mesh.Faces.AddFace(f.A + n, f.B + n, f.C + n, f.D + n); }
                else { mesh.Faces.AddFace(f.C, f.B, f.A); mesh.Faces.AddFace(f.A + n, f.B + n, f.C + n); }
            }
            foreach (var (a, b) in sides)
            {
                if (sides.Contains((b, a))) continue;
                // Walls get corners of their own, so that Rhino shades the edges of the building sharp
                int first = mesh.Vertices.Count;
                mesh.Vertices.Add(At(a, from)); mesh.Vertices.Add(At(b, from)); mesh.Vertices.Add(At(b, to)); mesh.Vertices.Add(At(a, to));
                mesh.Faces.AddFace(first, first + 1, first + 2, first + 3);
            }
            mesh.Normals.ComputeNormals();
            return mesh.IsClosed ? mesh : null;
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
        public IGH_GeometricGoo WithRoof(OsmFeature f, OsmPiece footprint)
        {
            if (f.Tag("roof:shape") == null || footprint.Holes.Count > 0) return null;
            GeometryBase solid = null;
            try { solid = Roof(f, Curve(footprint.Outline, Base(f))); }
            catch (Exception) { /* told below, and the flat top stays */ }
            if (solid is Brep brep && _settings.AsMesh) solid = MeshOf(brep);
            if (solid == null && IsBuilt(f.Tag("roof:shape"))) _notes.Add("with a roof that could not be built, so it is flat", f, f.Tag("roof:shape"));
            return Wrap(solid);
        }

        private static bool IsBuilt(string shape) => shape == "pyramidal" || shape == "dome" || shape == "skillion" || shape == "gabled";

        /// <summary>A mesh of a Brep with flat faces or a dome, in one piece.</summary>
        private static Mesh MeshOf(Brep brep)
        {
            // Meshed close to 0,0,0 because of the size of map coordinates (see OsmRegion)
            var origin = (Vector3d)brep.GetBoundingBox(false).Min;
            var local = brep.DuplicateBrep(); local.Translate(-origin);
            var parts = Mesh.CreateFromBrep(local, new MeshingParameters { JaggedSeams = false, SimplePlanes = true, RefineAngle = 0.2 });
            if (parts == null || parts.Length == 0) return null;
            var mesh = new Mesh();
            foreach (var part in parts) mesh.Append(part);
            mesh.Vertices.CombineIdentical(false, false);
            if (mesh.IsClosed && mesh.SolidOrientation() < 0) mesh.Flip(true, true, true);
            mesh.Vertices.UseDoublePrecisionVertices = true;
            mesh.Translate(origin);
            mesh.Normals.ComputeNormals();
            return mesh;
        }

        /// <summary>
        /// Builds a part with a roof, with the rules Import OSM already had.  They are replaced in step 4 of the overhaul.  The outline is
        /// already at the height of the underside.
        /// </summary>
        private Brep Roof(OsmFeature f, PolylineCurve outline)
        {
            double tolerance = _settings.Tolerance;
            double height = Length(f, "height"), floors = Floors(f, "building:levels"), minHeight = Length(f, "min_height");
            double roofHeight = Length(f, "roof:height"), roofFloors = Floors(f, "roof:levels");

            double facadeHeight = height - roofHeight;
            ///Keep some wall when the roof is as tall as the building, as for the Transamerica Pyramid
            if (facadeHeight <= 0) facadeHeight = 2 * tolerance;
            ///Use the floors if they add up to more
            if (roofFloors + floors > height) height = roofFloors + floors;
            if (facadeHeight < floors) facadeHeight = floors;

            string orientation = f.Tag("roof:orientation"), directionText = f.Tag("roof:direction");
            double direction = 0;
            if (directionText != null && !OsmText.Direction(directionText, out direction))
                _notes.Add("with a tag that can't be read, which was left out", f, "roof:direction=" + directionText);
            Vector3d directionVector = Vector3d.YAxis;
            directionVector.Rotate(RhinoMath.ToRadians(-direction), Vector3d.ZAxis);

            Line[] edges = outline.ToPolyline().GetSegments();
            Point3d center = AreaMassProperties.Compute(outline).Centroid;

            switch (f.Tag("roof:shape"))
            {
                case "pyramidal": return Pyramid(outline, center, Math.Max(height, roofHeight), facadeHeight, f.Tag("roof:height") != null || f.Tag("roof:levels") != null);
                case "dome": return Dome(outline, center, height, minHeight);
                case "skillion": return Skillion(edges, center, directionVector, height, facadeHeight);
                case "gabled": return Gable(outline, height, facadeHeight, orientation == "across");
                default: return null;
            }
        }

        private Brep Pyramid(PolylineCurve outline, Point3d top, double height, double facadeHeight, bool walls)
        {
            double tolerance = _settings.Tolerance;
            top.Z = height;
            outline.TryGetPolyline(out Polyline eaves);
            var faces = Brep.CreatePlanarBreps(outline, tolerance).ToList();
            if (walls)
            {
                var lines = eaves.GetSegments();
                var level = Transform.PlanarProjection(new Plane(new Point3d(0, 0, facadeHeight), Vector3d.ZAxis));
                eaves.Transform(level);
                ///Creating individual faces seems to work better/cleaner than lofting curves
                foreach (var line in lines)
                {
                    var upper = line; upper.Transform(level);
                    faces.Add(Brep.CreateFromCornerPoints(line.From, line.To, upper.To, upper.From, tolerance));
                }
            }
            foreach (var edge in eaves.GetSegments()) faces.Add(Brep.CreateFromCornerPoints(edge.From, top, edge.To, tolerance));
            var solids = Brep.CreateSolid(faces.Where(b => b != null), tolerance);
            return solids != null && solids.Length > 0 && solids[0].IsSolid ? solids[0] : null;
        }

        private Brep Dome(PolylineCurve outline, Point3d center, double height, double minHeight)
        {
            var start = outline.PointAtStart;
            double wall = height - minHeight - center.DistanceTo(start);
            var top = new Point3d(center.X, center.Y, height);
            var bottom = new Point3d(start.X, start.Y, start.Z + wall);
            Curve profile = new Arc(bottom, Vector3d.ZAxis, top).ToNurbsCurve();
            if (wall > 0) profile = Rhino.Geometry.Curve.JoinCurves(new[] { new Line(start, bottom).ToNurbsCurve(), profile })[0];
            return RevSurface.Create(profile, new Line(center, top)).ToBrep().CapPlanarHoles(_settings.Tolerance);
        }

        private Brep Skillion(Line[] edges, Point3d center, Vector3d direction, double height, double facadeHeight)
        {
            double tolerance = _settings.Tolerance;
            ///The low edge is the one that faces the roof's direction, the high edge the one that faces away from it
            Line front = new Line(), back = new Line();
            double frontAngle = RhinoMath.ToRadians(90), backAngle = RhinoMath.ToRadians(90);
            foreach (Line edge in edges)
            {
                double angle = Vector3d.VectorAngle(direction, edge.ClosestPoint(center, true) - center);
                if (angle < frontAngle) { front = edge; frontAngle = angle; }
                if (angle > backAngle) { back = edge; backAngle = angle; }
            }
            Point3d Up(Point3d p, double z) => new Point3d(p.X, p.Y, z);
            var low = new[] { back.From, back.To, front.From, front.To };
            var high = new[] { Up(back.From, height), Up(back.To, height), Up(front.From, facadeHeight), Up(front.To, facadeHeight) };

            var faces = new List<Brep>();
            for (int i = 0; i < 4; i++) faces.Add(Brep.CreateFromCornerPoints(low[i], low[(i + 1) % 4], high[(i + 1) % 4], high[i], tolerance));
            faces.Add(Brep.CreateFromCornerPoints(low[0], low[1], low[2], low[3], tolerance));
            faces.Add(Brep.CreateFromCornerPoints(high[0], high[1], high[2], high[3], tolerance));
            var solids = Brep.CreateSolid(faces.Where(b => b != null), tolerance);
            return solids != null && solids.Length > 0 ? solids[0] : null;
        }

        private Brep Gable(PolylineCurve outline, double height, double facadeHeight, bool across)
        {
            double tolerance = _settings.Tolerance;
            ///Leave out corners that hardly turn.  The angle is based on the Notre-Dame de Paris case
            Polyline corners = outline.ToPolyline();
            corners.MergeColinearSegments(_settings.AngleTolerance * 5, true);
            Line[] e = corners.GetSegments();
            if (e.Length != 4 || e[0].Length == e[1].Length) return null;

            Line At(Line line, double z) { line.FromZ = z; line.ToZ = z; return line; }
            Line Turned(Line line) { line.Flip(); return line; }
            Line ridge, eaveOne, eaveTwo;
            Polyline top;
            ///The ridge runs along the longer sides, or across them if the tags say so
            if (e[0].Length > e[1].Length != across)
            {
                ridge = At(new Line(e[3].PointAt(0.5), e[1].PointAt(0.5)), height);
                eaveOne = At(e[0], facadeHeight); eaveTwo = At(Turned(e[2]), facadeHeight);
                top = new Polyline { eaveOne.From, eaveOne.To, ridge.To, eaveTwo.To, eaveTwo.From, ridge.From, eaveOne.From };
            }
            else
            {
                ridge = At(new Line(e[0].PointAt(0.5), e[2].PointAt(0.5)), height);
                eaveOne = At(e[1], facadeHeight); eaveTwo = At(Turned(e[3]), facadeHeight);
                top = new Polyline { eaveTwo.From, ridge.From, eaveOne.From, eaveOne.To, ridge.To, eaveTwo.To, eaveTwo.From };
            }
            Brep roof = Brep.CreateFromLoft(new[] { eaveOne.ToNurbsCurve(), ridge.ToNurbsCurve(), eaveTwo.ToNurbsCurve() }, Point3d.Unset, Point3d.Unset, LoftType.Straight, false)[0];
            roof.Faces.SplitKinkyFaces();
            Brep walls = Brep.CreateFromLoft(new Curve[] { corners.ToPolylineCurve(), top.ToPolylineCurve() }, Point3d.Unset, Point3d.Unset, LoftType.Straight, false)[0];
            walls.Faces.SplitKinkyFaces();
            walls.MergeCoplanarFaces(tolerance);
            Brep floor = Brep.CreateFromCornerPoints(e[0].From, e[0].To, e[2].From, e[2].To, tolerance);
            var joined = Brep.JoinBreps(new[] { roof, walls, floor }, tolerance);
            return joined != null && joined.Length > 0 && joined[0].IsValid ? joined[0] : null;
        }
    }
}
