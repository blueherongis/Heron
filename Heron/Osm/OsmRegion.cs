// Turns outlines into flat regions, with holes: a lake with islands, a park, the footprint of a building with a courtyard.
//
// 1. Rings joins lines end to end until they close.  The edge of a large lake is often drawn as several lines.
// 2. Make decides which rings are holes and which outline each hole belongs to.  The result is a list of pieces: each has one
//    outline and any number of holes.  Outlines that cross themselves, such as a figure 8, and holes that stick out are repaired
//    with GDAL's geometry functions, because Rhino gives wrong areas for those without saying so.
// 3. ToMesh and ToBrep make the Rhino geometry.  Both are built close to 0,0,0 and then moved in place, since Rhino is less exact far
//    away, and Import OSM Lite's coordinates can be millions of meters from 0,0,0.

using System;
using System.Collections.Generic;
using System.Linq;
using OSGeo.OGR;
using Rhino.Geometry;

namespace Heron.Osm
{
    /// <summary>One outline and its holes, all counterclockwise, without the first corner repeated at the end.</summary>
    internal sealed class OsmPiece
    {
        public List<Point3d> Outline;
        public List<List<Point3d>> Holes = new List<List<Point3d>>();
        /// <summary>True if GDAL found nothing wrong with the outline and its holes, so that nothing had to be repaired.</summary>
        public bool WasValid;
        public double Area => Math.Abs(OsmFlat.SignedArea(Outline)) - Holes.Sum(h => Math.Abs(OsmFlat.SignedArea(h)));
    }

    /// <summary>A closed outline and what its mapper called it: "outer", "inner" or nothing.</summary>
    internal sealed class OsmRing
    {
        public List<Point3d> Points;
        public string Role;
    }

    internal static class OsmRegion
    {
        // ---------- 1. Joining lines into rings ----------

        /// <summary>
        /// Joins lines, given as the numbers of their points, into closed rings.  Lines only join where they share a point, so nothing is
        /// guessed from distances.  Lines that don't end up in a closed ring are put in leftOver.
        /// </summary>
        public static List<List<int>> Rings(IEnumerable<List<int>> lines, List<List<int>> leftOver)
        {
            var rings = new List<List<int>>();
            var open = new List<List<int>>();
            foreach (var line in lines) if (line[0] == line[line.Count - 1]) rings.Add(line); else open.Add(line);

            // For each end point, the lines that end there
            var endsAt = new Dictionary<int, List<int>>();
            for (int i = 0; i < open.Count; i++)
                foreach (int end in new[] { open[i][0], open[i][open[i].Count - 1] })
                {
                    if (!endsAt.TryGetValue(end, out var list)) endsAt.Add(end, list = new List<int>());
                    list.Add(i);
                }

            var used = new bool[open.Count];
            for (int i = 0; i < open.Count; i++)
            {
                if (used[i]) continue;
                used[i] = true;
                var ring = new List<int>(open[i]);
                var parts = new List<int> { i };
                while (ring[0] != ring[ring.Count - 1])
                {
                    int end = ring[ring.Count - 1];
                    int next = endsAt[end].FindIndex(k => !used[k]);
                    if (next < 0) break;   // a dead end
                    next = endsAt[end][next];
                    used[next] = true;
                    parts.Add(next);
                    var line = open[next];
                    ring.AddRange(line[0] == end ? line.Skip(1) : Enumerable.Reverse(line).Skip(1));   // turned around if needed
                }
                if (ring[0] == ring[ring.Count - 1]) rings.Add(ring); else leftOver.AddRange(parts.Select(k => open[k]));
            }
            return rings;
        }

        // ---------- 2. Outlines and holes ----------

