// The work of Decimate Topography, apart from the component itself, so it can run in the background (no Rhino document
// or Grasshopper object is touched here).  The steps, in order:
//   1. Weld the mesh (so each spot is one vertex) and read its vertices into plain arrays.
//   2. Give every vertex its tolerance from its distance to the nearest keep region (Tolerances).
//   3. Simplify the outline: keep only the outline points needed to hold its shape within tolerance (SimplifyOutline).
//   4. Simplify the surface by greedy insertion (TerrainSimplifier).
//   5. Build the new mesh, leaving out triangles that fall outside the original mesh (in bays and holes of its outline).
// Algorithms used, by name: point in polygon by ray casting (the even-odd rule), point-to-segment distance, linear
// interpolation in a lookup table (the Falloff Curve), the Douglas-Peucker (also Ramer-Douglas-Peucker) line simplification,
// boundary-edge extraction (edges used by one face), and Fibonacci hashing for the edge dictionary.  The surface itself is
// TerrainSimplifier.cs (greedy insertion with a Bowyer-Watson Delaunay triangulation).
// docs/decimate-walkthrough.md explains each step.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Rhino.Geometry;

namespace Heron.Topography
{
    internal sealed class TopographyDecimator
    {
        /// <summary>A keep region, seen from above: a closed outline (points inside are kept), an open curve or a point.</summary>
        public sealed class Region
        {
            public double[] X, Y;     // the corners of the polyline (one corner for a point)
            public bool Closed;
            public double MinX, MinY, MaxX, MaxY;

            public Region(IList<Point3d> pts, bool closed)
            {
                Closed = closed && pts.Count >= 3;
                X = pts.Select(p => p.X).ToArray(); Y = pts.Select(p => p.Y).ToArray();
                MinX = X.Min(); MaxX = X.Max(); MinY = Y.Min(); MaxY = Y.Max();
            }
        }

        public Mesh Source;              // the topography (a copy the component made; changed here)
        public List<Region> Regions = new List<Region>();
        public double Tolerance;         // allowed height error at the edge of the regions (everywhere if there are none)
        public double MaxTolerance;      // allowed height error from Falloff away
        public double Falloff;           // distance over which the tolerance grows from Tolerance to MaxTolerance
        public bool KeepOutline;         // keep every outline point as it is (for meshes that must meet a neighbor exactly)
        public double[] FalloffShape;    // how it grows: heights 0..1 at evenly spaced steps across Falloff; null for a straight line

        /// <summary>Asked now and then during the work: should a preview of the surface so far be made? (Can change mid-run.)</summary>
        public Func<bool> WantPreview;
        /// <summary>Gets each preview mesh (on the background thread).</summary>
        public Action<Mesh> Preview;

        public Mesh Result;
        public List<string> Info = new List<string>();

