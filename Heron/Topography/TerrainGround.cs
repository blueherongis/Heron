// Finds the height of the ground under an object, and drapes lines and areas over it, used by Multi Move to Topo.
//
// The idea in one paragraph: a terrain mesh is made of flat triangles, and on a flat triangle the lowest and highest places are
// always at its border.  So the lowest and highest ground under a building can only be in two kinds of places: at a terrain point
// inside the building's outline, or where the outline crosses from one triangle to the next.  We look at exactly those places,
// which makes the answer exact rather than a guess from a few samples.
//
// Algorithms used, by name (look them up to read more):
// - Uniform grid (also called spatial binning): finds the triangles near a building without looking at all of them.  It works
//   like the squares on a street map: to find what is near you, you only look in the squares around you.
// - Counting sort: puts the triangles in order of their grid square.
// - Line clipping (Cyrus and Beck 1978): cuts a straight edge down to the part that lies over one triangle.
// - Plane equation: the height of a triangle at any place, from its three corners.
// - Polygon clipping (Sutherland and Hodgman 1974): cuts a terrain triangle down to the part inside an area, such as a road.
// - Even-odd rule (crossing number): decides whether a point is inside an outline.  Walk from the point in a straight line
//   and count how often you cross the outline: an odd number means you started inside.  Holes work without extra code.
//
// Why not Rhino's Intersection.MeshRay, which gives the terrain height at one place?  It would need dozens of rays for each
// building to come close to the exact answer, which measured slower than this, and a ray that falls almost exactly on the edge
// between two triangles can miss the terrain altogether.
//
// After the constructor has run nothing here changes, so many threads can use one TerrainGround at the same time.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Rhino.Geometry;

namespace Heron.Topography
{
    /// <summary>
    /// The part of an object that rests on the ground, seen from above.
    /// </summary>
    internal sealed class Footprint
    {
        /// <summary>The height of the object's lowest point.</summary>
        public double BaseZ;

        /// <summary>Straight pieces along which to look for the ground.  A piece without length is a single place.</summary>
        public readonly List<Line> Edges = new List<Line>();

        /// <summary>Closed outlines.  A terrain point inside any of them is under the object.</summary>
        public readonly List<List<Line>> Regions = new List<List<Line>>();
    }

    /// <summary>
    /// The heights found under one object, or under a group of them.
    /// </summary>
    internal struct GroundHeights
    {
        /// <summary>True once any terrain was found.</summary>
        public bool Found;
        /// <summary>True if part of the outline has no terrain under it.</summary>
        public bool PartlyOff;
        public double Lowest;
        public double Highest;
        private double _sum, _weight;

        public double Average => _weight > 0 ? _sum / _weight : 0.5 * (Lowest + Highest);

        /// <summary>Add a height.  The weight says how much it counts in the average.</summary>
        public void Add(double z, double weight)
        {
            if (!Found || z < Lowest) Lowest = z;
            if (!Found || z > Highest) Highest = z;
            Found = true;
            _sum += z * weight;
            _weight += weight;
        }

        /// <summary>Combine with the heights under another object, for groups.</summary>
        public void Add(GroundHeights other)
        {
            PartlyOff |= other.PartlyOff;
            if (!other.Found) return;
            if (!Found || other.Lowest < Lowest) Lowest = other.Lowest;
            if (!Found || other.Highest > Highest) Highest = other.Highest;
            Found = true;
            _sum += other._sum;
            _weight += other._weight;
        }
    }

    internal sealed class TerrainGround
    {
        private readonly Point3d[] _points;
        private readonly int[] _corners;     // three point numbers for each triangle

        ///The grid.  The triangles of square number s are _order[_start[s]] up to, but not including, _order[_start[s + 1]].
        private readonly int[] _start;
        private readonly int[] _order;
        private readonly double _minX, _minY, _cell;
        private readonly int _nx, _ny;

        private readonly double _slack;      // how far outside a triangle still counts as on it, to allow for rounding
        private readonly bool _layered;      // true if one part of the mesh can lie above another, as in a solid terrain block