        /// <summary>
        /// Sorts rings into pieces.  Roles are used where they are given.  A ring without one is a hole if it lies inside an odd number of
        /// other rings, so an island in a lake is a hole, and a pond on that island is filled again.
        /// </summary>
        public static List<OsmPiece> Make(List<OsmRing> rings, double tolerance)
        {
            var outlines = new List<List<Point3d>>();
            var holes = new List<List<Point3d>>();
            bool anyOuter = rings.Any(r => r.Role == "outer");
            if (rings.Count == 1) outlines.Add(rings[0].Points);
            else
            {
                var inside = rings.Select(r => PointInside(r.Points)).ToList();
                var size = rings.Select(r => Math.Abs(OsmFlat.SignedArea(r.Points))).ToList();
                for (int i = 0; i < rings.Count; i++)
                {
                    // If nothing is called an outline, the roles are incomplete, and only the position counts
                    bool hole = rings[i].Role == "inner";
                    if (!anyOuter || (rings[i].Role != "inner" && rings[i].Role != "outer"))
                        // Only larger rings can go around this one.  Without that check, a point of a lake that happens to be on an island
                        // would make the lake look as if it were inside the island
                        hole = Enumerable.Range(0, rings.Count).Count(k => k != i && size[k] > size[i] && OsmFlat.Contains(rings[k].Points, inside[i])) % 2 == 1;
                    (hole ? holes : outlines).Add(rings[i].Points);
                }
            }

            // Each hole goes with the smallest outline around it, or else with one that it sticks out of
            var holesOf = outlines.Select(o => new List<List<Point3d>>()).ToList();
            var area = outlines.Select(o => Math.Abs(OsmFlat.SignedArea(o))).ToList();
            var bySize = Enumerable.Range(0, outlines.Count).OrderBy(i => area[i]).ToList();
            foreach (var hole in holes)
            {
                var p = PointInside(hole);
                double holeArea = Math.Abs(OsmFlat.SignedArea(hole));
                int owner = bySize.FindIndex(i => area[i] >= holeArea && OsmFlat.Contains(outlines[i], p));
                if (owner < 0) owner = bySize.FindIndex(i => hole.Any(q => OsmFlat.Contains(outlines[i], q)));
                if (owner >= 0) holesOf[bySize[owner]].Add(hole);
            }

            var pieces = new List<OsmPiece>();
            for (int i = 0; i < outlines.Count; i++) pieces.AddRange(Clean(outlines[i], holesOf[i]));
            // Slivers that are thinner than the tolerance can't be built.  The area of a long, thin shape is its width times half the way around
            pieces.RemoveAll(p => p.Outline.Count < 3 || p.Area <= tolerance * Local(p.Outline, p.Outline[0]).Length / 2);
            return pieces;
        }

        /// <summary>Checks an outline and its holes, and repairs them if needed.  A repair can give several pieces: a figure 8 gives two.</summary>
        private static IEnumerable<OsmPiece> Clean(List<Point3d> outline, List<List<Point3d>> holes)
        {
            var origin = outline[0];
            using (var shape = ToGdal(new[] { outline }.Concat(holes), origin))
            {
                if (shape.IsValid()) return new[] { new OsmPiece { Outline = CounterClockwise(outline), Holes = holes.Select(CounterClockwise).ToList(), WasValid = true } };
            }
            // Repair the outline and each hole by itself, then take the holes out
            var result = ToGdal(new[] { outline }, origin).MakeValid(new string[0]);
            foreach (var hole in holes)
            {
                var less = result.Difference(ToGdal(new[] { hole }, origin).MakeValid(new string[0]));
                if (less != null) result = less;
            }
            var pieces = new List<OsmPiece>();
            FromGdal(result, origin, pieces);
            return pieces;
        }

        /// <summary>A point that is surely inside an outline.</summary>
        public static Point3d PointInside(List<Point3d> outline)
        {
            using (var shape = ToGdal(new[] { outline }, outline[0]))
            using (var valid = shape.IsValid() ? shape.Clone() : shape.MakeValid(new string[0]))
            using (var p = valid.PointOnSurface())
                return p == null || p.IsEmpty() ? outline[0] : new Point3d(p.GetX(0) + outline[0].X, p.GetY(0) + outline[0].Y, outline[0].Z);
        }

