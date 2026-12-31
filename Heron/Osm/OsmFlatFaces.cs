// Makes a Brep from a closed mesh, with one face for each flat side.
//
// Rhino can do this too: Brep.CreateFromMesh makes a face for every triangle, and MergeCoplanarFaces joins the flat ones.  But that takes more than a
// minute for the roof of a large building with a thousand corners, and it is a matter of tolerances which faces get joined.  Here the triangles are
// joined first, and then the Brep is put together from its corners, edges and faces.  Neighbors use the same edge, so it is always closed.

using System;
using System.Collections.Generic;
using System.Linq;
using Rhino.Geometry;

namespace Heron.Osm
{
    internal static class OsmFlatFaces
    {
        /// <summary>The Brep of a closed mesh.  Null if it can't be made.</summary>
        /// <param name="flat">How far a corner can be away from the plane of its face, at most.</param>
        public static Brep ToBrep(Mesh mesh, double flat, double tolerance)
        {
            // Corners at the same place get the same number
            var points = new List<Point3d>();
            var numbers = new Dictionary<Point3d, int>();
            int Number(int vertex)
            {
                var p = mesh.Vertices.Point3dAt(vertex);
                if (!numbers.TryGetValue(p, out int n)) { numbers.Add(p, n = points.Count); points.Add(p); }
                return n;
            }
            var triangles = new List<int[]>();
            foreach (var f in mesh.Faces)
            {
                int a = Number(f.A), b = Number(f.B), c = Number(f.C);
                triangles.Add(new[] { a, b, c });
                if (f.IsQuad) triangles.Add(new[] { a, c, Number(f.D) });
            }

            // Which triangle has a side, seen in its own direction.  The neighbor has the same side in the other direction
            var sides = new Dictionary<(int, int), int>();
            for (int t = 0; t < triangles.Count; t++)
                for (int i = 0; i < 3; i++)
                    if (!sides.TryAdd((triangles[t][i], triangles[t][(i + 1) % 3]), t)) return null;

            var faces = new List<(List<List<int>> Rings, Plane Plane)>();
            var done = new bool[triangles.Count];
            // The largest triangles first, because their planes are the most exact
            double Size(int t) => Vector3d.CrossProduct(points[triangles[t][1]] - points[triangles[t][0]], points[triangles[t][2]] - points[triangles[t][0]]).Length;
            foreach (int start in Enumerable.Range(0, triangles.Count).OrderByDescending(Size))
            {
                if (done[start]) continue;
                var s = triangles[start];
                var normal = Vector3d.CrossProduct(points[s[1]] - points[s[0]], points[s[2]] - points[s[0]]);
                if (!normal.Unitize()) return null;
                var plane = new Plane(points[s[0]], normal);
                // Goes from neighbor to neighbor, as long as they are in the same plane and face the same way
                var group = new List<int> { start };
                done[start] = true;
                for (int g = 0; g < group.Count; g++)
                    for (int i = 0; i < 3; i++)
                    {
                        var t = triangles[group[g]];
                        if (!sides.TryGetValue((t[(i + 1) % 3], t[i]), out int other)) return null;   // not closed
                        if (done[other]) continue;
                        var o = triangles[other];
                        if (o.Any(p => Math.Abs(plane.DistanceTo(points[p])) > flat)) continue;
                        if (Vector3d.CrossProduct(points[o[1]] - points[o[0]], points[o[2]] - points[o[0]]) * normal < 0) continue;
                        done[other] = true;
                        group.Add(other);
                    }
                var rings = Rings(group.Select(t => triangles[t]));
                if (rings == null) return null;
                faces.Add((rings, plane));
            }

            // A corner between only two faces, on a straight line, isn't a corner any more
            var used = new int[points.Count];
            foreach (var ring in faces.SelectMany(f => f.Rings)) foreach (int p in ring) used[p]++;
            var straight = new Dictionary<int, bool>();
            foreach (var ring in faces.SelectMany(f => f.Rings))
                for (int i = 0; i < ring.Count; i++)
                {
                    Point3d a = points[ring[(i + ring.Count - 1) % ring.Count]], p = points[ring[i]], b = points[ring[(i + 1) % ring.Count]];
                    bool on = used[ring[i]] == 2 && new Line(a, b).DistanceTo(p, true) < flat / 100 && ring.Count > 3;
                    straight[ring[i]] = on && (!straight.TryGetValue(ring[i], out bool before) || before);
                }
            foreach (var ring in faces.SelectMany(f => f.Rings)) ring.RemoveAll(p => straight[p]);
            if (faces.Any(f => f.Rings.Any(r => r.Count < 3))) return null;
            return Build(points, faces, tolerance);
        }