        /// <summary>
        /// Prepares the terrain.  Only the grid squares near the footprints are filled, which saves time on a large terrain.
        /// </summary>
        public TerrainGround(Mesh mesh, IEnumerable<Footprint> footprints, double tolerance)
        {
            _slack = 0.1 * tolerance;
            _points = mesh.Vertices.ToPoint3dArray();
            _corners = TrianglesOf(mesh, _points);
            int triangles = _corners.Length / 3;

            ///Choose a square size that puts about four triangles in each square
            BoundingBox box = mesh.GetBoundingBox(false);
            _minX = box.Min.X;
            _minY = box.Min.Y;
            double w = Math.Max(box.Max.X - _minX, tolerance), h = Math.Max(box.Max.Y - _minY, tolerance);
            _cell = Math.Sqrt(w * h * 4.0 / Math.Max(1, triangles));
            _cell = Math.Max(_cell, Math.Max(w, h) / 5000.0);   // a long, thin terrain could need far too many squares one way
            _nx = (int)(w / _cell) + 1;
            _ny = (int)(h / _cell) + 1;

            bool[] needed = new bool[_nx * _ny];
            foreach (Footprint footprint in footprints)
            {
                foreach (List<Line> region in footprint.Regions)
                {
                    BoundsOf(region, out double x0, out double y0, out double x1, out double y1);
                    MarkNeeded(needed, x0, y0, x1, y1);
                }
                foreach (Line e in footprint.Edges)
                    MarkNeeded(needed, Math.Min(e.FromX, e.ToX), Math.Min(e.FromY, e.ToY), Math.Max(e.FromX, e.ToX), Math.Max(e.FromY, e.ToY));
            }

            ///Find the squares each triangle touches.  This looks at every triangle, so the work is shared by several threads,
            ///each with its own list.
            int parts = Math.Max(1, Math.Min(Environment.ProcessorCount - 1, triangles / 5000 + 1));
            List<(int Square, int Triangle)>[] found = new List<(int, int)>[parts];
            bool[] up = new bool[parts], down = new bool[parts];
            Parallel.For(0, parts, part =>
            {
                List<(int, int)> list = new List<(int, int)>();
                bool u = false, d = false;
                int end = (int)((long)triangles * (part + 1) / parts);
                for (int t = (int)((long)triangles * part / parts); t < end; t++)
                {
                    Point3d a = _points[_corners[3 * t]], b = _points[_corners[3 * t + 1]], c = _points[_corners[3 * t + 2]];
                    ///Twice the area seen from above: positive if the corners run counterclockwise, negative if clockwise
                    double area = Cross(a, b, c);
                    if (area > 0) u = true; else if (area < 0) d = true;

                    int row1 = Row(Math.Max(a.Y, Math.Max(b.Y, c.Y)) + _slack);
                    int column0 = Column(Math.Min(a.X, Math.Min(b.X, c.X)) - _slack), column1 = Column(Math.Max(a.X, Math.Max(b.X, c.X)) + _slack);
                    for (int row = Row(Math.Min(a.Y, Math.Min(b.Y, c.Y)) - _slack); row <= row1; row++)
                    {
                        int from = column0, to = column1;
                        ///A long, thin triangle lying diagonally touches few of the squares in the box around it, so for a wide one
                        ///work out how far it reaches in this row
                        if (to - from > 2) RowReach(new[] { a, b, c }, row, ref from, ref to);
                        for (int column = from; column <= to; column++)
                            if (needed[row * _nx + column]) list.Add((row * _nx + column, t));
                    }
                }
                found[part] = list;
                up[part] = u;
                down[part] = d;
            });

            ///Counting sort: count the triangles in each square, turn the counts into start positions, then place each triangle
            _start = new int[_nx * _ny + 1];
            foreach (List<(int Square, int Triangle)> list in found) foreach ((int square, int _) in list) _start[square + 1]++;
            for (int s = 0; s < _nx * _ny; s++) _start[s + 1] += _start[s];
            int[] next = (int[])_start.Clone();
            _order = new int[_start[_nx * _ny]];
            foreach (List<(int Square, int Triangle)> list in found) foreach ((int square, int triangle) in list) _order[next[square]++] = triangle;

            ///Seen from above, the triangles of an ordinary terrain all turn the same way.  If some turn the other way, the mesh
            ///folds over itself or has an underside.
            _layered = Array.IndexOf(up, true) >= 0 && Array.IndexOf(down, true) >= 0;
        }

        /// <summary>
        /// Lists the triangles of a mesh as three point numbers each, with quads split in two the way Rhino does it.
        /// </summary>
        private static int[] TrianglesOf(Mesh mesh, Point3d[] points)
        {
            ///A quad whose corners are not on one plane gives different ground depending on which diagonal it is split along.  Rhino
            ///uses the shorter diagonal when it draws the mesh or shoots rays at it.  ToIntArray always splits from corner A to
            ///corner C, so where the other diagonal (B to D) is shorter, turn the split around.
            int[] corners = mesh.Faces.ToIntArray(true);
            int quads = mesh.Faces.QuadCount;
            if (quads == 0) return corners;
            int faces = mesh.Faces.Count;
            if (quads == faces)
            {
                ///Most terrains are all quads, so face number f starts at 6 * f and the threads can share the work
                Parallel.For(0, 8, part =>
                {
                    int end = (int)((long)faces * (part + 1) / 8);
                    for (int f = (int)((long)faces * part / 8); f < end; f++) SplitShorter(corners, 6 * f, points);
                });
                return corners;
            }
            for (int f = 0, i = 0; f < faces; f++)
            {
                if (mesh.Faces[f].IsQuad) { SplitShorter(corners, i, points); i += 6; } else i += 3;
            }
            return corners;
        }