        // ---------- Comparing regions, for buildings and their parts ----------

        /// <summary>The area that two regions share, seen from above.</summary>
        public static double SharedArea(List<OsmPiece> one, List<OsmPiece> other)
        {
            var origin = one[0].Outline[0];
            double area = 0;
            foreach (var a in one)
                foreach (var b in other)
                {
                    // Quick check first: GDAL is only asked about pieces that are near each other
                    BoundingBox x = OsmFlat.Box(a.Outline), y = OsmFlat.Box(b.Outline);
                    if (x.Max.X < y.Min.X || y.Max.X < x.Min.X || x.Max.Y < y.Min.Y || y.Max.Y < x.Min.Y) continue;
                    using (Geometry p = ToGdal(a, origin), q = ToGdal(b, origin), shared = p.Intersection(q)) area += shared?.Area() ?? 0;
                }
            return area;
        }

        /// <summary>
        /// What is left of a region after taking others out of it.  Pieces that are narrower than the given width are left out: they come from outlines
        /// that don't quite meet, and would only give paper-thin walls.
        /// </summary>
        /// <param name="left">The area that is left, with the narrow pieces.</param>
        public static List<OsmPiece> Without(List<OsmPiece> region, IEnumerable<OsmPiece> others, double narrow, out double left)
        {
            var origin = region[0].Outline[0];
            var pieces = new List<OsmPiece>();
            left = 0;
            var cuts = others.ToList();
            foreach (var piece in region)
            {
                var rest = ToGdal(piece, origin);
                foreach (var cut in cuts)
                    using (var q = ToGdal(cut, origin))
                    {
                        if (!rest.Intersects(q)) continue;
                        var less = rest.Difference(q);
                        if (less != null) { rest.Dispose(); rest = less; }
                    }
                left += rest.Area();
                var found = new List<OsmPiece>();
                FromGdal(rest, origin, found);
                rest.Dispose();
                // Making a piece smaller by half the width on all sides leaves nothing of a narrow one
                foreach (var part in found)
                    using (Geometry shape = ToGdal(part, origin), smaller = shape.Buffer(-narrow / 2, 1))
                        if (!smaller.IsEmpty()) pieces.Add(part);
            }
            return pieces;
        }

        private static List<Point3d> CounterClockwise(List<Point3d> outline) => OsmFlat.SignedArea(outline) >= 0 ? outline : Enumerable.Reverse(outline).ToList();

        private static Geometry ToGdal(OsmPiece piece, Point3d origin) => ToGdal(new[] { piece.Outline }.Concat(piece.Holes), origin);

        /// <summary>A GDAL polygon from an outline and its holes, measured from an origin.</summary>
        private static Geometry ToGdal(IEnumerable<List<Point3d>> rings, Point3d origin)
        {
            var polygon = new Geometry(wkbGeometryType.wkbPolygon);
            foreach (var ring in rings)
            {
                var line = new Geometry(wkbGeometryType.wkbLinearRing);
                foreach (var p in ring) line.AddPoint_2D(p.X - origin.X, p.Y - origin.Y);
                line.CloseRings();
                polygon.AddGeometryDirectly(line);
            }
            return polygon;
        }

        /// <summary>Reads the polygons in a GDAL shape.  A repair can also leave loose lines and points; those have no area and are passed over.</summary>
        private static void FromGdal(Geometry shape, Point3d origin, List<OsmPiece> pieces)
        {
            var type = Ogr.GT_Flatten(shape.GetGeometryType());
            if (type == wkbGeometryType.wkbMultiPolygon || type == wkbGeometryType.wkbGeometryCollection)
            {
                for (int i = 0; i < shape.GetGeometryCount(); i++) FromGdal(shape.GetGeometryRef(i), origin, pieces);
                return;
            }
            if (type != wkbGeometryType.wkbPolygon || shape.IsEmpty()) return;
            List<Point3d> Ring(int i)
            {
                var ring = shape.GetGeometryRef(i);
                // The last point is the first one again
                return CounterClockwise(Enumerable.Range(0, ring.GetPointCount() - 1).Select(k => new Point3d(ring.GetX(k) + origin.X, ring.GetY(k) + origin.Y, origin.Z)).ToList());
            }
            pieces.Add(new OsmPiece { Outline = Ring(0), Holes = Enumerable.Range(1, shape.GetGeometryCount() - 1).Select(Ring).ToList() });
        }

