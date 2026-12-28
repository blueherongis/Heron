// Cuts a terrain mesh to a rectangle, seen from above. Used by AWS and Mapbox Topography (TileTopoComponent.cs) and by Import Topo.
//
// Almost all of a big terrain is well inside the rectangle, so only the faces along its edge get real work:
//   1. each point is checked against the rectangle's four sides, once;
//   2. a face with all its points inside is kept as it is, and one that is wholly past a side is dropped;
//   3. the few faces left are cut along one side at a time. Where one of a face's edges crosses the side, a new point goes on the
//      edge, with the height the edge has there.
// Two faces that share an edge also share the new point on it, so no cracks can open between them. The points inside the
// rectangle don't move.
//
// ImageFrame.Trim does this for a boundary of any shape, with Rhino's own mesh split. For a rectangle and a big grid this is
// quicker, and the pieces always fit together.

using Rhino.Geometry;
using System;
using System.Collections.Generic;

namespace Heron
{
    internal static class RectangleCut
    {
        /// <summary>
        /// The part of a grid of points inside a rectangle, as a mesh. The grid is given column by column, each with "rows" points.
        /// The rectangle has four corners in order, and may be slanted. Null if nothing is inside.
        /// noData marks the points without a height, if there are any: the faces that use them are left out, which leaves a hole.
        /// </summary>
        public static Mesh Cut(Point3d[] points, int cols, int rows, Polyline rectangle, bool[] noData = null, bool doublePrecision = false)
        {
            // The rectangle's direction: the inner side is on the left going round counterclockwise, and on the right otherwise
            double area = 0;
            for (int i = 0; i < 4; i++) { Point3d p = rectangle[i], q = rectangle[(i + 1) % 4]; area += p.X * q.Y - q.X * p.Y; }
            double turn = area < 0 ? -1 : 1;
            var sides = new Side[4];
            for (int i = 0; i < 4; i++) sides[i] = new Side(rectangle[i], rectangle[(i + 1) % 4], turn);

            // 1. Which sides each point is past: 1 for the first, 2 for the second, 4 for the third and 8 for the fourth, added up.
            // 0 means the point is inside
            var past = new byte[points.Length];
            for (int i = 0; i < points.Length; i++)
            {
                int sum = 0;
                for (int k = 0; k < 4; k++) if (sides[k].Distance(points[i]) < 0) sum |= 1 << k;
                past[i] = (byte)sum;
            }

            // 2. Keep the faces inside, drop those wholly past one side, and set the rest apart
            var faces = new List<MeshFace>((cols - 1) * (rows - 1));
            var edge = new List<MeshFace>();
            for (int c = 1; c < cols; c++)
                for (int r = 1; r < rows; r++)
                {
                    int a = (c - 1) * rows + r - 1, b = a + 1, e = c * rows + r, d = e - 1;
                    if (noData != null && (noData[a] || noData[b] || noData[e] || noData[d])) continue;
                    if ((past[a] | past[b] | past[e] | past[d]) == 0) faces.Add(new MeshFace(a, b, e, d));
                    else if ((past[a] & past[b] & past[e] & past[d]) == 0) edge.Add(new MeshFace(a, b, e, d));
                }

            // 3. Cut the faces along the edge. They get a short list of points of their own, so the big one isn't gone through again
            var own = new List<Point3d>(); var from = new List<int>(); var ownIndex = new Dictionary<int, int>();
            int Own(int i)
            {
                if (!ownIndex.TryGetValue(i, out int n)) { n = own.Count; ownIndex[i] = n; own.Add(points[i]); from.Add(i); }
                return n;
            }
            for (int i = 0; i < edge.Count; i++) { var f = edge[i]; edge[i] = new MeshFace(Own(f.A), Own(f.B), Own(f.C), Own(f.D)); }
            foreach (var side in sides) edge = CutSide(own, edge, side);

            // Back to one list: the grid's points keep their numbers, and the new points come after them
            int Whole(int n) => n < from.Count ? from[n] : points.Length + n - from.Count;
            foreach (var f in edge) faces.Add(new MeshFace(Whole(f.A), Whole(f.B), Whole(f.C), Whole(f.D)));
            if (faces.Count == 0) return null;

            // Leave out the points no face uses, keeping the others in order
            int total = points.Length + own.Count - from.Count;
            var place = new int[total];
            foreach (var f in faces) place[f.A] = place[f.B] = place[f.C] = place[f.D] = 1;
            var kept = new List<Point3d>(total);
            for (int i = 0; i < total; i++)
                if (place[i] == 1) { place[i] = kept.Count; kept.Add(i < points.Length ? points[i] : own[i - points.Length + from.Count]); }
            for (int i = 0; i < faces.Count; i++) { var f = faces[i]; faces[i] = new MeshFace(place[f.A], place[f.B], place[f.C], place[f.D]); }

            var mesh = new Mesh();
            if (doublePrecision) mesh.Vertices.UseDoublePrecisionVertices = true;
            mesh.Vertices.AddVertices(kept);
            mesh.Faces.AddFaces(faces);
            return mesh;
        }