        /// <summary>
        /// Splits one quad along its shorter diagonal.  Its two triangles are the six numbers starting at i.
        /// </summary>
        private static void SplitShorter(int[] corners, int i, Point3d[] points)
        {
            int a = corners[i], b = corners[i + 1], c = corners[i + 2], d = c;
            ///D is the corner of the second triangle that the first one doesn't have
            for (int k = 3; k < 6; k++) if (corners[i + k] != a && corners[i + k] != c) d = corners[i + k];
            if (points[b].DistanceToSquared(points[d]) >= points[a].DistanceToSquared(points[c])) return;
            corners[i + 2] = d;
            corners[i + 3] = b; corners[i + 4] = c; corners[i + 5] = d;
        }

        private void MarkNeeded(bool[] needed, double x0, double y0, double x1, double y1)
        {
            for (int row = Row(y0 - _slack); row <= Row(y1 + _slack); row++)
                for (int column = Column(x0 - _slack); column <= Column(x1 + _slack); column++) needed[row * _nx + column] = true;
        }

        private int Column(double x) => Math.Max(0, Math.Min(_nx - 1, (int)((x - _minX) / _cell)));
        private int Row(double y) => Math.Max(0, Math.Min(_ny - 1, (int)((y - _minY) / _cell)));

        /// <summary>Which side of the line from a to b the point p is on, seen from above, times the line's length.</summary>
        private static double Cross(Point3d a, Point3d b, Point3d p) => (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);

        /// <summary>
        /// Narrows a range of columns to the ones a triangle or other polygon reaches in one row of the grid.
        /// </summary>
        private void RowReach(Point3d[] corners, int row, ref int from, ref int to)
        {
            double low = _minY + row * _cell - _slack, high = _minY + (row + 1) * _cell + _slack;
            double x0 = double.MaxValue, x1 = double.MinValue;
            for (int i = 0; i < corners.Length; i++) Reach(corners[i], corners[(i + 1) % corners.Length], low, high, ref x0, ref x1);
            if (x0 > x1) return;
            from = Column(x0 - _slack);
            to = Column(x1 + _slack);
        }

        private static void Reach(Point3d p, Point3d q, double low, double high, ref double x0, ref double x1)
        {
            if (Math.Max(p.Y, q.Y) < low || Math.Min(p.Y, q.Y) > high) return;
            double dy = q.Y - p.Y, s0 = 0, s1 = 1;
            if (dy != 0)
            {
                double s = (low - p.Y) / dy, t = (high - p.Y) / dy;
                s0 = Math.Max(0, Math.Min(s, t));
                s1 = Math.Min(1, Math.Max(s, t));
            }
            double xa = p.X + s0 * (q.X - p.X), xb = p.X + s1 * (q.X - p.X);
            x0 = Math.Min(x0, Math.Min(xa, xb));
            x1 = Math.Max(x1, Math.Max(xa, xb));
        }

        private static void BoundsOf(List<Line> lines, out double x0, out double y0, out double x1, out double y1)
        {
            x0 = y0 = double.MaxValue;
            x1 = y1 = double.MinValue;
            foreach (Line e in lines)
            {
                x0 = Math.Min(x0, Math.Min(e.FromX, e.ToX)); x1 = Math.Max(x1, Math.Max(e.FromX, e.ToX));
                y0 = Math.Min(y0, Math.Min(e.FromY, e.ToY)); y1 = Math.Max(y1, Math.Max(e.FromY, e.ToY));
            }
        }

        /// <summary>
        /// Finds the ground heights under a footprint.  It must be one of those given to the constructor.
        /// </summary>
        public GroundHeights Under(Footprint footprint)
        {
            GroundHeights heights = new GroundHeights();
            HashSet<int> used = new HashSet<int>();   // neighboring triangles share corners, but each should count once
            foreach (List<Line> region in footprint.Regions) AddPointsInside(region, used, ref heights);
            foreach (Line edge in footprint.Edges) AddAlong(edge, ref heights);
            return heights;
        }