        public void Run(Action<string> progress, CancellationToken cancel)
        {
            var clock = Stopwatch.StartNew();
            var steps = new List<string>(); double lastT = 0;
            void Step(string name) { double t = clock.Elapsed.TotalSeconds; steps.Add($"{name} {t - lastT:0.0}"); lastT = t; }

            // 1. Weld, so a vertex shared by several faces is one point (unwelded meshes would look like they have seams)
            progress("Reading the mesh...");
            Mesh m = Source;
            m.Vertices.CombineIdentical(true, true);
            m.Vertices.CullUnused();
            int n = m.Vertices.Count;
            if (n < 3 || m.Faces.Count == 0) throw new Exception("The mesh has no faces.");
            var x = new double[n]; var y = new double[n]; var z = new double[n];
            for (int i = 0; i < n; i++) { var v = m.Vertices[i]; x[i] = v.X; y[i] = v.Y; z[i] = v.Z; }
            Step("reading");
            cancel.ThrowIfCancellationRequested();

            // 2. Tolerances from the keep regions
            progress("Measuring distances to the keep regions...");
            double[] tol = Tolerances(x, y, cancel);
            int inRegions = tol.Count(t => t < 0);
            Step("tolerances");

            // 3. The outline
            progress("Simplifying the outline...");
            var onOutline = new bool[n];
            int outlineKept = SimplifyOutline(m, x, y, z, tol, onOutline, KeepOutline);
            Step("outline");
            cancel.ThrowIfCancellationRequested();

            // 4. The surface
            var simplifier = new TerrainSimplifier(x, y, z, tol);
            // Progress is reported every 4,096 points.  That is also when a preview can be made: the simplifier is between
            // two points then, so its triangles are complete.  A preview is made at most once a second, and less often if
            // making one is slow (never more than about a quarter of the time), so it doesn't hold the work up much.
            var previewClock = Stopwatch.StartNew();
            double nextPreview = 1;
            simplifier.Run(count =>
            {
                progress($"Points kept: {count:N0}...");
                if (Preview == null || WantPreview?.Invoke() != true || previewClock.Elapsed.TotalSeconds < nextPreview) return;
                double start = previewClock.Elapsed.TotalSeconds;
                simplifier.Result(out var pts, out var tris);
                Preview(PreviewMesh(pts, tris, x, y, z));
                double took = previewClock.Elapsed.TotalSeconds - start;
                nextPreview = previewClock.Elapsed.TotalSeconds + Math.Max(1, 3 * took);
            }, cancel);
            simplifier.Result(out var keptPoints, out var triangles);
            simplifier.Errors(out double largest, out double average);
            Step("surface");
            cancel.ThrowIfCancellationRequested();

            // 5. The new mesh
            progress("Building the mesh...");
            Result = BuildMesh(m, keptPoints, triangles, x, y, onOutline, out int leftOut);
            Step("mesh");

            Info.Add($"Points: {n:N0} → {keptPoints.Count:N0} ({100.0 * keptPoints.Count / n:0.##}%)");
            if (Regions.Count > 0) Info.Add($"Points inside keep regions (all kept): {inRegions:N0}");
            Info.Add($"Outline points kept: {outlineKept:N0}");
            Info.Add($"Triangles: {Result.Faces.Count:N0}");
            Info.Add($"Largest height error: {largest:0.###}");
            Info.Add($"Average height error (all original points): {average:0.####}");
            if (simplifier.Duplicates > 0) Info.Add($"Points left out because another point is at the same spot: {simplifier.Duplicates:N0}");
            if (leftOut > 0) Info.Add($"Triangles left out because they fell outside the mesh: {leftOut:N0}");
            Info.Add($"Time: {clock.Elapsed.TotalSeconds:0.0} s ({string.Join(", ", steps)})");
        }

        /// <summary>
        /// Each vertex's tolerance.  Inside a closed region: -1 (always keep).  Elsewhere it grows in a straight line with
        /// distance d from the nearest region: Tolerance at d = 0, MaxTolerance at d = Falloff and beyond.  With no regions,
        /// Tolerance everywhere.  Distances are measured from above (x and y only).
        /// </summary>
        private double[] Tolerances(double[] x, double[] y, CancellationToken cancel)
        {
            int n = x.Length;
            var tol = new double[n];
            if (Regions.Count == 0) { for (int i = 0; i < n; i++) tol[i] = Tolerance; return tol; }

            // The vertices are split among the processor's cores (each vertex is worked out on its own)
            Parallel.For(0, n, new ParallelOptions { CancellationToken = cancel }, i =>
            {
                double px = x[i], py = y[i];
                double best = Falloff; // beyond Falloff the tolerance no longer changes, so there is no need to look farther
                foreach (var r in Regions)
                {
                    // A quick check with the region's bounding box first: if even the box is too far, skip the region
                    double bx = Math.Max(Math.Max(r.MinX - px, px - r.MaxX), 0), by = Math.Max(Math.Max(r.MinY - py, py - r.MaxY), 0);
                    if (bx * bx + by * by >= best * best) continue;
                    if (r.Closed && Inside(r, px, py)) { best = -1; break; }
                    best = Math.Min(best, DistanceToPolyline(r, px, py));
                }
                tol[i] = best < 0 ? -1 : Tolerance + (MaxTolerance - Tolerance) * Shape(Falloff > 0 ? best / Falloff : 1);
            });
            return tol;
        }