        /// <summary>One side of the rectangle.</summary>
        private readonly struct Side
        {
            private readonly double _x, _y, _dx, _dy, _near;

            public Side(Point3d a, Point3d b, double turn)
            {
                double dx = b.X - a.X, dy = b.Y - a.Y, length = Math.Sqrt(dx * dx + dy * dy);
                _x = a.X; _y = a.Y;
                _dx = length == 0 ? 0 : turn * dx / length; _dy = length == 0 ? 0 : turn * dy / length;
                // Points this close to the side count as on it, so that no needle-thin faces are made
                _near = length * 1e-7;
            }

            /// <summary>How far a point is from the side: positive on the inner side, 0 on it, negative past it.</summary>
            public double Distance(Point3d p)
            {
                double d = _dx * (p.Y - _y) - _dy * (p.X - _x);
                return Math.Abs(d) < _near ? 0 : d;
            }
        }

        /// <summary>Keeps what is on the inner side of one side of the rectangle. New points are added to pts.</summary>
        private static List<MeshFace> CutSide(List<Point3d> pts, List<MeshFace> faces, Side side)
        {
            var dist = new double[pts.Count];
            for (int i = 0; i < dist.Length; i++) dist[i] = side.Distance(pts[i]);

            var result = new List<MeshFace>(faces.Count);
            var crossings = new Dictionary<(int, int), int>(); // the new point on each cut edge, by the edge's two ends
            int Crossing(int i, int j)
            {
                var edge = i < j ? (i, j) : (j, i);
                if (!crossings.TryGetValue(edge, out int n))
                {
                    double t = dist[edge.Item1] / (dist[edge.Item1] - dist[edge.Item2]);
                    n = pts.Count;
                    pts.Add(pts[edge.Item1] + (pts[edge.Item2] - pts[edge.Item1]) * t);
                    crossings[edge] = n;
                }
                return n;
            }

            var corners = new List<int>(6);
            foreach (var f in faces)
            {
                int count = f.IsQuad ? 4 : 3, inside = 0, outside = 0;
                for (int k = 0; k < count; k++) { double d = dist[f[k]]; if (d > 0) inside++; else if (d < 0) outside++; }
                if (inside == 0) continue;
                if (outside == 0) { result.Add(f); continue; }

                // Go round the face: keep the corners that are inside or on the side, and add a point where an edge crosses it
                corners.Clear();
                for (int k = 0; k < count; k++)
                {
                    int p = f[k], q = f[(k + 1) % count];
                    if (dist[p] >= 0) corners.Add(p);
                    if (dist[p] * dist[q] < 0) corners.Add(Crossing(p, q));
                }
                // Three to five corners are left: a triangle, a quad, or one of each
                if (corners.Count == 3) result.Add(new MeshFace(corners[0], corners[1], corners[2]));
                else if (corners.Count >= 4) result.Add(new MeshFace(corners[0], corners[1], corners[2], corners[3]));
                if (corners.Count == 5) result.Add(new MeshFace(corners[0], corners[3], corners[4]));
            }
            return result;
        }
    }
}