        /// <summary>
        /// Adds the terrain points inside an outline.
        /// </summary>
        private void AddPointsInside(List<Line> region, HashSet<int> used, ref GroundHeights heights)
        {
            BoundsOf(region, out double x0, out double y0, out double x1, out double y1);
            List<Line> near = new List<Line>();
            for (int row = Row(y0); row <= Row(y1); row++)
            {
                ///Whether a point is inside depends only on the edges at its own height on the map.  Leaving out the rest matters for
                ///large outlines with many edges, such as a park.
                near.Clear();
                foreach (Line e in region)
                    if (Row(Math.Min(e.FromY, e.ToY) - _slack) <= row && Row(Math.Max(e.FromY, e.ToY) + _slack) >= row) near.Add(e);

                ///Squares in one row follow each other in _order, so the whole row is one run of triangles
                int end = _start[row * _nx + Column(x1) + 1];
                for (int k = _start[row * _nx + Column(x0)]; k < end; k++)
                {
                    for (int corner = 0; corner < 3; corner++)
                    {
                        int i = _corners[3 * _order[k] + corner];
                        Point3d p = _points[i];
                        if (p.X < x0 || p.X > x1 || p.Y < y0 || p.Y > y1 || Row(p.Y) != row) continue;   // a point in another row gets its turn there
                        if (!IsInside(near, p.X, p.Y) || !used.Add(i)) continue;
                        ///In a terrain with layers this point may be underneath, so ask for the top instead
                        if (!_layered) heights.Add(p.Z, 1.0);
                        else if (TryTop(p.X, p.Y, out double z)) heights.Add(z, 1.0);
                    }
                }
            }
        }

        /// <summary>
        /// The part of a straight edge that lies over one terrain triangle.  Places along the edge are given by a number T from 0 (its
        /// start) to 1 (its end); Z0 and Z1 are the terrain heights at both ends of the piece.
        /// </summary>
        private struct Piece
        {
            public int Triangle;
            public double T0, T1, Z0, Z1;
        }

        /// <summary>
        /// Adds the exact ground along a straight edge: the heights where it enters and leaves every triangle it crosses.
        /// </summary>
        private void AddAlong(Line edge, ref GroundHeights heights)
        {
            double dx = edge.ToX - edge.FromX, dy = edge.ToY - edge.FromY, length = Math.Sqrt(dx * dx + dy * dy);
            if (length <= _slack)   // an upright edge is a single place seen from above
            {
                if (TryTop(edge.FromX, edge.FromY, out double z)) heights.Add(z, 0.0); else heights.PartlyOff = true;
                return;
            }
            List<Piece> pieces = new List<Piece>();
            if (!FindPieces(edge, pieces)) heights.PartlyOff = true;
            foreach (Piece piece in pieces)
            {
                ///The weight is the length in grid squares, so in the average a long piece counts for more than a short one
                double weight = 0.5 * (piece.T1 - piece.T0) * length / _cell;
                heights.Add(piece.Z0, weight);
                heights.Add(piece.Z1, weight);
            }
        }

        /// <summary>
        /// Cuts a straight edge into pieces, one for each terrain triangle it crosses.  True if there is terrain under all of it.
        /// </summary>
        private bool FindPieces(Line edge, List<Piece> pieces)
        {
            ///Go through the grid squares the edge crosses, and in each square through the triangles.  Taking one square at a time
            ///means no part is counted twice.
            double dx = edge.ToX - edge.FromX, dy = edge.ToY - edge.FromY, length = Math.Sqrt(dx * dx + dy * dy);
            double covered = 0.0;
            for (int row = Row(Math.Min(edge.FromY, edge.ToY)); row <= Row(Math.Max(edge.FromY, edge.ToY)); row++)
            {
                double r0 = 0.0, r1 = 1.0;
                if (!ClipToBand(edge.FromY, dy, _minY, row, _ny, ref r0, ref r1)) continue;
                double xa = edge.FromX + r0 * dx, xb = edge.FromX + r1 * dx;
                for (int column = Column(Math.Min(xa, xb) - _slack); column <= Column(Math.Max(xa, xb) + _slack); column++)
                {
                    double c0 = r0, c1 = r1;
                    if (!ClipToBand(edge.FromX, dx, _minX, column, _nx, ref c0, ref c1)) continue;
                    double onTerrain = 0.0;
                    for (int k = _start[row * _nx + column]; k < _start[row * _nx + column + 1]; k++)
                    {
                        double t0 = c0, t1 = c1;
                        if (!ClipToTriangle(_order[k], edge, dx, dy, ref t0, ref t1, out double z0, out double z1, _slack)) continue;
                        onTerrain += t1 - t0;
                        ///In a terrain with layers, leave out what is hidden underneath
                        if (_layered && !IsTop(edge, dx, dy, t0, t1, z0, z1, 0.01) && !IsTop(edge, dx, dy, t0, t1, z0, z1, 0.99)) continue;
                        pieces.Add(new Piece { Triangle = _order[k], T0 = t0, T1 = t1, Z0 = z0, Z1 = z1 });
                    }
                    ///An edge running exactly along the border of two triangles lies on both, so don't count it as more than it is
                    covered += Math.Min(onTerrain, c1 - c0);
                }
            }
            ///Allow a little more for rounding here, because it adds up over many triangles
            return (1.0 - covered) * length <= 10.0 * _slack;
        }

