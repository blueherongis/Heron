// The straight skeleton of an outline: the lines where the slopes meet if a roof goes up from all walls at the same pitch.
//
// Imagine that all walls move inward at the same speed.  Each corner draws a line as it moves.  A wall can shrink to nothing, and a corner that
// points inward can run into the wall across from it and split the outline in two.  When everything is gone, the lines are the skeleton.  They
// divide the outline into faces, one for each wall, and any point of a face is as far from its wall as the time it took to get there.
// So if that distance is used as the height, the faces are the slopes of a roof.
//
// The hard work is done by the code in the Briganti folder.  This class prepares the outline for it, puts the faces together, and checks them.
// A wrong skeleton is rare but possible, so nothing is taken on trust.  If the check fails, the outline is turned and tried again, because
// rounding then falls differently.  If it still fails there is no result, and it is up to the caller to say so.
//
// How to switch to another library:
// 1. Delete the Briganti folder, and the line with its LICENSE.txt in Heron.csproj.  Add the license of the new library there instead.
// 2. Rewrite Generate and FindFaces below, and the type that goes from one to the other.  No other file uses the Briganti code; keep it that way.
//    - Generate takes the outline and its holes (the outline first and counterclockwise, the holes clockwise, no point twice), and how far to
//      turn and nudge them.  It returns whatever the library makes.
//    - FindFaces takes the same outline and holes, that result, the turn, and how close two points have to be to count as one.  It returns a
//      face for each wall, with the number of its ring and wall, turned back to the original position.  Z is the distance to the wall.
//      Everything is in meters.
//    Both can throw an exception if they fail.  Make then goes on with the next try.
// 3. Leave IsRight as it is.  It checks every result without knowing which library made it.

using System;
using System.Collections.Generic;
using System.Linq;
using Heron.StraightSkeletons.Briganti;
using Rhino.Geometry;

namespace Heron.StraightSkeletons
{
    /// <summary>The part of the outline that belongs to one wall.</summary>
    internal sealed class SkeletonFace
    {
        /// <summary>The wall: which ring it is on, and the number of the corner where it starts.</summary>
        public int Ring, Wall;

        /// <summary>The corners, counterclockwise.  The first two are the ends of the wall.  Z is the distance from the wall.</summary>
        public List<Point3d> Points = new List<Point3d>();
    }

    internal sealed class StraightSkeleton
    {
        /// <summary>The outline and its holes as they were used: counterclockwise and clockwise, without corners that make no difference, at height 0.</summary>
        public List<List<Point3d>> Rings;

        public List<SkeletonFace> Faces;

        /// <summary>The largest distance from a wall.</summary>
        public double Height => Faces.Max(f => f.Points.Max(p => p.Z));

        /// <summary>The lines between the faces, each one once.  Z is the distance to the walls of its two faces.</summary>
        public List<(Point3d From, Point3d To)> Lines()
        {
            // A line belongs to two faces, so it is found twice.  The first side of a face is its wall, which is no line of the skeleton
            var lines = new HashSet<(Point3d, Point3d)>();
            foreach (var f in Faces)
                for (int i = 1; i < f.Points.Count; i++)
                {
                    Point3d a = f.Points[i], b = f.Points[(i + 1) % f.Points.Count];
                    lines.Add(a.CompareTo(b) < 0 ? (a, b) : (b, a));
                }
            return lines.ToList();
        }

        // In meters.  Corners closer together than Same, or less than that away from a straight wall, are left out.  It is also how far the result can be off
        private const double Same = 0.001;

        /// <summary>Makes the skeleton of an outline with holes.  Null if there is none that passes the check.</summary>
        /// <param name="rings">The outline first, then the holes.  Without the first corner again at the end.  The direction doesn't matter.</param>
        /// <param name="unitsPerMeter">The tolerances are meant for meters, so the outline is scaled to that and back.</param>
        public static StraightSkeleton Make(IEnumerable<IReadOnlyList<Point3d>> rings, double unitsPerMeter)
        {
            var given = rings.ToList();
            if (given.Count == 0 || given[0].Count < 3) return null;
            // Close to 0,0, because map coordinates are so large that there are hardly any decimals left
            var origin = given[0][0];
            var clean = new List<List<Point3d>>();
            foreach (var ring in given)
            {
                var one = Clean(ring.Select(p => new Point3d((p.X - origin.X) / unitsPerMeter, (p.Y - origin.Y) / unitsPerMeter, 0)));
                if (one.Count < 3) { if (clean.Count == 0) return null; continue; }
                // Outline counterclockwise, holes clockwise: the inside is always to the left of a wall
                if (SignedArea(one) > 0 != (clean.Count == 0)) one.Reverse();
                clean.Add(one);
            }

            Point3d Back(Point3d p) => new Point3d(p.X * unitsPerMeter + origin.X, p.Y * unitsPerMeter + origin.Y, p.Z * unitsPerMeter);
            foreach (var (degrees, nudge) in Tries)
            {
                Briganti.StraightSkeleton made;
                try { made = Generate(clean, degrees, nudge); }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { continue; }   // the generator stops with an error if it gets confused
                foreach (double weld in Welds)
                {
                    List<SkeletonFace> faces;
                    try { faces = FindFaces(clean, made, degrees, weld); }
                    catch (Exception ex) when (!(ex is OutOfMemoryException)) { continue; }
                    if (!IsRight(clean, faces)) continue;
                    foreach (var face in faces) face.Points = face.Points.Select(Back).ToList();
                    return new StraightSkeleton { Rings = clean.Select(r => r.Select(Back).ToList()).ToList(), Faces = faces };
                }
            }
            return null;
        }