        // ---------- 3. Rhino geometry ----------

        /// <summary>A flat, open mesh with the holes left open, facing up.  Null if it can't be made.</summary>
        public static Mesh ToMesh(OsmPiece piece)
        {
            var origin = piece.Outline[0];
            // Rhino's own patch is tried first.  Its area is compared with the outline's, and if it is off, GDAL makes the triangles
            var mesh = Mesh.CreatePatch(Local(piece.Outline, origin), 0.1, null, piece.Holes.Select(h => (Curve)Local(h, origin).ToPolylineCurve()), null, null, false, 0);
            if (!Fits(mesh, piece.Area)) mesh = Triangles(piece, origin);
            if (!Fits(mesh, piece.Area)) return null;
            mesh.Vertices.CombineIdentical(true, true);
            mesh.FaceNormals.ComputeFaceNormals();
            if (mesh.FaceNormals[0].Z < 0) mesh.Flip(true, true, true);
            mesh.Vertices.UseDoublePrecisionVertices = true;
            mesh.Translate((Vector3d)origin);
            mesh.Normals.ComputeNormals();
            return mesh;
        }

        /// <summary>A flat Brep with holes, facing up.  Null if it can't be made.</summary>
        public static Brep ToBrep(OsmPiece piece, double tolerance)
        {
            var origin = piece.Outline[0];
            var breps = Brep.CreatePlanarBreps(Edges(piece, origin, tolerance), tolerance);
            if (breps == null || breps.Length != 1 || breps[0].Loops.Count != piece.Holes.Count + 1) return null;
            return Placed(breps[0], origin);
        }

        /// <summary>
        /// The same Brep, made in a faster way, for outlines that GDAL found nothing wrong with.  CreatePlanarBreps first searches for crossings between the curves.
        /// CreateTrimmedPlane doesn't: it takes a flat plane and cuts it along the curves as they are.  Null if the result isn't right; then use ToBrep.
        /// Import OSM doesn't use this.
        /// </summary>
        public static Brep ToBrepFast(OsmPiece piece, double tolerance)
        {
            if (!piece.WasValid) return null;
            var origin = piece.Outline[0];
            var curves = Edges(piece, origin, tolerance);
            var brep = Brep.CreateTrimmedPlane(Plane.WorldXY, curves);
            if (brep == null || brep.Faces.Count != 1 || brep.Loops.Count != curves.Count || !brep.IsValid) return null;
            // The area inside the corners of its loops has to be the area inside the curves.  Brep.GetArea would say the same, but takes longer than everything else together
            double Inside(IReadOnlyList<Point3d> corners) => Math.Abs(OsmFlat.SignedArea(corners));
            double wanted = 0, area = 0;
            for (int i = 0; i < curves.Count; i++) wanted += (i == 0 ? 1 : -1) * Inside(((PolylineCurve)curves[i]).ToArray());   // the first one is the outline
            foreach (var loop in brep.Loops) area += (loop.LoopType == BrepLoopType.Outer ? 1 : -1) * Inside(loop.Trims.Select(t => t.StartVertex.Location).ToList());
            if (Math.Abs(area - wanted) > wanted * 1e-6 + 1e-9) return null;
            return Placed(brep, origin);
        }

        /// <summary>The outline and the holes as curves, close to 0,0,0.</summary>
        private static List<Curve> Edges(OsmPiece piece, Point3d origin, double tolerance)
        {
            var curves = new List<Curve> { Local(piece.Outline, origin).ToPolylineCurve() };
            foreach (var hole in piece.Holes) curves.Add(Local(ApartFromEdge(hole, piece.Outline, tolerance), origin).ToPolylineCurve());
            return curves;
        }