        /// <summary>
        /// Drapes a line made of straight edges over the terrain.  The result gets a point wherever the line crosses from one triangle
        /// to the next, so it lies on the terrain everywhere.  With cornersOnly it only gets the corners of the line itself.
        /// What lies past the edge of the terrain, or over a hole in it, is left out.  A line that leaves the terrain and comes back
        /// gives several pieces, in order along the line; trimmed is true if anything was left out.
        /// </summary>
        public List<List<Point3d>> Drape(List<Line> edges, bool cornersOnly, out bool trimmed)
        {
            List<List<Point3d>> result = new List<List<Point3d>>();
            List<Point3d> current = null;    // the piece being made, or null while off the terrain
            List<Piece> pieces = new List<Piece>();
            bool startsOn = false, first = true;
            trimmed = false;
            foreach (Line edge in edges)
            {
                double dx = edge.ToX - edge.FromX, dy = edge.ToY - edge.FromY, length = Math.Sqrt(dx * dx + dy * dy);
                if (length <= _slack) continue;
                pieces.Clear();
                bool complete = FindPieces(edge, pieces);
                pieces.Sort((p, q) => p.T0.CompareTo(q.T0));
                double last = 0.0;                    // how far along this edge the draped line has come
                double gap = 10.0 * _slack / length;  // a smaller opening is only rounding
                int corners = 0;                      // how many points to keep when only corners are wanted
                Piece before = new Piece { Triangle = -1 };
                foreach (Piece piece in pieces)
                {
                    if ((piece.T1 - last) * length <= _slack) continue;   // covered already
                    if (!complete && piece.T0 - last > gap)
                    {
                        ///There is no terrain between the last piece and this one: end the line there and start a new one here
                        trimmed = true;
                        if (current != null && before.Triangle >= 0) EndExactly(current, edge, dx, dy, before);
                        current = null;
                    }
                    bool starting = before.Triangle < 0 || current == null;
                    if (current == null)
                    {
                        result.Add(current = new List<Point3d>());
                        if (first && piece.T0 <= gap) startsOn = true;
                    }
                    if (starting)
                    {
                        AddAt(current, edge, dx, dy, piece, piece.T0 <= gap ? piece.T0 : ExactReach(edge, dx, dy, piece).Item1);
                        corners = current.Count;
                    }
                    else if (cornersOnly) current.RemoveRange(corners, current.Count - corners);
                    ///A triangle in two grid squares gives two pieces; leave out the point between them, which is not a real crossing
                    else if (piece.Triangle == before.Triangle && current.Count > 1) current.RemoveAt(current.Count - 1);
                    ///Every piece runs a hair past the sides of its triangle, by the same distance on both sides of a crossing.
                    ///So the middle of the overlap is the exact crossing.
                    else if (piece.T0 < last && current.Count > 1)
                    {
                        current.RemoveAt(current.Count - 1);
                        AddAt(current, edge, dx, dy, piece, 0.5 * (piece.T0 + last));
                    }
                    AddAt(current, edge, dx, dy, piece, piece.T1);
                    last = piece.T1;
                    before = piece;
                    first = false;
                }
                first = false;
                if (!complete && 1.0 - last > gap)
                {
                    ///The edge ends off the terrain
                    trimmed = true;
                    if (current != null && before.Triangle >= 0) EndExactly(current, edge, dx, dy, before);
                    current = null;
                }
            }
            ///A closed line that starts and ends on the terrain has its start in the middle of a piece, so join the two halves
            if (result.Count > 1 && startsOn && current != null && edges[0].From.DistanceTo(edges[edges.Count - 1].To) <= _slack)
            {
                current.AddRange(result[0].Skip(1));
                result[0] = current;
                result.RemoveAt(result.Count - 1);
            }
            result.RemoveAll(p => p.Count < 2);
            return result;
        }

        /// <summary>
        /// Moves the end of a draped line back to exactly the edge of the terrain.
        /// </summary>
        private void EndExactly(List<Point3d> line, Line edge, double dx, double dy, Piece piece)
        {
            if (line.Count > 1) line.RemoveAt(line.Count - 1);
            AddAt(line, edge, dx, dy, piece, ExactReach(edge, dx, dy, piece).Item2);
        }

        /// <summary>
        /// Where an edge enters and leaves a triangle, without the hair of extra room that FindPieces allows.
        /// </summary>
        private (double, double) ExactReach(Line edge, double dx, double dy, Piece piece)
        {
            double t0 = piece.T0, t1 = piece.T1;
            return ClipToTriangle(piece.Triangle, edge, dx, dy, ref t0, ref t1, out _, out _, 0.0) ? (t0, t1) : (piece.T0, piece.T1);
        }

