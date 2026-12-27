// Terrain simplification by greedy insertion: the method of Garland and Heckbert, "Fast Polygonal Approximation of Terrains
// and Height Fields" (1995), used by Decimate Topography.
//
// The idea in one paragraph: start with a surface that has almost no points (just the outline of the terrain), then keep
// adding back the one original point that the current surface misses by the most (measured straight up and down), until
// every original point is close enough.  Ridges, banks and breaks of slope are where a coarse surface misses the most, so
// they come back first; flat ground needs few points and ends up as large triangles.  The surface is always a Delaunay
// triangulation of the points added so far (the triangulation with the "fattest" triangles), so the result has no slivers.
//
// "Close enough" can differ from point to point: each point has its own tolerance.  A tolerance below zero means "always
// keep" (points inside keep regions, and the terrain's outline).  Decimate Topography makes the tolerance grow with
// distance from the keep regions, so detail fades out smoothly.
//
// Algorithms used, by name (look them up to read more):
// - Greedy insertion (Garland and Heckbert 1995): the overall method, worst point first.
// - Delaunay triangulation, built incrementally with the Bowyer-Watson algorithm (Bowyer 1981, Watson 1981).
// - The in-circle and orientation predicates (as in Guibas and Stolfi 1985): the two geometric tests everything rests on.
// - Barycentric interpolation: the height of a triangle's plane at a point.
// - A binary-heap priority queue with lazy deletion: always the worst triangle next.
// - Fisher-Yates shuffle: the random order the kept points go in (randomized incremental construction).
// - Grid sampling: the seed points.
//
// How it is built (the walkthrough in docs/decimate-walkthrough.md goes through each part):
// - Triangles live in plain arrays (three corners and three neighbors each), reused when they are removed.
// - Every original point not yet added belongs to exactly one triangle: the one it lies in.  Each triangle keeps a list of
//   its points (a linked list through the _next array), so finding the worst point of a triangle needs no searching.
// - Adding a point (Insert) uses the Bowyer-Watson method: remove the triangles whose circumcircle holds the new point (the
//   "cavity"), then fill the hole with a fan of triangles around the new point.  The points of the removed triangles are
//   handed to the new ones.
// - A priority queue holds each triangle's worst point, so the next point to add is always at the front.
//
// No Rhino document is used here, so it can run in the background.

using System;
using System.Collections.Generic;
using System.Threading;

namespace Heron.Topography
{
    internal sealed class TerrainSimplifier
    {
        // ---- Points: the original ones (0 .. n-1), then four corners of a big rectangle around them (n .. n+3) ----

        private readonly int _n;            // number of original points
        private readonly double[] _x, _y, _z; // coordinates, moved so the middle of the terrain is at 0,0 (more precise sums)
        private readonly double[] _tol;     // each point's tolerance; below zero = always keep
        private readonly int[] _owner;      // the triangle a point lies in, or -1 once it is added (or dropped as a duplicate)
        private readonly int[] _next;       // the next point in the same triangle's list, or -1
        private readonly bool[] _added;     // true for points that are corners of the surface

        // ---- Triangles: corners counter-clockwise, and the neighbor across from each corner (-1 at the edge) ----

        private int[] _v = new int[0];      // corners: _v[3t], _v[3t+1], _v[3t+2]
        private int[] _nb = new int[0];     // neighbors: _nb[3t+k] is across from corner _v[3t+k]
        private int[] _head = new int[0];   // first point of the triangle's list, or -1
        private int[] _version = new int[0];// changes each time a slot is reused, so old queue entries can be told apart
        private bool[] _alive = new bool[0];
        private int[] _bestPoint = new int[0];
        private double[] _bestRatio = new double[0];
        private int _triCount;
        private readonly Stack<int> _free = new Stack<int>();

        /// <summary>
        /// The worst point of each triangle, worst first (the priority is minus its error ÷ tolerance).  A binary heap with lazy
        /// deletion: entries are never removed when a triangle changes; a stale one (wrong version) is skipped when it comes out.
        /// </summary>
        private readonly PriorityQueue<(int Tri, int Version), double> _queue = new PriorityQueue<(int, int), double>();