        /// <summary>
        /// How far along the climb from Tolerance (0) to Max Tolerance (1) the tolerance is, a fraction f of the way across
        /// the Falloff Distance: f itself for a straight line, or read from the Falloff Curve's table (between two steps, a
        /// straight line between their values).
        /// </summary>
        private double Shape(double f)
        {
            f = Math.Max(0, Math.Min(1, f));
            if (FalloffShape == null) return f;
            double pos = f * (FalloffShape.Length - 1);
            int i = Math.Min((int)pos, FalloffShape.Length - 2);
            return FalloffShape[i] + (FalloffShape[i + 1] - FalloffShape[i]) * (pos - i);
        }

        /// <summary>
        /// Point in polygon by ray casting (the even-odd rule): true if (px, py) is inside the closed polyline, found by counting
        /// how many of its edges a ray from the point to the right crosses (odd = inside).
        /// </summary>
        private static bool Inside(Region r, double px, double py)
        {
            bool inside = false;
            int k = r.X.Length;
            for (int i = 0, j = k - 1; i < k; j = i++)
            {
                if ((r.Y[i] > py) != (r.Y[j] > py) &&
                    px < (r.X[j] - r.X[i]) * (py - r.Y[i]) / (r.Y[j] - r.Y[i]) + r.X[i])
                    inside = !inside;
            }
            return inside;
        }

        /// <summary>Distance from (px, py) to the nearest edge (or the point) of a region (point-to-segment distance: project onto each edge, clamped to its ends).</summary>
        private static double DistanceToPolyline(Region r, double px, double py)
        {
            int k = r.X.Length;
            if (k == 1) return Math.Sqrt((px - r.X[0]) * (px - r.X[0]) + (py - r.Y[0]) * (py - r.Y[0]));
            double best = double.MaxValue;
            int segments = r.Closed ? k : k - 1;
            for (int i = 0; i < segments; i++)
            {
                int j = (i + 1) % k;
                double ax = r.X[i], ay = r.Y[i], dx = r.X[j] - ax, dy = r.Y[j] - ay;
                double len2 = dx * dx + dy * dy;
                double t = len2 > 0 ? Math.Max(0, Math.Min(1, ((px - ax) * dx + (py - ay) * dy) / len2)) : 0;
                double ex = ax + t * dx - px, ey = ay + t * dy - py;
                best = Math.Min(best, ex * ex + ey * ey);
            }
            return Math.Sqrt(best);
        }

        /// <summary>
        /// Simplifies each outline of the mesh (its outer edge and the edges of any holes) the way Douglas and Peucker
        /// simplify a line (the Douglas-Peucker algorithm, also called Ramer-Douglas-Peucker): between two kept points, find the point that strays farthest from the straight line joining them,
        /// in plan or in height, compared with its tolerance; if it strays more than its tolerance, keep it and repeat on
        /// both halves.  Kept outline points get tolerance -1 so the surface step keeps them; the others are treated like
        /// any other point (they come back if the surface needs them).  Returns the number of outline points kept.
        /// </summary>
        private static int SimplifyOutline(Mesh m, double[] x, double[] y, double[] z, double[] tol, bool[] onOutline, bool keepAll)
        {
            int kept = 0;
            foreach (var loop in OutlineLoops(m))
            {
                int k = loop.Count;
                foreach (int v in loop) onOutline[v] = true;
                if (keepAll) { foreach (int v in loop) { if (tol[v] >= 0) tol[v] = -1; kept++; } continue; } // Keep Outline: no simplifying
                if (k < 3) { foreach (int v in loop) if (tol[v] >= 0) { tol[v] = -1; kept++; } continue; }

                // Anchors: points already kept (inside keep regions), plus the first point and the point farthest from it,
                // so a closed loop is split into two open pieces
                var keep = new bool[k];
                keep[0] = true;
                int far = 0; double farD = -1;
                for (int i = 1; i < k; i++)
                {
                    double d = Sq(x[loop[i]] - x[loop[0]]) + Sq(y[loop[i]] - y[loop[0]]);
                    if (d > farD) { farD = d; far = i; }
                }
                keep[far] = true;
                for (int i = 0; i < k; i++) if (tol[loop[i]] < 0) keep[i] = true;

                // Split the loop at the anchors, then simplify each piece (a stack instead of recursion, for long outlines)
                var anchors = Enumerable.Range(0, k).Where(i => keep[i]).ToList();
                var stack = new Stack<(int A, int B)>();
                for (int a = 0; a < anchors.Count; a++)
                {
                    int from = anchors[a], to = a + 1 < anchors.Count ? anchors[a + 1] : anchors[0] + k;
                    if (to - from > 1) stack.Push((from, to));
                }
                while (stack.Count > 0)
                {
                    var (a, b) = stack.Pop();
                    int pa = loop[a % k], pb = loop[b % k];
                    int worst = -1; double worstRatio = 1;
                    for (int i = a + 1; i < b; i++)
                    {
                        int p = loop[i % k];
                        double ratio = Stray(pa, pb, p, x, y, z) / Math.Max(tol[p], 1e-12);
                        if (ratio > worstRatio) { worstRatio = ratio; worst = i; }
                    }
                    if (worst < 0) continue; // every point between a and b is close enough to the line
                    keep[worst % k] = true;
                    if (worst - a > 1) stack.Push((a, worst));
                    if (b - worst > 1) stack.Push((worst, b));
                }
                for (int i = 0; i < k; i++)
                    if (keep[i] && tol[loop[i]] >= 0) { tol[loop[i]] = -1; kept++; }
                    else if (keep[i]) kept++;
            }
            return kept;
        }