        private void AddAt(List<Point3d> points, Line edge, double dx, double dy, Piece piece, double t)
        {
            ///Read the height from the triangle itself, because the ends of a piece can lie a hair past it
            Point3d a = _points[_corners[3 * piece.Triangle]], b = _points[_corners[3 * piece.Triangle + 1]], c = _points[_corners[3 * piece.Triangle + 2]];
            AddPoint(points, edge, dx, dy, t, HeightOn(a, b, c, Cross(a, b, c), edge.FromX + t * dx, edge.FromY + t * dy));
        }

        private void AddPoint(List<Point3d> points, Line edge, double dx, double dy, double t, double z)
        {
            Point3d p = new Point3d(edge.FromX + t * dx, edge.FromY + t * dy, z);
            ///The end of one edge is the start of the next, so don't add it again
            if (points.Count == 0 || points[points.Count - 1].DistanceTo(p) > _slack) points.Add(p);
        }

        /// <summary>
        /// Cuts the terrain's own triangles to an area, such as a road or a park.  The area is given as polygons that lie side by side.
        /// The result is made of pieces of terrain triangles, so it can't rise above the terrain or sink below it anywhere.
        /// </summary>
        public void CutTo(Footprint area, List<Point3d> points, List<MeshFace> faces, out bool partlyOff)
        {
            ///Neighboring pieces share corners.  Give corners at the same place the same number, so the pieces join up.
            Dictionary<(long, long, long), int> numbers = new Dictionary<(long, long, long), int>();
            HashSet<int> seen = new HashSet<int>();
            List<Point3d> piece = new List<Point3d>(), spare = new List<Point3d>();
            List<int> corners = new List<int>();
            double wanted = 0.0, covered = 0.0, around = 0.0;

            foreach (List<Line> region in area.Regions)
                foreach (Point3d[] polygon in ConvexParts(region))
                {
                    wanted += AreaOf(polygon);
                    double y0 = double.MaxValue, y1 = double.MinValue;
                    for (int i = 0; i < polygon.Length; i++)
                    {
                        y0 = Math.Min(y0, polygon[i].Y); y1 = Math.Max(y1, polygon[i].Y);
                        around += polygon[i].DistanceTo(polygon[(i + 1) % polygon.Length]);
                    }
                    seen.Clear();   // a triangle in several grid squares should be cut only once
                    for (int row = Row(y0); row <= Row(y1); row++)
                    {
                        int from = 0, to = -1;
                        RowReach(polygon, row, ref from, ref to);
                        if (to < from) continue;
                        for (int k = _start[row * _nx + from]; k < _start[row * _nx + to + 1]; k++)
                        {
                            int t = _order[k];
                            if (!seen.Add(t)) continue;
                            Point3d a = _points[_corners[3 * t]], b = _points[_corners[3 * t + 1]], c = _points[_corners[3 * t + 2]];
                            double twice = Cross(a, b, c);
                            if (twice < 0) { Point3d swap = b; b = c; c = swap; twice = -twice; }
                            if (IsUpright(a, b, c, twice)) continue;

                            ///Sutherland-Hodgman: start with the whole triangle and cut off what lies outside each side of the polygon
                            piece.Clear();
                            piece.Add(a); piece.Add(b); piece.Add(c);
                            for (int i = 0; i < polygon.Length && piece.Count > 0; i++)
                            {
                                CutOff(piece, spare, polygon[i], polygon[(i + 1) % polygon.Length]);
                                List<Point3d> swap = piece; piece = spare; spare = swap;
                            }
                            if (piece.Count < 3) continue;
                            if (_layered && !IsTopPiece(piece)) continue;

                            double size = 0.0;
                            for (int i = 2; i < piece.Count; i++) size += 0.5 * Cross(piece[0], piece[i - 1], piece[i]);
                            covered += size;

                            corners.Clear();
                            foreach (Point3d p in piece)
                            {
                                (long, long, long) key = ((long)Math.Round(p.X / _slack), (long)Math.Round(p.Y / _slack), (long)Math.Round(p.Z / _slack));
                                if (!numbers.TryGetValue(key, out int number)) { numbers[key] = number = points.Count; points.Add(p); }
                                if (corners.Count == 0 || corners[corners.Count - 1] != number && corners[0] != number) corners.Add(number);
                            }
                            ///The piece is flat and has no dents, so it can be split into faces fanning out from its first corner
                            if (corners.Count == 4) faces.Add(new MeshFace(corners[0], corners[1], corners[2], corners[3]));
                            else for (int i = 2; i < corners.Count; i++) faces.Add(new MeshFace(corners[0], corners[i - 1], corners[i]));
                        }
                    }
                }
            partlyOff = wanted - covered > 10.0 * _slack * around;
        }