        /// <summary>Number of original points that are corners of the surface.</summary>
        public int AddedCount { get; private set; }

        /// <summary>Points dropped because another point is at the same spot (seen from above).</summary>
        public int Duplicates { get; private set; }

        /// <summary>
        /// Sets up the simplifier.  x, y, z are the original points; tol is each point's tolerance (how far, up or down, the
        /// surface may miss it), below zero to always keep it.
        /// </summary>
        public TerrainSimplifier(double[] x, double[] y, double[] z, double[] tol)
        {
            _n = x.Length;
            _x = new double[_n + 4]; _y = new double[_n + 4]; _z = new double[_n + 4];
            _tol = tol;
            _owner = new int[_n];
            _next = new int[_n];
            _added = new bool[_n + 4];

            // Move the points so the middle of the terrain is at 0,0: the in-circle test multiplies coordinates together,
            // and smaller numbers keep more of their digits (projected coordinates can be in the millions).
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            for (int i = 0; i < _n; i++)
            {
                minX = Math.Min(minX, x[i]); maxX = Math.Max(maxX, x[i]);
                minY = Math.Min(minY, y[i]); maxY = Math.Max(maxY, y[i]);
            }
            double cx = 0.5 * (minX + maxX), cy = 0.5 * (minY + maxY);
            for (int i = 0; i < _n; i++) { _x[i] = x[i] - cx; _y[i] = y[i] - cy; _z[i] = z[i]; }
            OffsetX = cx; OffsetY = cy;

            // Four extra corners well outside the terrain, so the first two triangles hold every point.  They are not part
            // of the result: triangles that use them are left out at the end.
            double size = Math.Max(Math.Max(maxX - minX, maxY - minY), 1e-9);
            double r = 2 * size;
            int a = _n, b = _n + 1, c = _n + 2, d = _n + 3;
            _x[a] = -r; _y[a] = -r; _x[b] = r; _y[b] = -r; _x[c] = r; _y[c] = r; _x[d] = -r; _y[d] = r;
            for (int i = _n; i < _n + 4; i++) _added[i] = true;

            int t0 = NewTriangle(a, b, c), t1 = NewTriangle(a, c, d);
            // t0 = (a, b, c): across from a is nothing, across from b is t1 (edge c-a), across from c is nothing
            _nb[3 * t0 + 1] = t1;
            // t1 = (a, c, d): across from d is t0 (edge a-c)
            _nb[3 * t1 + 2] = t0;

            // Every point starts in whichever of the two triangles it lies in.
            for (int i = 0; i < _n; i++)
            {
                int t = Orient(a, c, i) > 0 ? t1 : t0; // left of the diagonal a→c is the upper left triangle, t1
                _owner[i] = t; _next[i] = _head[t]; _head[t] = i;
            }
            Rank(t0); Rank(t1);
        }

        /// <summary>The shift that was taken off the x and y coordinates (added back by the caller for the result).</summary>
        public double OffsetX { get; }
        public double OffsetY { get; }

        /// <summary>
        /// Builds the surface: first every point that must be kept (tolerance below zero), in a shuffled order (Delaunay
        /// insertion is fastest in random order), then the worst point, again and again, until all points are within their
        /// tolerance.  progress is called now and then with the number of points added; cancel stops the work.
        /// </summary>
        public void Run(Action<int> progress, CancellationToken cancel)
        {
            // 1. Points to keep, in shuffled order, together with a light, even scatter of "seed" points (see Seeds).
            var keep = new List<int>();
            for (int i = 0; i < _n; i++) if (_tol[i] < 0) keep.Add(i);
            keep.AddRange(Seeds());
            // Fisher-Yates shuffle, with a fixed seed so the same input gives the same result.  Randomized incremental
            // construction: Delaunay triangulations build in about n log n steps in random order, much slower in grid order.
            var rnd = new Random(1);
            for (int i = keep.Count - 1; i > 0; i--) { int j = rnd.Next(i + 1); (keep[i], keep[j]) = (keep[j], keep[i]); }
            foreach (int p in keep)
            {
                if (_owner[p] >= 0) Insert(p);
                if ((AddedCount & 4095) == 0) { cancel.ThrowIfCancellationRequested(); progress?.Invoke(AddedCount); }
            }

            // 2. The worst point first, until none is worse than its tolerance
            while (_queue.TryDequeue(out var entry, out double priority))
            {
                if (!_alive[entry.Tri] || _version[entry.Tri] != entry.Version) continue; // an old entry: the triangle has changed
                if (-priority <= 1) break;                                               // the worst point is within tolerance
                Insert(_bestPoint[entry.Tri]);
                if ((AddedCount & 4095) == 0) { cancel.ThrowIfCancellationRequested(); progress?.Invoke(AddedCount); }
            }
            progress?.Invoke(AddedCount);
        }