        private static double Sq(double v) => v * v;

        /// <summary>How far point p strays from the line a-b: the larger of its distance in plan and its height difference.</summary>
        private static double Stray(int a, int b, int p, double[] x, double[] y, double[] z)
        {
            double dx = x[b] - x[a], dy = y[b] - y[a];
            double len2 = dx * dx + dy * dy;
            double t = len2 > 0 ? Math.Max(0, Math.Min(1, ((x[p] - x[a]) * dx + (y[p] - y[a]) * dy) / len2)) : 0;
            double plan = Math.Sqrt(Sq(x[a] + t * dx - x[p]) + Sq(y[a] + t * dy - y[p]));
            double height = Math.Abs(z[a] + t * (z[b] - z[a]) - z[p]);
            return Math.Max(plan, height);
        }

        /// <summary>
        /// The outline loops of the mesh as lists of vertex indexes, in order.  An edge is on the outline when only one face
        /// uses it; following such edges from vertex to vertex walks round each loop.
        /// </summary>
        private static List<List<int>> OutlineLoops(Mesh m)
        {
            // Count how many faces use each edge (an edge is a pair of vertex indexes, smaller first)
            var uses = new Dictionary<long, int>(m.Faces.Count * 2, new MixedLongComparer());
            long Key(int a, int b) => a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
            void Count(int a, int b) { long key = Key(a, b); uses[key] = uses.TryGetValue(key, out int c) ? c + 1 : 1; }
            foreach (var f in m.Faces)
            {
                Count(f.A, f.B); Count(f.B, f.C);
                if (f.IsQuad) { Count(f.C, f.D); Count(f.D, f.A); } else Count(f.C, f.A);
            }
            // Outline neighbors of each outline vertex
            var next = new Dictionary<int, List<int>>();
            foreach (var kv in uses)
            {
                if (kv.Value != 1) continue;
                int a = (int)(kv.Key >> 32), b = (int)(kv.Key & 0xffffffff);
                if (!next.TryGetValue(a, out var la)) next[a] = la = new List<int>(2);
                if (!next.TryGetValue(b, out var lb)) next[b] = lb = new List<int>(2);
                la.Add(b); lb.Add(a);
            }
            // Walk the loops
            var loops = new List<List<int>>();
            var done = new HashSet<int>();
            foreach (int start in next.Keys)
            {
                if (done.Contains(start)) continue;
                var loop = new List<int>();
                int prev = -1, cur = start;
                while (cur >= 0 && done.Add(cur))
                {
                    loop.Add(cur);
                    int step = -1;
                    foreach (int c in next[cur]) if (c != prev && !done.Contains(c)) { step = c; break; }
                    prev = cur; cur = step;
                }
                loops.Add(loop);
            }
            return loops;
        }