        /// <summary>The outline and the holes of a group of triangles: the sides that only one of them has, put in a row.</summary>
        private static List<List<int>> Rings(IEnumerable<int[]> triangles)
        {
            var open = new HashSet<(int A, int B)>();
            foreach (var t in triangles)
                for (int i = 0; i < 3; i++)
                    if (!open.Remove((t[(i + 1) % 3], t[i]))) open.Add((t[i], t[(i + 1) % 3]));
            var next = new Dictionary<int, int>();
            foreach (var side in open) if (!next.TryAdd(side.A, side.B)) return null;   // two holes that touch at a corner, for example
            var rings = new List<List<int>>();
            while (next.Count > 0)
            {
                int first = next.Keys.First(), at = first;
                var ring = new List<int>();
                do { ring.Add(at); if (!next.Remove(at, out at)) return null; } while (at != first);
                rings.Add(ring);
            }
            return rings;
        }

        private static Brep Build(List<Point3d> points, List<(List<List<int>> Rings, Plane Plane)> faces, double tolerance)
        {
            var brep = new Brep();
            var vertices = new Dictionary<int, BrepVertex>();
            var edges = new Dictionary<(int, int), BrepEdge>();
            BrepVertex Vertex(int p) => vertices.TryGetValue(p, out var v) ? v : vertices[p] = brep.Vertices.Add(points[p], 0);
            foreach (var (rings, plane) in faces)
            {
                // The corners in the coordinates of the plane.  The outline is counterclockwise there, and holes are clockwise
                var flat = rings.Select(r => r.Select(p => { plane.ClosestParameter(points[p], out double u, out double v); return new Point2d(u, v); }).ToList()).ToList();
                double Area(List<Point2d> r) { double sum = 0; for (int i = 0; i < r.Count; i++) { var a = r[i]; var b = r[(i + 1) % r.Count]; sum += a.X * b.Y - b.X * a.Y; } return sum; }
                if (flat.Count(r => Area(r) > 0) != 1) return null;
                var all = flat.SelectMany(r => r).ToList();
                var surface = new PlaneSurface(plane, new Interval(all.Min(p => p.X), all.Max(p => p.X)), new Interval(all.Min(p => p.Y), all.Max(p => p.Y)));
                var face = brep.Faces.Add(brep.AddSurface(surface));
                foreach (int r in Enumerable.Range(0, rings.Count).OrderByDescending(i => Area(flat[i])))
                {
                    var loop = brep.Loops.Add(Area(flat[r]) > 0 ? BrepLoopType.Outer : BrepLoopType.Inner, face);
                    for (int i = 0; i < rings[r].Count; i++)
                    {
                        int k = (i + 1) % rings[r].Count, a = rings[r][i], b = rings[r][k];
                        bool reversed = edges.TryGetValue((b, a), out var edge);
                        if (!reversed) edges.Add((a, b), edge = brep.Edges.Add(Vertex(a), Vertex(b), brep.AddEdgeCurve(new LineCurve(points[a], points[b])), 0));
                        var trim = brep.Trims.Add(edge, reversed, loop, brep.AddTrimCurve(new LineCurve(flat[r][i], flat[r][k])));
                        trim.TrimType = BrepTrimType.Mated;
                        trim.IsoStatus = IsoStatus.None;
                        trim.SetTolerances(0, 0);
                    }
                }
            }
            brep.SetTolerancesBoxesAndFlags(false, true, true, true, true, true, true, true);
            if (!brep.IsValid || !brep.IsSolid) return null;
            if (brep.SolidOrientation == BrepSolidOrientation.Inward) brep.Flip();
            return brep;
        }
    }
}