        /// <summary>Number of seed points the user can set; by default about one point in every 2,000 (at least 16).</summary>
        public int SeedCount { get; set; } = -1;

        /// <summary>
        /// Seed points: one original point in each cell of a coarse grid laid over the terrain.  Without them, the first
        /// triangles between the outline and the keep regions are long slivers that each hold a large share of the points,
        /// and adding a point there means sorting through hundreds of thousands of points again (a million-point terrain
        /// took 9 s instead of about 1 s).  With them, every triangle starts small.  The price: these few points are
        /// always kept, so even flat ground has a point about every grid cell.
        /// </summary>
        private List<int> Seeds()
        {
            int count = SeedCount >= 0 ? SeedCount : Math.Max(16, _n / 2000);
            var seeds = new List<int>();
            if (count == 0 || _n == 0) return seeds;
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            for (int i = 0; i < _n; i++)
            {
                minX = Math.Min(minX, _x[i]); maxX = Math.Max(maxX, _x[i]);
                minY = Math.Min(minY, _y[i]); maxY = Math.Max(maxY, _y[i]);
            }
            double w = Math.Max(maxX - minX, 1e-9), h = Math.Max(maxY - minY, 1e-9);
            // Square cells, count of them over the bounding box
            double cell = Math.Sqrt(w * h / count);
            int cols = Math.Max(1, (int)Math.Ceiling(w / cell)), rows = Math.Max(1, (int)Math.Ceiling(h / cell));
            // For each cell, the point nearest its middle
            var best = new int[cols * rows];
            var bestD = new double[cols * rows];
            for (int c = 0; c < best.Length; c++) { best[c] = -1; bestD[c] = double.MaxValue; }
            for (int i = 0; i < _n; i++)
            {
                if (_tol[i] < 0) continue; // already kept
                int cx = Math.Min(cols - 1, (int)((_x[i] - minX) / cell)), cy = Math.Min(rows - 1, (int)((_y[i] - minY) / cell));
                double mx = minX + (cx + 0.5) * cell, my = minY + (cy + 0.5) * cell;
                double d = (_x[i] - mx) * (_x[i] - mx) + (_y[i] - my) * (_y[i] - my);
                int k = cy * cols + cx;
                if (d < bestD[k]) { bestD[k] = d; best[k] = i; }
            }
            foreach (int i in best) if (i >= 0) seeds.Add(i);
            return seeds;
        }

        /// <summary>
        /// The result: the points added (original index of each) and the triangles between them (three indexes into that
        /// list per triangle, counter-clockwise seen from above).  Triangles that use the four extra corners are left out.
        /// </summary>
        public void Result(out List<int> points, out List<int> triangles)
        {
            points = new List<int>(AddedCount);
            var index = new int[_n];
            for (int i = 0; i < _n; i++) index[i] = -1;
            for (int i = 0; i < _n; i++) if (_added[i]) { index[i] = points.Count; points.Add(i); }
            triangles = new List<int>();
            for (int t = 0; t < _triCount; t++)
            {
                if (!_alive[t]) continue;
                int a = _v[3 * t], b = _v[3 * t + 1], c = _v[3 * t + 2];
                if (a >= _n || b >= _n || c >= _n) continue;
                triangles.Add(index[a]); triangles.Add(index[b]); triangles.Add(index[c]);
            }
        }


        /// <summary>The largest vertical miss left among the points not added (in the units of z).</summary>
        public double LargestError() { Errors(out double largest, out _); return largest; }