        /// <summary>Makes a flat Brep face up, and moves it from 0,0,0 to its place.</summary>
        private static Brep Placed(Brep brep, Point3d origin)
        {
            if (brep.Faces[0].NormalAt(brep.Faces[0].Domain(0).Mid, brep.Faces[0].Domain(1).Mid).Z < 0) brep.Flip();
            brep.Translate((Vector3d)origin);
            return brep;
        }

        /// <summary>
        /// A Brep can't have a hole that touches its outer edge: Rhino fills it.  Such a hole is made smaller by three times the tolerance
        /// (3 mm in a normal model), so that it stays a hole.
        /// </summary>
        private static List<Point3d> ApartFromEdge(List<Point3d> hole, List<Point3d> outline, double tolerance)
        {
            double close = tolerance * 2;
            var box = OsmFlat.Box(hole); box.Inflate(close);
            if (!hole.Any(p => OsmFlat.IsOnEdge(outline, p, close)) &&
                !outline.Any(p => p.X >= box.Min.X && p.X <= box.Max.X && p.Y >= box.Min.Y && p.Y <= box.Max.Y && OsmFlat.IsOnEdge(hole, p, close))) return hole;
            var smaller = new List<OsmPiece>();
            using (var shape = ToGdal(new[] { hole }, hole[0]))
            using (var less = shape.Buffer(-3 * tolerance, 1)) FromGdal(less, hole[0], smaller);
            return smaller.Count == 1 ? smaller[0].Outline : hole;
        }

        private static Polyline Local(List<Point3d> ring, Point3d origin)
        {
            var line = new Polyline(ring.Select(p => new Point3d(p.X - origin.X, p.Y - origin.Y, 0)));
            line.Add(line[0]);
            return line;
        }

        /// <summary>Triangles made by GDAL, which only uses the corners that are there.</summary>
        private static Mesh Triangles(OsmPiece piece, Point3d origin)
        {
            var mesh = new Mesh();
            using (var shape = ToGdal(new[] { piece.Outline }.Concat(piece.Holes), origin))
            {
                if (!shape.IsValid()) return null;   // GDAL can crash on a shape that crosses itself
                using (var triangles = shape.ConstrainedDelaunayTriangulation())
                {
                    if (triangles == null) return null;
                    for (int i = 0; i < triangles.GetGeometryCount(); i++)
                    {
                        var ring = triangles.GetGeometryRef(i).GetGeometryRef(0);
                        int first = mesh.Vertices.Count;
                        for (int k = 0; k < 3; k++) mesh.Vertices.Add(ring.GetX(k), ring.GetY(k), 0.0);
                        // GDAL gives some triangles clockwise and some counterclockwise
                        var t = new[] { (Point3d)mesh.Vertices.Point3dAt(first), mesh.Vertices.Point3dAt(first + 1), mesh.Vertices.Point3dAt(first + 2) };
                        if (OsmFlat.SignedArea(t) > 0) mesh.Faces.AddFace(first, first + 1, first + 2); else mesh.Faces.AddFace(first, first + 2, first + 1);
                    }
                }
            }
            return mesh;
        }

        /// <summary>True if a mesh has the area it should have, to one part in a million.</summary>
        private static bool Fits(Mesh mesh, double area)
        {
            if (mesh == null || mesh.Faces.Count == 0) return false;
            double sum = 0;
            foreach (var f in mesh.Faces)
            {
                Point3d a = mesh.Vertices.Point3dAt(f.A), b = mesh.Vertices.Point3dAt(f.B), c = mesh.Vertices.Point3dAt(f.C);
                sum += Vector3d.CrossProduct(b - a, c - a).Length / 2;
                if (f.IsQuad) sum += Vector3d.CrossProduct(c - a, mesh.Vertices.Point3dAt(f.D) - a).Length / 2;
            }
            return Math.Abs(sum - area) <= area * 1e-6 + 1e-9;
        }
    }
}