        // The first try is as it is.  The later ones are turned, and most of them also move every corner by at most a hundredth of a millimeter, and first by
        // much less.  That helps with streets of the same width everywhere, because there everything happens at the same moment
        private static readonly (double Degrees, double Nudge)[] Tries =
        {
            (0, 0), (17.3, 0), (71, 0), (0, 1e-7), (133.3, 1e-7), (40, 1e-7), (155, 1e-7), (60, 1e-7), (200, 1e-7),
            (0, 1e-6), (5, 1e-6), (110, 1e-6), (251, 1e-6), (40, 1e-5), (5, 1e-5), (60, 1e-5), (110, 1e-5), (155, 1e-5), (200, 1e-5)
        };

        // Where many lines meet, such as in the middle of a circle, the generator leaves several points very close together.  Those closer than this become one.
        // What works best depends on the shape, so each position is tried with three distances
        private static readonly double[] Welds = { 0.0005, 0.000001, 0.005 };

        /// <summary>Leaves out repeated corners, corners on a straight wall, and spikes without any width.</summary>
        private static List<Point3d> Clean(IEnumerable<Point3d> ring)
        {
            var r = ring.ToList();
            for (bool again = true; again && r.Count >= 3;)
            {
                again = false;
                for (int i = 0; i < r.Count && r.Count >= 3; i++)
                {
                    Point3d before = r[(i + r.Count - 1) % r.Count], here = r[i], after = r[(i + 1) % r.Count];
                    if (before.DistanceTo(here) > Same && before.DistanceTo(after) > Same && Math.Abs(FromWall(here, before, after)) > Same) continue;
                    r.RemoveAt(i--);
                    again = true;
                }
            }
            return r;
        }

        private static double SignedArea(IReadOnlyList<Point3d> r)
        {
            double sum = 0;
            for (int i = 1; i + 1 < r.Count; i++) sum += Cross(r[0], r[i], r[i + 1]);
            return sum / 2;
        }