        /// <summary>
        /// The largest vertical miss among the points not added, and the average miss over all original points (points that
        /// were added count as 0, since the surface goes through them).
        /// </summary>
        public void Errors(out double largest, out double average)
        {
            double worst = 0, sum = 0;
            for (int t = 0; t < _triCount; t++)
            {
                if (!_alive[t]) continue;
                for (int p = _head[t]; p >= 0; p = _next[p]) { double e = Math.Abs(Error(t, p)); sum += e; if (e > worst) worst = e; }
            }
            largest = worst;
            average = _n > 0 ? sum / _n : 0;
        }

        // ---- Adding one point (Bowyer-Watson) ----

        // Reused lists, so adding a point makes no garbage
        private readonly List<int> _cavity = new List<int>();
        private readonly List<int> _stack = new List<int>();
        private readonly List<(int A, int B, int Outside)> _rim = new List<(int, int, int)>();
        private readonly List<int> _fan = new List<int>();
        private readonly Dictionary<int, int> _startsAt = new Dictionary<int, int>(); // rim corner → fan triangle starting there
        private readonly Dictionary<int, int> _endsAt = new Dictionary<int, int>();   // rim corner → fan triangle ending there
        private int[] _mark = new int[0];   // _mark[t] == _stamp: t is in this cavity
        private int _stamp;

        private void Insert(int p)
        {
            int t0 = _owner[p];
            RemoveFromList(t0, p);

            // A point at the same spot (seen from above) as a corner of its triangle can't be added: drop it.
            for (int k = 0; k < 3; k++)
            {
                int q = _v[3 * t0 + k];
                if (Math.Abs(_x[q] - _x[p]) + Math.Abs(_y[q] - _y[p]) < 1e-9) { Drop(p, t0); return; }
            }

            // 1. The cavity: the triangle holding p, then outward through every neighbor whose circumcircle holds p.
            //    (A point right on an edge is inside the circle of the triangle on the other side too, so that one is
            //    taken as well.)
            _stamp++;
            _cavity.Clear(); _stack.Clear();
            Mark(t0); _stack.Add(t0);
            while (_stack.Count > 0)
            {
                int t = _stack[_stack.Count - 1]; _stack.RemoveAt(_stack.Count - 1);
                _cavity.Add(t);
                for (int k = 0; k < 3; k++)
                {
                    int nb = _nb[3 * t + k];
                    if (nb < 0 || _mark[nb] == _stamp) continue;
                    if (InCircle(nb, p) > 0) { Mark(nb); _stack.Add(nb); }
                }
            }

            // 2. Make sure p can "see" every edge of the cavity's rim (it must be star-shaped around p, or the new
            //    triangles would overlap).  Rounding can break this on regular grids, where many points lie on one circle;
            //    then the triangle behind the bad edge is put back, and the check runs again.
            while (true)
            {
                _rim.Clear();
                int bad = -1;
                foreach (int t in _cavity)
                {
                    if (_mark[t] != _stamp) continue;
                    for (int k = 0; k < 3; k++)
                    {
                        int nb = _nb[3 * t + k];
                        if (nb >= 0 && _mark[nb] == _stamp) continue;
                        int a = _v[3 * t + (k + 1) % 3], b = _v[3 * t + (k + 2) % 3];
                        if (Orient(a, b, p) <= 0 && t != t0) { bad = t; break; }
                        _rim.Add((a, b, nb));
                    }
                    if (bad >= 0) break;
                }
                if (bad < 0) break;
                _mark[bad] = 0;
                // Keep only what is still joined to t0
                KeepConnected(t0);
            }

            // A rim edge that p lies on (only possible in a broken case) would make a flat triangle: give up on p.
            foreach (var e in _rim)
                if (Orient(e.A, e.B, p) <= 0) { Drop(p, t0); return; }

            // 3. Fill the hole with a fan of triangles from p to each rim edge.
            _fan.Clear(); _startsAt.Clear(); _endsAt.Clear();
            foreach (var e in _rim)
            {
                int t = NewTriangle(e.A, e.B, p);           // corners a, b, p: across from p is the old outside neighbor
                _nb[3 * t + 2] = e.Outside;
                if (e.Outside >= 0)
                    for (int k = 0; k < 3; k++)
                    {
                        int o = _nb[3 * e.Outside + k];
                        if (o >= 0 && _mark[o] == _stamp && SharesEdge(e.Outside, k, e.A, e.B)) { _nb[3 * e.Outside + k] = t; break; }
                    }
                _startsAt[e.A] = t; _endsAt[e.B] = t;
                _fan.Add(t);
            }
            foreach (int t in _fan)
            {
                int a = _v[3 * t], b = _v[3 * t + 1];
                _nb[3 * t] = _startsAt[b];      // across from a is edge b-p: the fan triangle that starts at b
                _nb[3 * t + 1] = _endsAt[a];    // across from b is edge p-a: the fan triangle that ends at a
            }

            // 4. Hand the points of the removed triangles to the new ones, and free the old slots.
            _added[p] = true; _owner[p] = -1; AddedCount++;
            foreach (int t in _cavity)
            {
                if (_mark[t] != _stamp) continue;
                int q = _head[t];
                while (q >= 0)
                {
                    int following = _next[q];
                    int into = FanTriangleHolding(q);
                    _owner[q] = into; _next[q] = _head[into]; _head[into] = q;
                    q = following;
                }
                _head[t] = -1;
                _alive[t] = false; _free.Push(t);
            }

            // 5. Each new triangle's worst point goes in the queue.
            foreach (int t in _fan) Rank(t);
        }

