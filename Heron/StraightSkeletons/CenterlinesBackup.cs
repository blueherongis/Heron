// The backup for centerlines, only used when the straight skeleton can't be made.  That happens with some networks of streets that all have exactly
// the same width.
//
// To take it out: delete this file, and the part of StraightSkeletonComponent.Solve that calls FromEdgePoints.
//
// This is the Voronoi method.  Put points along the edge and make triangles between them.  The center of the circle around a triangle is as far from
// the edge at three places, so it is in the middle.  Neighboring triangles give the lines between those centers.

using System;
using System.Collections.Generic;
using System.Linq;
using Heron.Topography;
using Rhino.Geometry;

namespace Heron.StraightSkeletons
{
    internal sealed partial class Centerlines
    {
        /// <summary>The network from points along the edge of the shape.</summary>
        public static Centerlines FromEdgePoints(IReadOnlyList<IReadOnlyList<Point3d>> rings)
        {
            var lines = new Centerlines(rings);
            // Six points for the average width of the shape, but not more than 20,000 on the whole edge
            double around = lines._rings.Sum(r => r.Select((p, i) => p.DistanceTo(r[(i + 1) % r.Count])).Sum());
            double area = Math.Abs(SignedArea(lines._rings[0])) - lines._rings.Skip(1).Sum(r => Math.Abs(SignedArea(r)));
            double spacing = Math.Max(2 * area / around / 6, around / 20000);

            // Close to 0,0, because map coordinates are so large that there are hardly any decimals left
            var origin = lines._rings[0][0];
            var points = new List<Point3d>();
            var after = new List<int>();   // the next point along the edge
            foreach (var ring in lines._rings)
            {
                int first = points.Count;
                for (int i = 0; i < ring.Count; i++)
                {
                    Point3d a = ring[i], b = ring[(i + 1) % ring.Count];
                    int steps = Math.Max(1, (int)Math.Ceiling(a.DistanceTo(b) / spacing));
                    for (int s = 0; s < steps; s++)
                    {
                        points.Add(a + (b - a) * ((double)s / steps) - (Vector3d)origin);
                        after.Add(points.Count);
                    }
                }
                after[after.Count - 1] = first;
            }

            // The triangles come from the same code as in Decimate Topography.  A tolerance below zero keeps every point
            var simplifier = new TerrainSimplifier(points.Select(p => p.X).ToArray(), points.Select(p => p.Y).ToArray(), new double[points.Count], Enumerable.Repeat(-1.0, points.Count).ToArray());
            simplifier.Run(null, default);
            simplifier.Result(out var used, out var triangles);

            var sides = new Dictionary<(int, int), int>();   // a side of a triangle, and the center of that triangle
            for (int t = 0; t < triangles.Count; t += 3)
            {
                int ia = used[triangles[t]], ib = used[triangles[t + 1]], ic = used[triangles[t + 2]];
                Point3d a = points[ia], b = points[ib], c = points[ic];
                double d = 2 * ((b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X));
                if (d == 0 || !lines.IsInside(new Point3d((a.X + b.X + c.X) / 3 + origin.X, (a.Y + b.Y + c.Y) / 3 + origin.Y, 0))) continue;
                double bb = (b - a).SquareLength, cc = (c - a).SquareLength;
                var center = new Point3d(a.X + origin.X + ((c.Y - a.Y) * bb - (b.Y - a.Y) * cc) / d, a.Y + origin.Y + ((b.X - a.X) * cc - (c.X - a.X) * bb) / d, 0);
                int n = lines.Add(center);
                foreach (var (p, q) in new[] { (ia, ib), (ib, ic), (ic, ia) })
                {
                    if (after[p] == q || after[q] == p) continue;   // the edge of the shape itself
                    var key = p < q ? (p, q) : (q, p);
                    if (sides.TryGetValue(key, out int other)) lines.Connect(n, other); else sides.Add(key, n);
                }
            }
            lines.Join(spacing * 1e-4);
            for (int i = 0; i < lines._points.Count; i++)
                if (lines._next[i].Count > 0) lines._points[i] = new Point3d(lines._points[i].X, lines._points[i].Y, lines.ToWall(lines._points[i]));
            return lines;
        }

        /// <summary>
        /// Makes one point of connected points in the same place.  Where four or more points of the edge are equally far away, such as in the middle of a square,
        /// several triangles have the same center.
        /// </summary>
        private void Join(double distance)
        {
            for (int a = 0; a < _points.Count; a++)
                for (bool again = true; again;)
                {
                    again = false;
                    foreach (int b in _next[a].ToList())
                    {
                        if (Flat(_points[a], _points[b]) > distance) continue;
                        foreach (int c in _next[b].ToList()) { Cut(b, c); Connect(a, c); }
                        again = true;
                    }
                }
        }

        private static double SignedArea(List<Point3d> ring)
        {
            double sum = 0;
            for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++) sum += (ring[j].X - ring[0].X) * (ring[i].Y - ring[0].Y) - (ring[i].X - ring[0].X) * (ring[j].Y - ring[0].Y);
            return sum / 2;
        }

        private bool IsInside(Point3d p)
        {
            bool inside = false;
            foreach (var r in _rings)
                for (int i = 0, j = r.Count - 1; i < r.Count; j = i++)
                    if (r[i].Y > p.Y != r[j].Y > p.Y && p.X < (r[j].X - r[i].X) * (p.Y - r[i].Y) / (r[j].Y - r[i].Y) + r[i].X) inside = !inside;
            return inside;
        }

        /// <summary>The distance to the nearest wall.</summary>
        private double ToWall(Point3d p)
        {
            double best = double.MaxValue;
            foreach (var r in _rings)
                for (int i = 0; i < r.Count; i++)
                {
                    Point3d a = r[i], b = r[(i + 1) % r.Count];
                    double dx = b.X - a.X, dy = b.Y - a.Y, all = dx * dx + dy * dy;
                    double t = all > 0 ? Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / all)) : 0;
                    double x = a.X + t * dx - p.X, y = a.Y + t * dy - p.Y;
                    best = Math.Min(best, x * x + y * y);
                }
            return Math.Sqrt(best);
        }
    }
}