        private static double Cross(Point3d a, Point3d b, Point3d c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

        private static double Flat(Point3d a, Point3d b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

        /// <summary>How far a point is to the left of the line from a to b.</summary>
        private static double FromWall(Point3d p, Point3d a, Point3d b) => Cross(a, b, p) / Flat(a, b);

        /// <summary>Runs the generator on the turned outline.</summary>
        private static Briganti.StraightSkeleton Generate(List<List<Point3d>> rings, double degrees, double nudge)
        {
            double cos = Math.Cos(degrees * Math.PI / 180), sin = Math.Sin(degrees * Math.PI / 180);
            var random = new Random((int)degrees);   // the same numbers every time, so the result is the same every time too
            double Off() => nudge == 0 ? 0 : nudge * (2 * random.NextDouble() - 1);
            // It wants the outline clockwise and the holes counterclockwise.  Swapping X and Y does that
            double2[] Turned(List<Point3d> ring) => ring.Select(p => new double2(p.X * sin + p.Y * cos + Off(), p.X * cos - p.Y * sin + Off())).ToArray();
            return new StraightSkeletonGenerator(new PolygonWithHoles(Turned(rings[0]), rings.Skip(1).Select(Turned).ToList()), 1e12, false).Generate();
        }

        /// <summary>Joins points of the generator that are the same, and follows its lines around each face.  Gives the faces in the original position.</summary>
        private static List<SkeletonFace> FindFaces(List<List<Point3d>> rings, Briganti.StraightSkeleton made, double degrees, double weld)
        {
            double cos = Math.Cos(degrees * Math.PI / 180), sin = Math.Sin(degrees * Math.PI / 180);
            // Its first points are the corners of the outline.  Those keep their exact place
            var points = rings.SelectMany(r => r).ToList();
            int corners = points.Count;
            for (int i = corners; i < made.nVertices; i++)
            {
                double x = made.vertices[i].y, y = made.vertices[i].x;
                points.Add(new Point3d(x * cos + y * sin, y * cos - x * sin, made.vertexTimes[i]));
            }
            // One place, one point.  A row of points that are each close to the next one all become the same point, in the middle of them
            var same = Enumerable.Range(0, points.Count).ToArray();
            int First(int i) { while (same[i] != i) i = same[i]; return i; }
            for (int i = corners; i < points.Count; i++)
                for (int j = corners; j < i; j++)
                    if (points[i].DistanceTo(points[j]) <= weld) same[Math.Max(First(i), First(j))] = Math.Min(First(i), First(j));
            for (int i = corners; i < points.Count; i++) same[i] = First(i);
            foreach (var group in Enumerable.Range(corners, points.Count - corners).GroupBy(i => same[i]).Where(g => g.Count() > 1).ToList())
                points[group.Key] = new Point3d(group.Average(i => points[i].X), group.Average(i => points[i].Y), group.Average(i => points[i].Z));
            // The corners of the outline never move, so a point next to one becomes that corner
            for (int i = corners; i < points.Count; i++)
                for (int j = 0; j < corners && same[i] >= corners; j++)
                    if (points[same[i]].DistanceTo(points[j]) <= weld) same[i] = j;

            // For each point, the points it is connected to, sorted by direction
            var next = new Dictionary<int, List<(double Angle, int To)>>();
            void Connect(int a, int b)
            {
                if (a == b) return;
                if (!next.TryGetValue(a, out var list)) next.Add(a, list = new List<(double, int)>());
                if (!list.Any(l => l.To == b)) list.Add((Math.Atan2(points[b].Y - points[a].Y, points[b].X - points[a].X), b));
            }
            var walls = new List<(int A, int B, int Ring, int Wall)>();
            int first = 0;
            for (int r = 0; r < rings.Count; first += rings[r].Count, r++)
                for (int i = 0; i < rings[r].Count; i++) walls.Add((first + i, first + (i + 1) % rings[r].Count, r, i));
            foreach (var w in walls) { Connect(w.A, w.B); Connect(w.B, w.A); }
            for (int i = corners; i < made.nEdges; i++)   // here too, the first ones are the walls
            {
                int a = same[made.edges[i].prevVertexIndex], b = same[made.edges[i].nextVertexIndex];
                Connect(a, b); Connect(b, a);
            }
            foreach (var list in next.Values) list.Sort();

            // From each wall, always take the sharpest turn to the left.  That goes around its face and ends where it started
            var faces = new List<SkeletonFace>();
            foreach (var w in walls)
            {
                var face = new SkeletonFace { Ring = w.Ring, Wall = w.Wall };
                int from = w.A, at = w.B;
                do
                {
                    face.Points.Add(points[from]);
                    if (face.Points.Count > points.Count * 2) throw new InvalidOperationException("The lines of a face don't close.");
                    var list = next[at];
                    int back = list.FindIndex(l => l.To == from), to = list[(back + list.Count - 1) % list.Count].To;
                    from = at; at = to;
                } while (from != w.A || at != w.B);
                faces.Add(face);
            }
            return faces;
        }

        /// <summary>
        /// Checks the faces without knowing how they were made.  Each point must be as far from the wall of its face as it says.  No two lines may cross,
        /// and the areas of the faces must add up to that of the outline.  Then the faces cover the outline without gaps and without overlaps.
        /// </summary>
        private static bool IsRight(List<List<Point3d>> rings, List<SkeletonFace> faces)
        {
            double around = 0, area = rings.Sum(SignedArea), sum = 0;
            var lines = new HashSet<(Point3d, Point3d)>();
            foreach (var face in faces)
            {
                var p = face.Points;
                around += Flat(p[0], p[1]);
                double one = SignedArea(p);
                if (p.Count < 3 || !(one > 0) || p.Distinct().Count() != p.Count) return false;
                sum += one;
                for (int i = 0; i < p.Count; i++)
                {
                    if (!(p[i].Z >= -Same) || !(Math.Abs(FromWall(p[i], p[0], p[1]) - p[i].Z) <= Same)) return false;
                    Point3d q = p[(i + 1) % p.Count];
                    lines.Add(p[i].CompareTo(q) < 0 ? (p[i], q) : (q, p[i]));
                }
            }
            if (!(Math.Abs(sum - area) <= 0.00002 * around + 1e-9)) return false;

            // Sorted by their left end, a line only has to be compared with those that start before it ends
            var sorted = lines.Select(l => (A: l.Item1, B: l.Item2)).OrderBy(l => l.A.X).ToList();
            for (int i = 0; i < sorted.Count; i++)
                for (int j = i + 1; j < sorted.Count && sorted[j].A.X <= sorted[i].B.X; j++)
                    if (Crosses(sorted[i].A, sorted[i].B, sorted[j].A, sorted[j].B)) return false;
            return true;
        }

        /// <summary>True if two lines cross.  Lines that only meet at an end, or almost, don't count.</summary>
        private static bool Crosses(Point3d a, Point3d b, Point3d c, Point3d d)
        {
            if (a == c || a == d || b == c || b == d) return false;
            if (Math.Max(a.Y, b.Y) < Math.Min(c.Y, d.Y) || Math.Max(c.Y, d.Y) < Math.Min(a.Y, b.Y)) return false;
            double Side(Point3d p, Point3d q, Point3d r) { double s = Cross(p, q, r) / Math.Max(Flat(p, q), 1e-12); return Math.Abs(s) < 1e-7 ? 0 : s; }
            return Side(a, b, c) * Side(a, b, d) < 0 && Side(c, d, a) * Side(c, d, b) < 0;
        }
    }
}