        /// <summary>
        /// Keeps the part of a polygon on the left of the line from a to b.  New corners get the height of the edge they are on.
        /// </summary>
        private static void CutOff(List<Point3d> polygon, List<Point3d> result, Point3d a, Point3d b)
        {
            result.Clear();
            Point3d previous = polygon[polygon.Count - 1];
            double before = Cross(a, b, previous);
            foreach (Point3d current in polygon)
            {
                double now = Cross(a, b, current);
                if (before > 0 && now < 0 || before < 0 && now > 0) result.Add(previous + before / (before - now) * (current - previous));
                if (now >= 0) result.Add(current);
                previous = current;
                before = now;
            }
        }

        private bool IsTopPiece(List<Point3d> piece)
        {
            Point3d middle = Point3d.Origin;
            foreach (Point3d p in piece) middle += p;
            middle /= piece.Count;
            return !TryTop(middle.X, middle.Y, out double top) || top - middle.Z <= 100.0 * _slack;
        }

        /// <summary>
        /// Gives a mesh face as polygons without dents, running counterclockwise, which the cutting needs.
        /// </summary>
        private static IEnumerable<Point3d[]> ConvexParts(List<Line> region)
        {
            Point3d[] p = new Point3d[region.Count];
            for (int i = 0; i < p.Length; i++) p[i] = region[i].From;
            if (p.Length == 4)
            {
                ///Split along each diagonal gives two triangles.  In a quad without dents they turn the same way for both diagonals.
                bool ac = Cross(p[0], p[1], p[2]) * Cross(p[0], p[2], p[3]) > 0, bd = Cross(p[0], p[1], p[3]) * Cross(p[1], p[2], p[3]) > 0;
                if (!ac || !bd)
                {
                    Point3d[][] halves = ac || !bd ? new[] { new[] { p[0], p[1], p[2] }, new[] { p[0], p[2], p[3] } }
                                                   : new[] { new[] { p[0], p[1], p[3] }, new[] { p[1], p[2], p[3] } };
                    foreach (Point3d[] half in halves)
                    {
                        if (Cross(half[0], half[1], half[2]) < 0) Array.Reverse(half);
                        if (AreaOf(half) > 0) yield return half;
                    }
                    yield break;
                }
            }
            if (Cross(p[0], p[1], p[2]) < 0) Array.Reverse(p);
            if (AreaOf(p) > 0) yield return p;   // an upright face has no area seen from above
        }

        private static double AreaOf(Point3d[] polygon)
        {
            double twice = 0.0;
            for (int i = 2; i < polygon.Length; i++) twice += Cross(polygon[0], polygon[i - 1], polygon[i]);
            return 0.5 * twice;
        }

        /// <summary>
        /// Cuts a range of t down to the part inside one row or column of the grid.  False if nothing is left.
        /// </summary>
        private bool ClipToBand(double from, double d, double min, int band, int count, ref double t0, ref double t1)
        {
            ///The outermost bands reach a hair further, for edges that lie exactly on the border of the terrain
            double low = min + band * _cell - (band == 0 ? _slack : 0.0), high = min + (band + 1) * _cell + (band == count - 1 ? _slack : 0.0);
            if (d == 0.0) return from >= low && (from < high || band == count - 1 && from <= high);
            double a = (low - from) / d, b = (high - from) / d;
            t0 = Math.Max(t0, Math.Min(a, b));
            t1 = Math.Min(t1, Math.Max(a, b));
            return t0 < t1;
        }

        /// <summary>
        /// Cuts a range of t down to the part over one triangle, and gives the terrain height at both ends of it.
        /// </summary>
        private bool ClipToTriangle(int triangle, Line edge, double dx, double dy, ref double t0, ref double t1, out double z0,
            out double z1, double slack)
        {
            z0 = z1 = 0.0;
            Point3d a = _points[_corners[3 * triangle]], b = _points[_corners[3 * triangle + 1]], c = _points[_corners[3 * triangle + 2]];
            double area = Cross(a, b, c);
            if (area < 0) { Point3d swap = b; b = c; c = swap; area = -area; }   // make the inside always on the left
            if (IsUpright(a, b, c, area)) return false;
            if (!ClipToSide(a, b, edge, dx, dy, ref t0, ref t1, slack) || !ClipToSide(b, c, edge, dx, dy, ref t0, ref t1, slack) ||
                !ClipToSide(c, a, edge, dx, dy, ref t0, ref t1, slack)) return false;
            z0 = HeightOn(a, b, c, area, edge.FromX + t0 * dx, edge.FromY + t0 * dy);
            z1 = HeightOn(a, b, c, area, edge.FromX + t1 * dx, edge.FromY + t1 * dy);
            return true;
        }