        /// <summary>After a triangle is taken out of the cavity, keeps only the triangles still joined to t0.</summary>
        private void KeepConnected(int t0)
        {
            int keepStamp = _stamp + 1;
            _stack.Clear(); _stack.Add(t0); _mark[t0] = keepStamp;
            var kept = new List<int>();
            while (_stack.Count > 0)
            {
                int t = _stack[_stack.Count - 1]; _stack.RemoveAt(_stack.Count - 1);
                kept.Add(t);
                for (int k = 0; k < 3; k++)
                {
                    int nb = _nb[3 * t + k];
                    if (nb >= 0 && _mark[nb] == _stamp) { _mark[nb] = keepStamp; _stack.Add(nb); }
                }
            }
            // Anything not reached is no longer in the cavity
            foreach (int t in _cavity) if (_mark[t] == _stamp) _mark[t] = 0;
            _stamp = keepStamp;
            _cavity.Clear(); _cavity.AddRange(kept);
        }

        /// <summary>True if corner k's opposite edge of triangle t is a-b (either way round).</summary>
        private bool SharesEdge(int t, int k, int a, int b)
        {
            int u = _v[3 * t + (k + 1) % 3], w = _v[3 * t + (k + 2) % 3];
            return (u == a && w == b) || (u == b && w == a);
        }

        /// <summary>The new fan triangle a point lies in.  On rounding trouble, the one it is least outside of.</summary>
        private int FanTriangleHolding(int q)
        {
            int best = _fan[0]; double bestScore = double.MinValue;
            foreach (int t in _fan)
            {
                int a = _v[3 * t], b = _v[3 * t + 1], c = _v[3 * t + 2];
                double s = Math.Min(Orient(a, b, q), Math.Min(Orient(b, c, q), Orient(c, a, q)));
                if (s >= 0) return t;
                if (s > bestScore) { bestScore = s; best = t; }
            }
            return best;
        }

        private void RemoveFromList(int t, int p)
        {
            if (_head[t] == p) { _head[t] = _next[p]; return; }
            for (int q = _head[t]; q >= 0; q = _next[q])
                if (_next[q] == p) { _next[q] = _next[p]; return; }
        }

        /// <summary>Leaves out a point that can't be added (it is at the same spot as another), and re-ranks its triangle.</summary>
        private void Drop(int p, int t)
        {
            _owner[p] = -1; _next[p] = -1; Duplicates++;
            Rank(t);
        }

        private void Mark(int t)
        {
            if (_mark.Length < _alive.Length) Array.Resize(ref _mark, _alive.Length);
            _mark[t] = _stamp;
        }

        // ---- Triangles ----

