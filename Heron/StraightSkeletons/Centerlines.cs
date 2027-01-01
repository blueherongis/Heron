// The line through the middle of a long shape, such as a road or a river.
//
// 1. Start with the ridge lines of the straight skeleton: its lines that don't touch a corner of the outline.  They run along the middle, as the ridge
//    of a roof does.  The other lines only go into the corners.  A square or a circle has no ridge, so there all lines are used.
// 2. Cut off dead ends that are short for the width of the shape at the place where they start.  A bend or a dent in the edge makes such a
//    short ridge.  A side road is longer than the main road is wide, so it stays.
// 3. Do that again until nothing changes, because a branch can have branches of its own.
// 4. The ends stop about half the width before the end of the road.  Make them longer, straight on, up to the edge.
// Known limit: a very thin slit in the outline pushes the lines of a straight skeleton far to the side, sometimes close to a wall.
// If the skeleton can't be made, see CenterlinesBackup.cs.
// Both the ridge lines and the trimming are ideas of Brian Washburn.  The trimming comes from the road centerlines on the McNeel forum:
// https://discourse.mcneel.com/t/road-design-in-grasshopper/189728

using System;
using System.Collections.Generic;
using System.Linq;
using Rhino.Geometry;

namespace Heron.StraightSkeletons
{
    internal sealed partial class Centerlines
    {
        private readonly List<Point3d> _points = new List<Point3d>();          // Z is the distance from the edge: half the width
        private readonly List<HashSet<int>> _next = new List<HashSet<int>>();  // the points each point is connected to
        private readonly List<List<Point3d>> _rings;

        private Centerlines(IEnumerable<IReadOnlyList<Point3d>> rings) { _rings = rings.Select(r => r.Select(p => new Point3d(p.X, p.Y, 0)).ToList()).ToList(); }

        private int Add(Point3d p) { _points.Add(p); _next.Add(new HashSet<int>()); return _points.Count - 1; }

        private void Connect(int a, int b) { if (a != b) { _next[a].Add(b); _next[b].Add(a); } }

        private void Cut(int a, int b) { _next[a].Remove(b); _next[b].Remove(a); }

        /// <summary>The network of the ridge lines of a skeleton, or of all its lines.</summary>
        /// <param name="all">True to keep the lines into the corners too.</param>
        public static Centerlines From(StraightSkeleton skeleton, bool all)
        {
            var lines = new Centerlines(skeleton.Rings);
            var given = skeleton.Lines();
            // The corners of the outline are the only points at height 0
            var ridges = given.Where(l => l.From.Z > 0 && l.To.Z > 0).ToList();
            var numbers = new Dictionary<Point3d, int>();   // lines that meet have exactly the same point there
            int Number(Point3d p) { if (!numbers.TryGetValue(p, out int n)) numbers.Add(p, n = lines.Add(p)); return n; }
            foreach (var (from, to) in all || ridges.Count == 0 ? given : ridges) lines.Connect(Number(from), Number(to));
            return lines;
        }

        /// <summary>Trims the network, and gives what is left as lines that go from junction to junction.  Z is half the width at each point.</summary>
        /// <param name="trim">Dead ends shorter than this many times the width are cut off.  0 keeps everything.</param>
        public List<Polyline> Make(double trim)
        {
            for (int round = 0; round < 100 && trim > 0; round++)
            {
                var branches = Branches();
                // Dead ends that are too short, compared with the width where they start
                var small = branches.Where(b => _next[b[0]].Count > 2 && _next[b[b.Count - 1]].Count == 1 && Length(b) + _points[b[b.Count - 1]].Z < trim * 2 * _points[b[0]].Z).ToList();
                if (small.Count == 0) break;
                // Something always has to stay.  If all branches of a round lake end in the same point, the two longest ones do
                foreach (var start in small.GroupBy(b => b[0]).Where(g => g.Count() == _next[g.Key].Count).ToList())
                    foreach (var keep in start.OrderByDescending(Length).Take(2)) small.Remove(keep);
                if (small.Count == 0) break;
                foreach (var b in small) for (int i = 1; i < b.Count; i++) Cut(b[i - 1], b[i]);
            }

            var result = new List<Polyline>();
            foreach (var b in Branches())
            {
                // Every branch is found from both ends
                bool loop = b[0] == b[b.Count - 1];
                if (!loop && b[0] > b[b.Count - 1]) continue;
                // A loop that starts at a junction is found in both directions
                if (loop && _next[b[0]].Count > 2 && b[1] > b[b.Count - 2]) continue;
                var line = b.Select(i => _points[i]).ToList();
                if (trim > 0 && _next[b[b.Count - 1]].Count == 1) ToEdge(line);
                if (trim > 0 && _next[b[0]].Count == 1) { line.Reverse(); ToEdge(line); line.Reverse(); }
                result.Add(new Polyline(line));
            }
            return result;
        }

        private double Length(List<int> branch)
        {
            double sum = 0;
            for (int i = 1; i < branch.Count; i++) sum += Flat(_points[branch[i - 1]], _points[branch[i]]);
            return sum;
        }

        private static double Flat(Point3d a, Point3d b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

        /// <summary>All rows of points between two junctions or ends, found from both sides.  Then the loops without any junction.</summary>
        private List<List<int>> Branches()
        {
            var branches = new List<List<int>>();
            var seen = new bool[_points.Count];
            List<int> Follow(int from, int to)
            {
                var branch = new List<int> { from, to };
                while (_next[to].Count == 2 && to != branch[0])
                {
                    seen[to] = true;
                    int on = _next[to].First(n => n != from);
                    from = to; to = on;
                    branch.Add(to);
                }
                return branch;
            }
            for (int i = 0; i < _points.Count; i++)
                if (_next[i].Count == 1 || _next[i].Count > 2) foreach (int n in _next[i]) branches.Add(Follow(i, n));
            for (int i = 0; i < _points.Count; i++)
                if (_next[i].Count == 2 && !seen[i]) { seen[i] = true; branches.Add(Follow(i, _next[i].First())); }
            return branches;
        }

        /// <summary>
        /// Makes the end of a line longer, up to the edge.  It goes on in the direction it had over the last half width, because the very last bit often bends.
        /// </summary>
        private void ToEdge(List<Point3d> line)
        {
            var end = line[line.Count - 1];
            double half = end.Z;
            if (!(half > 0)) return;
            Point3d back = line[0];
            for (int i = line.Count - 2; i >= 0; i--) if (Flat(line[i], end) >= half) { back = line[i]; break; }
            var way = new Vector3d(end.X - back.X, end.Y - back.Y, 0);
            if (!way.Unitize()) return;
            double nearest = double.MaxValue;
            foreach (var r in _rings)
                for (int i = 0; i < r.Count; i++)
                {
                    Vector3d wall = r[(i + 1) % r.Count] - r[i], to = r[i] - new Point3d(end.X, end.Y, 0);
                    double cross = way.X * wall.Y - way.Y * wall.X;
                    if (cross == 0) continue;
                    double along = (to.X * wall.Y - to.Y * wall.X) / cross, on = (to.X * way.Y - to.Y * way.X) / cross;
                    if (along > 0 && on >= 0 && on <= 1) nearest = Math.Min(nearest, along);
                }
            // Farther than this isn't the end of a road
            if (nearest <= half * 2.5) line.Add(new Point3d(end.X + way.X * nearest, end.Y + way.Y * nearest, half));
        }
    }
}