        /// <summary>
        /// Compares edge keys with a well-mixed hash.  .NET's own hash for a long combines its two halves with XOR, which for
        /// a grid's edges (vertex a with a+1, or with a+row length) gives the same few values again and again, so a
        /// dictionary of them slows to a crawl (a 2.5-million-point mesh never finished).
        /// </summary>
        private sealed class MixedLongComparer : IEqualityComparer<long>
        {
            public bool Equals(long a, long b) => a == b;
            public int GetHashCode(long v)
            {
                unchecked
                {
                    ulong h = (ulong)v * 0x9E3779B97F4A7C15UL; // spread the bits (Fibonacci hashing)
                    return (int)(h >> 32) ^ (int)h;
                }
            }
        }

        /// <summary>A quick mesh of the surface so far, only for drawing (no colors, no bay test).</summary>
        private static Mesh PreviewMesh(List<int> points, List<int> triangles, double[] x, double[] y, double[] z)
        {
            var mesh = new Mesh();
            mesh.Vertices.Capacity = points.Count;
            foreach (int p in points) mesh.Vertices.Add(x[p], y[p], z[p]);
            mesh.Faces.Capacity = triangles.Count / 3;
            for (int i = 0; i < triangles.Count; i += 3) mesh.Faces.AddFace(triangles[i], triangles[i + 1], triangles[i + 2]);
            mesh.Normals.ComputeNormals();
            return mesh;
        }

        /// <summary>
        /// The new mesh from the kept points and triangles.  The triangulation covers everything inside the outermost points
        /// (like a rubber band stretched round them), so it also fills bays and holes in the mesh's outline; triangles whose
        /// middle is not over the original mesh are left out.  Only triangles with at least two corners on the outline can
        /// span a bay or hole, so only those are tested (testing is slow: about 3 s for 700,000 triangles).
        /// Vertex colors and texture coordinates are carried over when the mesh has them.
        /// </summary>
        private static Mesh BuildMesh(Mesh m, List<int> points, List<int> triangles, double[] x, double[] y, bool[] onOutline, out int leftOut)
        {
            // A flat copy of the original, to test whether a spot is over the mesh (made only if a test is needed)
            Mesh flat = null; double size = 0;
            void MakeFlat()
            {
                flat = m.DuplicateMesh();
                for (int i = 0; i < flat.Vertices.Count; i++) { var v = flat.Vertices[i]; flat.Vertices.SetVertex(i, v.X, v.Y, 0); }
                size = flat.GetBoundingBox(false).Diagonal.Length;
            }

            var mesh = new Mesh();
            foreach (int p in points) mesh.Vertices.Add(m.Vertices[p]);
            if (m.VertexColors.Count == m.Vertices.Count) foreach (int p in points) mesh.VertexColors.Add(m.VertexColors[p]);
            if (m.TextureCoordinates.Count == m.Vertices.Count) foreach (int p in points) mesh.TextureCoordinates.Add(m.TextureCoordinates[p]);

            leftOut = 0;
            for (int i = 0; i < triangles.Count; i += 3)
            {
                int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
                int corners = (onOutline[points[a]] ? 1 : 0) + (onOutline[points[b]] ? 1 : 0) + (onOutline[points[c]] ? 1 : 0);
                if (corners < 2) { mesh.Faces.AddFace(a, b, c); continue; }
                var mid = new Point3d((x[points[a]] + x[points[b]] + x[points[c]]) / 3, (y[points[a]] + y[points[b]] + y[points[c]]) / 3, 0);
                if (flat == null) MakeFlat();
                var near = flat.ClosestPoint(mid);
                if (near.DistanceTo(mid) > size * 1e-7) { leftOut++; continue; }
                mesh.Faces.AddFace(a, b, c);
            }
            mesh.Normals.ComputeNormals();
            mesh.Compact();
            return mesh;
        }
    }
}