        private int NewTriangle(int a, int b, int c)
        {
            int t;
            if (_free.Count > 0) t = _free.Pop();
            else
            {
                t = _triCount++;
                if (t >= _alive.Length) Grow(Math.Max(1024, _alive.Length * 2));
            }
            _v[3 * t] = a; _v[3 * t + 1] = b; _v[3 * t + 2] = c;
            _nb[3 * t] = _nb[3 * t + 1] = _nb[3 * t + 2] = -1;
            _head[t] = -1; _alive[t] = true; _version[t]++;
            _bestPoint[t] = -1; _bestRatio[t] = 0;
            return t;
        }

        private void Grow(int size)
        {
            Array.Resize(ref _v, 3 * size); Array.Resize(ref _nb, 3 * size);
            Array.Resize(ref _head, size); Array.Resize(ref _version, size); Array.Resize(ref _alive, size);
            Array.Resize(ref _bestPoint, size); Array.Resize(ref _bestRatio, size); Array.Resize(ref _mark, size);
        }

        /// <summary>
        /// Finds a triangle's worst point: the one whose miss is largest compared with its own tolerance (error ÷ tolerance),
        /// and puts the triangle in the queue if that is over 1.  A point in a triangle with an extra corner always counts
        /// as over (the surface there isn't real).
        /// </summary>
        private void Rank(int t)
        {
            int best = -1; double worst = 0;
            bool fake = _v[3 * t] >= _n || _v[3 * t + 1] >= _n || _v[3 * t + 2] >= _n;
            for (int p = _head[t]; p >= 0; p = _next[p])
            {
                double ratio;
                if (fake || _tol[p] < 0) ratio = double.MaxValue;
                else
                {
                    double e = Math.Abs(Error(t, p));
                    ratio = _tol[p] > 0 ? e / _tol[p] : (e > 1e-12 ? double.MaxValue : 0);
                }
                if (ratio > worst) { worst = ratio; best = p; }
            }
            _bestPoint[t] = best; _bestRatio[t] = worst;
            _version[t]++;
            if (best >= 0 && worst > 1) _queue.Enqueue((t, _version[t]), -worst);
        }

        /// <summary>How far the triangle's flat surface is from point p, straight up or down (positive: p is above).</summary>
        private double Error(int t, int p)
        {
            int a = _v[3 * t], b = _v[3 * t + 1], c = _v[3 * t + 2];
            // Barycentric interpolation: the height of the plane through a, b, c at p's x and y, from the weights of the three
            // corners (each is the area of the triangle opposite it, made with p, divided by the whole triangle's area)
            double d = Orient(a, b, c);
            if (Math.Abs(d) < 1e-300) return 0;
            double wa = Orient(b, c, p) / d, wb = Orient(c, a, p) / d, wc = 1 - wa - wb;
            return _z[p] - (wa * _z[a] + wb * _z[b] + wc * _z[c]);
        }

        // ---- The two geometric tests ----

        /// <summary>
        /// The orientation predicate: twice the signed area of a-b-c seen from above (a 2 x 2 determinant, or cross product),
        /// positive if counter-clockwise (c left of a→b).
        /// </summary>
        private double Orient(int a, int b, int c)
        {
            return (_x[b] - _x[a]) * (_y[c] - _y[a]) - (_y[b] - _y[a]) * (_x[c] - _x[a]);
        }

        /// <summary>
        /// The in-circle predicate (the Delaunay test): positive if p is inside the circle through triangle t's corners.  It is
        /// the sign of a 3 x 3 determinant of the corners' positions relative to p, each with its squared distance from p.
        /// </summary>
        private double InCircle(int t, int p)
        {
            int a = _v[3 * t], b = _v[3 * t + 1], c = _v[3 * t + 2];
            double adx = _x[a] - _x[p], ady = _y[a] - _y[p];
            double bdx = _x[b] - _x[p], bdy = _y[b] - _y[p];
            double cdx = _x[c] - _x[p], cdy = _y[c] - _y[p];
            double ad = adx * adx + ady * ady, bd = bdx * bdx + bdy * bdy, cd = cdx * cdx + cdy * cdy;
            return adx * (bdy * cd - bd * cdy) - ady * (bdx * cd - bd * cdx) + ad * (bdx * cdy - bdy * cdx);
        }
    }
}