        private bool ClipToSide(Point3d p, Point3d q, Line edge, double dx, double dy, ref double t0, ref double t1, double slack)
        {
            ///How far the edge is on the inside of this side: d0 at its start, changing by d1 over its whole length
            double sx = q.X - p.X, sy = q.Y - p.Y;
            double d0 = sx * (edge.FromY - p.Y) - sy * (edge.FromX - p.X) + slack * Math.Sqrt(sx * sx + sy * sy);
            double d1 = sx * dy - sy * dx;
            if (d1 > 0) t0 = Math.Max(t0, -d0 / d1);
            else if (d1 < 0) t1 = Math.Min(t1, -d0 / d1);
            else if (d0 < 0) return false;
            return t0 < t1;
        }

        /// <summary>An upright triangle has no width seen from above, so nothing can stand on it.</summary>
        private bool IsUpright(Point3d a, Point3d b, Point3d c, double area)
        {
            double x = Math.Max(Math.Abs(b.X - a.X), Math.Max(Math.Abs(c.X - b.X), Math.Abs(a.X - c.X)));
            double y = Math.Max(Math.Abs(b.Y - a.Y), Math.Max(Math.Abs(c.Y - b.Y), Math.Abs(a.Y - c.Y)));
            return area <= _slack * Math.Max(x, y);
        }

        /// <summary>The height of a triangle's plane at one place, kept between its lowest and highest corner.</summary>
        private static double HeightOn(Point3d a, Point3d b, Point3d c, double area, double x, double y)
        {
            Point3d p = new Point3d(x, y, 0);
            double z = a.Z + (b.Z - a.Z) * Cross(c, a, p) / area + (c.Z - a.Z) * Cross(a, b, p) / area;
            return Math.Max(Math.Min(a.Z, Math.Min(b.Z, c.Z)), Math.Min(Math.Max(a.Z, Math.Max(b.Z, c.Z)), z));
        }

        /// <summary>
        /// The height of the top of the terrain at one place.  False if there is no terrain there.
        /// </summary>
        public bool TryTop(double x, double y, out double top)
        {
            top = double.MinValue;
            int square = Row(y) * _nx + Column(x);
            for (int k = _start[square]; k < _start[square + 1]; k++)
            {
                int t = _order[k];
                Point3d a = _points[_corners[3 * t]], b = _points[_corners[3 * t + 1]], c = _points[_corners[3 * t + 2]], p = new Point3d(x, y, 0);
                double area = Cross(a, b, c);
                if (area < 0) { Point3d swap = b; b = c; c = swap; area = -area; }
                if (IsUpright(a, b, c, area)) continue;
                if (Cross(a, b, p) < -_slack * a.DistanceTo(b) || Cross(b, c, p) < -_slack * b.DistanceTo(c) ||
                    Cross(c, a, p) < -_slack * c.DistanceTo(a)) continue;
                top = Math.Max(top, HeightOn(a, b, c, area, x, y));
            }
            return top > double.MinValue;
        }

        /// <summary>
        /// For terrain with layers: is this piece of the edge on the top layer, or hidden underneath?  It is checked just inside
        /// one end of the piece (part is 0.01 or 0.99), because at the very end it may touch a cliff.
        /// </summary>
        private bool IsTop(Line edge, double dx, double dy, double t0, double t1, double z0, double z1, double part)
        {
            double t = t0 + part * (t1 - t0), z = z0 + part * (z1 - z0);
            return TryTop(edge.FromX + t * dx, edge.FromY + t * dy, out double top) && top - z <= 100.0 * _slack;
        }

        /// <summary>
        /// The even-odd rule: count the edges crossed by a line running from the point toward larger X.  Points on the outline itself
        /// don't count as inside, because AddAlong already finds the ground there.
        /// </summary>
        private bool IsInside(List<Line> region, double x, double y)
        {
            bool inside = false;
            foreach (Line e in region)
            {
                if (IsOn(e, x, y)) return false;
                if ((e.FromY > y) == (e.ToY > y)) continue;   // the edge is entirely above or entirely below
                if (x < e.FromX + (y - e.FromY) / (e.ToY - e.FromY) * (e.ToX - e.FromX)) inside = !inside;
            }
            return inside;
        }

        private bool IsOn(Line e, double x, double y)
        {
            double dx = e.ToX - e.FromX, dy = e.ToY - e.FromY, length2 = dx * dx + dy * dy;
            double across = dx * (y - e.FromY) - dy * (x - e.FromX), along = dx * (x - e.FromX) + dy * (y - e.FromY);
            return across * across <= _slack * _slack * length2 && along >= 0.0 && along <= length2;
        }
    }
}
