// The shapes of roofs.  Given a footprint, the height of the walls and the height of the top, this makes a closed solid with walls, a roof and a
// bottom.  What the tags say, and what to do without them, is in OsmBuildings.cs.
//
// There are four ways to make the top of the solid.  Each gives a list of faces that together cover the footprint:
// - One slope: the footprint itself, tilted (skillion).
// - Around a point: rings that get smaller toward the middle (pyramidal, cone, dome, onion).  All corners must be visible from that point.
// - Across: for four sides.  A line with the shape of the roof goes from one side to the other, along the ridge (gabled, half-hipped, gambrel,
//   saltbox, round).
// - Straight skeleton: for all other outlines, and always for hipped and mansard.  Each wall gets a slope of its own.  See StraightSkeleton.cs.
// The walls and the bottom are the same for all of them (Close).  Every solid is checked, and if it isn't closed the building keeps a flat top.

using System;
using System.Collections.Generic;
using System.Linq;
using Heron.StraightSkeletons;
using Rhino.Geometry;

namespace Heron.Osm
{
    internal enum OsmRoof { Skillion, Pyramidal, Dome, Onion, Gabled, HalfHipped, Hipped, Gambrel, Mansard, Saltbox, Round }

    /// <summary>One footprint, prepared for a roof.</summary>
    internal sealed class OsmRoofs
    {
        private readonly PolygonPiece _piece;    // the footprint near 0,0 and at height 0.  Counterclockwise, holes clockwise
        private readonly Vector3d _origin;   // how far it was moved, because of the size of map coordinates (see PolygonRegion)
        private readonly OsmRoof _shape;
        private readonly double _tolerance, _metersToModel;

        private readonly Point3d[] _four;    // the corners if there are four sides.  The ridge runs along 0-1 and 2-3.  Null otherwise
        private readonly Point3d? _middle;   // the point that sees all corners.  Null if there is none
        private readonly StraightSkeleton _skeleton;
        private readonly Vector3d _uphill;   // for a skillion
        private readonly double _low, _high; // the same: how far the lowest and the highest point of the footprint are in that direction
        private readonly Point3d[] _front, _back;   // the same: the wall along the low side, and the one along the high side.  Null if there is none

        private double _steep;               // the height of the roof divided by Run
        private bool _hasWalls;

        /// <summary>
        /// The horizontal distance over which the roof goes up, such as half the width of a gabled one.  With an angle it gives the height.
        /// </summary>
        public readonly double Run;

        /// <param name="direction">The direction the roof slopes down to, or null.</param>
        /// <param name="across">True if the ridge runs along the shorter sides.</param>
        public OsmRoofs(PolygonPiece footprint, OsmRoof shape, Vector3d? direction, bool across, double tolerance, double metersToModel)
        {
            _shape = shape; _tolerance = tolerance; _metersToModel = metersToModel;
            _origin = (Vector3d)footprint.Outline[0];
            _piece = new PolygonPiece { Outline = Local(footprint.Outline, true), Holes = footprint.Holes.Select(h => Local(h, false)).Where(h => h.Count > 2).ToList() };
            if (_piece.Outline.Count < 3) return;

            switch (shape)
            {
                case OsmRoof.Skillion:
                    _uphill = Uphill(direction ?? Vector3d.YAxis, out _front);   // north if the tags don't say
                    var far = _piece.Outline.Select(p => (Vector3d)p * _uphill).ToList();
                    _low = far.Min(); _high = far.Max();
                    Run = _high - _low;
                    _back = Back();
                    return;
                case OsmRoof.Pyramidal:
                case OsmRoof.Dome:
                case OsmRoof.Onion:
                    _middle = Middle();
                    if (_middle != null)
                    {
                        Run = _piece.Outline.Select((p, i) => FlatOutline.Distance(_middle.Value, p, _piece.Outline[(i + 1) % _piece.Outline.Count])).Min();
                        return;
                    }
                    break;
                case OsmRoof.Hipped:
                case OsmRoof.Mansard: break;
                default:
                    _four = FourSides(direction, across);
                    if (_four != null)
                    {
                        double width = (_four[0].DistanceTo(_four[3]) + _four[1].DistanceTo(_four[2])) / 2;
                        Run = shape == OsmRoof.Saltbox ? width * (1 - SaltboxRidge) : width / 2;
                        return;
                    }
                    break;
            }
            _skeleton = StraightSkeleton.Make(new[] { _piece.Outline }.Concat(_piece.Holes), metersToModel);
            if (_skeleton != null) Run = _skeleton.Height;
        }

        /// <summary>
        /// The building with its roof: a mesh or a Brep, always closed.  Null if it can't be made.
        /// </summary>
        /// <param name="from">The height of the underside.</param>
        /// <param name="eaves">Where the walls end and the roof starts.</param>
        /// <param name="to">The height of the top.</param>
        public GeometryBase Make(double from, double eaves, double to, bool asMesh)
        {
            if (_piece.Outline.Count < 3 || !(to - eaves > _tolerance)) return null;
            if (eaves - from <= _tolerance) eaves = from;

            _steep = (to - eaves) / Run;
            _hasWalls = eaves > from;

            GeometryBase solid = null;
            if (!asMesh && _middle != null && (_shape == OsmRoof.Dome || _shape == OsmRoof.Onion)) solid = Smooth(from, eaves, to);
            if (solid == null)
            {
                // The faces have heights from 0 to 1
                var piece = _four != null ? new PolygonPiece { Outline = _four.ToList() } : _piece;
                var faces = _shape == OsmRoof.Skillion ? OneSlope() : _middle != null ? AroundMiddle() : _four != null ? Across() : FromSkeleton(out piece);
                if (faces == null) return null;
                foreach (var face in faces)
                    for (int i = 0; i < face.Length; i++) face[i] = new Point3d(face[i].X, face[i].Y, face[i].Z <= 0 ? eaves : face[i].Z >= 1 ? to : eaves + (to - eaves) * face[i].Z);
                var mesh = Close(piece, faces, from);
                if (mesh == null || !mesh.IsClosed) return null;
                solid = asMesh ? (GeometryBase)mesh : OsmFlatFaces.ToBrep(mesh, _tolerance / 10, _tolerance);
            }
            if (solid == null) return null;
            // Only a solid that starts and ends where it should is good enough
            var box = solid.GetBoundingBox(true);
            if (Math.Abs(box.Min.Z - from) > 2 * _tolerance || Math.Abs(box.Max.Z - to) > 2 * _tolerance) return null;
            solid.Translate(_origin);
            return solid;
        }

        // ---------- The outline ----------

        /// <summary>Moves a ring to 0,0 and drops corners less than a millimeter apart, which would give walls without any width.</summary>
        private List<Point3d> Local(List<Point3d> ring, bool counterclockwise)
        {
            var points = new List<Point3d>();
            foreach (var p in ring.Select(p => new Point3d(p.X - _origin.X, p.Y - _origin.Y, 0)))
                if (points.Count == 0 || p.DistanceTo(points[points.Count - 1]) > 0.001 * _metersToModel) points.Add(p);
            while (points.Count > 1 && points[0].DistanceTo(points[points.Count - 1]) <= 0.001 * _metersToModel) points.RemoveAt(points.Count - 1);
            if (points.Count > 2 && FlatOutline.SignedArea(points) > 0 != counterclockwise) points.Reverse();
            return points;
        }

        /// <summary>
        /// The four corners, if the outline is a normal shape with four sides.  Corners that hardly turn are left out, but only if that moves the
        /// walls less than 5 cm.
        /// </summary>
        private Point3d[] FourSides(Vector3d? direction, bool across)
        {
            if (_piece.Holes.Count > 0) return null;
            var c = _piece.Outline.ToList();
            while (c.Count > 4)
            {
                int flattest = Enumerable.Range(0, c.Count).OrderBy(i => FlatOutline.Distance(c[i], c[(i + c.Count - 1) % c.Count], c[(i + 1) % c.Count])).First();
                c.RemoveAt(flattest);
                if (_piece.Outline.Any(p => !FlatOutline.IsOnEdge(c, p, 0.05 * _metersToModel))) return null;
            }
            if (c.Count != 4) return null;
            var sides = Enumerable.Range(0, 4).Select(i => c[(i + 1) % 4] - c[i]).ToArray();
            for (int i = 0; i < 4; i++)
            {
                double turn = Vector3d.CrossProduct(sides[i], sides[(i + 1) % 4]).Z / (sides[i].Length * sides[(i + 1) % 4].Length);
                if (turn < 0.5) return null;   // sharper than 30 degrees, or pointing inward
            }
            // The ridge runs along the longer sides, across them if the tags say so, or at right angles to the direction the roof slopes to
            int first = sides[0].Length + sides[2].Length >= sides[1].Length + sides[3].Length != across ? 0 : 1;
            if (direction != null)
            {
                // The side that faces the direction the most is a long one.  For a saltbox that is the side with the low wall
                var outward = sides.Select(s => new Vector3d(s.Y, -s.X, 0) / s.Length * direction.Value).ToList();
                first = (outward.IndexOf(outward.Max()) + 2) % 4;
            }
            return Enumerable.Range(0, 4).Select(i => c[(first + i) % 4]).ToArray();
        }

        /// <summary>
        /// The point a roof goes up to: the center of the footprint, or if a corner isn't visible from there, the middle of the area that sees them all.
        /// </summary>
        private Point3d? Middle()
        {
            if (_piece.Holes.Count > 0) return null;
            var o = _piece.Outline;
            double Inside(Point3d p) => o.Select((a, i) => Side(p, a, o[(i + 1) % o.Count])).Min();
            double least = 0.05 * _metersToModel;
            double sum = 0, x = 0, y = 0;
            for (int i = 0; i < o.Count; i++)
            {
                Point3d a = o[i], b = o[(i + 1) % o.Count];
                double part = a.X * b.Y - b.X * a.Y;
                sum += part; x += (a.X + b.X) * part; y += (a.Y + b.Y) * part;
            }
            if (sum == 0) return null;
            var center = new Point3d(x / (3 * sum), y / (3 * sum), 0);
            if (Inside(center) > least) return center;

            // Start with a box around everything, and cut off what is on the wrong side of each wall
            var box = FlatOutline.Box(o);
            var area = new List<Point3d> { box.Min, new Point3d(box.Max.X, box.Min.Y, 0), box.Max, new Point3d(box.Min.X, box.Max.Y, 0) };
            for (int i = 0; i < o.Count && area.Count > 0; i++)
            {
                var left = new List<Point3d>();
                for (int k = 0; k < area.Count; k++)
                {
                    Point3d p = area[k], q = area[(k + 1) % area.Count];
                    double sp = Side(p, o[i], o[(i + 1) % o.Count]), sq = Side(q, o[i], o[(i + 1) % o.Count]);
                    if (sp >= 0) left.Add(p);
                    if (sp > 0 != sq > 0 && sp != sq) left.Add(p + (q - p) * (sp / (sp - sq)));
                }
                area = left;
            }
            if (area.Count == 0) return null;
            var middle = new Point3d(area.Average(p => p.X), area.Average(p => p.Y), 0);
            return Inside(middle) > least ? middle : (Point3d?)null;
        }

        /// <summary>How far a point is to the left of the line from a to b.  The inside is on the left.</summary>
        private static double Side(Point3d p, Point3d a, Point3d b) => ((b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X)) / a.DistanceTo(b);

        /// <summary>
        /// The direction a single slope goes up.  The low side is level along the wall that faces the direction of the roof the most.
        /// </summary>
        private Vector3d Uphill(Vector3d down, out Point3d[] low)
        {
            low = null;
            var o = _piece.Outline;
            var walls = o.Select((p, i) => o[(i + 1) % o.Count] - p).ToList();
            foreach (var wall in walls) if (wall.Length == 0) return -down;
            // A wall counts if it faces within 45 degrees of the direction, and the longest of those that face it about equally well is used
            var facing = walls.Select(w => new Vector3d(w.Y, -w.X, 0) / w.Length * down).ToList();
            double best = facing.Max();
            if (best < 0.7) return -down;
            int lowest = Longest(Enumerable.Range(0, o.Count).Where(i => facing[i] >= best - 0.004), down);
            var front = walls[lowest];
            low = new[] { o[lowest], o[(lowest + 1) % o.Count] };
            return new Vector3d(-front.Y, front.X, 0) / front.Length;
        }

        /// <summary>
        /// The longest of these walls.  Walls often have the same length, and rounding must not choose between those, because it isn't the same in meters and
        /// in feet.  So lengths within a centimeter are the same, then the wall that is furthest out is used, and then the one furthest to the left.
        /// </summary>
        /// <param name="outward">The direction the walls face.</param>
        private int Longest(IEnumerable<int> some, Vector3d outward)
        {
            var o = _piece.Outline;
            var equal = some.ToList();
            var left = new Vector3d(-outward.Y, outward.X, 0);
            Point3d End(int i) => o[(i + 1) % o.Count];
            foreach (var value in new Func<int, double>[] { i => o[i].DistanceTo(End(i)), i => (Vector3d)(o[i] + End(i)) / 2 * outward, i => (Vector3d)(o[i] + End(i)) / 2 * left })
            {
                double most = equal.Max(value);
                equal = equal.Where(i => value(i) >= most - 0.01 * _metersToModel).ToList();
            }
            return equal[0];
        }

        /// <summary>
        /// The wall along the high side of a single slope, if it runs almost along the low one (within 5 degrees) and the whole footprint is between the two.
        /// </summary>
        private Point3d[] Back()
        {
            if (_front == null) return null;
            var o = _piece.Outline;
            var facing = Enumerable.Range(0, o.Count).Where(i =>
            {
                var wall = o[(i + 1) % o.Count] - o[i];
                return new Vector3d(wall.Y, -wall.X, 0) / wall.Length * _uphill >= 0.9962;
            }).ToList();
            if (facing.Count == 0) return null;
            int high = Longest(facing, _uphill);
            var back = new[] { o[high], o[(high + 1) % o.Count] };
            double little = Straight * _metersToModel;
            return o.All(p => Side(p, _front[0], _front[1]) >= -little && Side(p, back[0], back[1]) >= -little) ? back : null;
        }

        private const double Straight = 0.05;   // in meters.  Corners this close to the line of a wall count as on it

        /// <summary>
        /// How high a point of a single slope is, from 0 to 1.  A flat face is level along the low wall only.  If the high wall isn't exactly parallel to it,
        /// its ends get different heights, and on a steep slope that is a lot: a base that goes up 30 m over 5 m was 1 m too low at one end, with a gap under
        /// the tower on it.  So if that is more than 5 cm, both walls are made level, and the heights between them follow from the distance to each.
        /// </summary>
        private double Slope(Point3d p)
        {
            if (_back == null || Math.Abs((_back[1] - _back[0]) * _uphill) * _steep <= 0.05 * _metersToModel) return ((Vector3d)p * _uphill - _low) / (_high - _low);
            double low = Side(p, _front[0], _front[1]), high = Side(p, _back[0], _back[1]), little = Straight * _metersToModel;
            return low <= little ? 0 : high <= little ? 1 : low / (low + high);
        }

        // ---------- The faces of the roof.  Heights go from 0 at the walls to 1 at the top ----------

        private List<Point3d[]> OneSlope()
        {
            var flat = PolygonRegion.ToMesh(_piece);
            if (flat == null) return null;
            // The corners of the mesh are rounded a little by Rhino, so the exact ones of the outline are used
            var corners = _piece.Outline.Concat(_piece.Holes.SelectMany(h => h)).ToList();
            var points = Enumerable.Range(0, flat.Vertices.Count).Select(i =>
            {
                var v = flat.Vertices.Point3dAt(i);
                var p = corners.OrderBy(q => q.DistanceToSquared(v)).First();
                return new Point3d(p.X, p.Y, Slope(p));
            }).ToList();
            var faces = new List<Point3d[]>();
            foreach (var f in flat.Faces)
            {
                faces.Add(new[] { points[f.A], points[f.B], points[f.C] });
                if (f.IsQuad) faces.Add(new[] { points[f.A], points[f.C], points[f.D] });
            }
            return faces;
        }

        // The outline of an onion from the wall to the tip: how wide it is, and how high.  At its widest it is as wide as the footprint
        private static readonly (double Width, double Height)[] OnionLine = { (0.86, 0), (0.95, 0.07), (1, 0.16), (0.98, 0.26), (0.89, 0.37), (0.72, 0.48),
            (0.52, 0.58), (0.34, 0.67), (0.2, 0.76), (0.1, 0.87), (0, 1) };

        private const int DomeRings = 9;

        private static IEnumerable<(double Width, double Height)> DomeLine() => Enumerable.Range(0, DomeRings + 1)
            .Select(i => (i == DomeRings ? 0 : Math.Cos(i * Math.PI / 2 / DomeRings), i == DomeRings ? 1 : Math.Sin(i * Math.PI / 2 / DomeRings)));

        private List<Point3d[]> AroundMiddle()
        {
            var o = _piece.Outline;
            var m = _middle.Value;
            // From the wall, an onion first goes inward.  Without walls it starts at its full width
            var foot = new (double Width, double Height)[] { (1, 0) };
            var line = (_shape == OsmRoof.Pyramidal ? foot.Append((0, 1)) : _shape == OsmRoof.Dome ? DomeLine() : foot.Concat(_hasWalls ? OnionLine : OnionLine.Skip(2))).ToArray();
            Point3d At(int corner, (double Width, double Height) step) => step.Width == 0 ? new Point3d(m.X, m.Y, 1) : step.Width == 1
                ? new Point3d(o[corner].X, o[corner].Y, step.Height) : new Point3d(m.X + (o[corner].X - m.X) * step.Width, m.Y + (o[corner].Y - m.Y) * step.Width, step.Height);
            var faces = new List<Point3d[]>();
            for (int s = 0; s + 1 < line.Length; s++)
                for (int a = 0; a < o.Count; a++)
                {
                    int b = (a + 1) % o.Count;
                    faces.Add(line[s + 1].Width == 0 ? new[] { At(a, line[s]), At(b, line[s]), At(a, line[s + 1]) } : new[] { At(a, line[s]), At(b, line[s]), At(b, line[s + 1]), At(a, line[s + 1]) });
                }
            return faces;
        }

        // A gambrel and a mansard bend here: close to the wall they are steep, and above that less so
        private const double KneeWidth = 0.3, KneeHeight = 0.7;

        // The ridge of a saltbox is at a third of the width.  Both sides are equally steep, so the wall on the short side ends halfway up the roof
        private const double SaltboxRidge = 1 / 3.0, SaltboxWall = 0.5;

        private const int RoundSteps = 16;

        /// <summary>
        /// A point of a round roof: how far across it is, from 0 to 1, and how high.  The line is a part of a circle, or if the roof is taller than half its
        /// width, half an ellipse.
        /// </summary>
        private (double Across, double Height) Arch(int step)
        {
            if (step == 0 || step == RoundSteps) return (step == 0 ? 0 : 1, 0);
            if (step * 2 == RoundSteps) return (0.5, 1);
            double half = _shape == OsmRoof.Dome || _steep >= 1 ? Math.PI / 2 : 2 * Math.Atan(_steep), angle = half * (2.0 * step / RoundSteps - 1);
            return ((Math.Sin(angle) / Math.Sin(half) + 1) / 2, (Math.Cos(angle) - Math.Cos(half)) / (1 - Math.Cos(half)));
        }

        /// <summary>The line across the roof for outlines with four sides: how far across, and how high.</summary>
        private (double Across, double Height)[] Line()
        {
            switch (_shape)
            {
                case OsmRoof.Saltbox: return new (double, double)[] { (0, SaltboxWall), (SaltboxRidge, 1), (1, 0) };
                case OsmRoof.Gambrel: return new (double, double)[] { (0, 0), (KneeWidth / 2, KneeHeight), (0.5, 1), (1 - KneeWidth / 2, KneeHeight), (1, 0) };
                case OsmRoof.Round: return Enumerable.Range(0, RoundSteps + 1).Select(Arch).ToArray();
                default: return new (double, double)[] { (0, 0), (0.5, 1), (1.0, 0.0) };
            }
        }

        private List<Point3d[]> Across()
        {
            var c = _four;
            // A point of the roof: how far along the ridge, how far across it, and how high
            Point3d At(double along, double across, double height)
            {
                Point3d a = along == 0 ? c[0] : along == 1 ? c[1] : c[0] + (c[1] - c[0]) * along, b = along == 0 ? c[3] : along == 1 ? c[2] : c[3] + (c[2] - c[3]) * along;
                var p = across == 0 ? a : across == 1 ? b : a + (b - a) * across;
                return new Point3d(p.X, p.Y, height);
            }
            if (_shape == OsmRoof.HalfHipped)
            {
                // The ends go up as a wall for the first half, and then slope as steeply as the sides
                double length = (c[0].DistanceTo(c[1]) + c[3].DistanceTo(c[2])) / 2, end = Math.Min(0.4, Run / 2 / length);
                return new List<Point3d[]> {
                    new[] { At(0, 0, 0), At(1, 0, 0), At(1, 0.25, 0.5), At(1 - end, 0.5, 1), At(end, 0.5, 1), At(0, 0.25, 0.5) },
                    new[] { At(1, 1, 0), At(0, 1, 0), At(0, 0.75, 0.5), At(end, 0.5, 1), At(1 - end, 0.5, 1), At(1, 0.75, 0.5) },
                    new[] { At(1, 0.25, 0.5), At(1, 0.75, 0.5), At(1 - end, 0.5, 1) },
                    new[] { At(0, 0.75, 0.5), At(0, 0.25, 0.5), At(end, 0.5, 1) } };
            }
            var line = Line();
            return Enumerable.Range(0, line.Length - 1).Select(i => new[] { At(0, line[i].Across, line[i].Height), At(1, line[i].Across, line[i].Height),
                At(1, line[i + 1].Across, line[i + 1].Height), At(0, line[i + 1].Across, line[i + 1].Height) }).ToList();
        }

        /// <summary>
        /// A roof on any outline.  Every wall has a slope.  For a gabled one and the like, the slopes at the ends of the wings become walls.  A dome, round,
        /// gambrel or mansard roof is then bent: each point gets another height, and nothing moves sideways.
        /// </summary>
        /// <param name="piece">The outline as the skeleton used it, without corners on straight walls.</param>
        private List<Point3d[]> FromSkeleton(out PolygonPiece piece)
        {
            piece = null;
            // An onion is wider than its foot, and that can't be done here
            if (_skeleton == null || _shape == OsmRoof.Onion) return null;
            piece = new PolygonPiece { Outline = _skeleton.Rings[0].Select(OnGround).ToList(), Holes = _skeleton.Rings.Skip(1).Select(r => r.Select(OnGround).ToList()).ToList() };
            var faces = _skeleton.Faces.Select(f => f.Points.ToList()).ToList();
            if (_shape != OsmRoof.Hipped && _shape != OsmRoof.Mansard && _shape != OsmRoof.Pyramidal && _shape != OsmRoof.Dome) RaiseEnds(faces, _shape == OsmRoof.HalfHipped);
            double top = faces.Max(f => f.Max(p => p.Z));

            var triangles = new List<Point3d[]>();
            foreach (var face in faces)
            {
                // Rhino makes the triangles of the face as seen from above.  It only uses the corners that are there
                var line = new Polyline(face.Select(OnGround));
                line.Add(line[0]);
                var made = line.TriangulateClosedPolyline();
                if (made == null) return null;
                Point3d At(int i) { var p = face[i % face.Count]; return new Point3d(p.X, p.Y, p.Z <= 0 ? 0 : p.Z / top); }
                foreach (var f in made)
                {
                    triangles.Add(new[] { At(f.A), At(f.B), At(f.C) });
                    if (f.IsQuad) triangles.Add(new[] { At(f.A), At(f.C), At(f.D) });
                }
            }

            // Where the roof bends: the height it had, and the height it gets
            (double Was, double Is)[] bends = null;
            if (_shape == OsmRoof.Gambrel || _shape == OsmRoof.Mansard) bends = new (double, double)[] { (0, 0), (KneeWidth, KneeHeight), (1.0, 1.0) };
            else if (_shape == OsmRoof.Round || _shape == OsmRoof.Dome)
                bends = Enumerable.Range(0, RoundSteps / 2 + 1).Select(Arch).Select(a => (a.Across * 2, a.Height)).ToArray();
            if (bends == null) return triangles;

            foreach (var bend in bends.Skip(1).Take(bends.Length - 2)) triangles = triangles.SelectMany(t => Split(t, bend.Was)).ToList();
            foreach (var t in triangles)
                for (int i = 0; i < t.Length; i++)
                {
                    int k = 1;
                    while (k < bends.Length - 1 && t[i].Z > bends[k].Was) k++;
                    double part = (t[i].Z - bends[k - 1].Was) / (bends[k].Was - bends[k - 1].Was);
                    t[i].Z = part >= 1 ? bends[k].Is : bends[k - 1].Is + part * (bends[k].Is - bends[k - 1].Is);
                }
            return triangles;
        }

        private static Point3d OnGround(Point3d p) => new Point3d(p.X, p.Y, 0);

        /// <summary>Cuts a face at a height.  Two faces that share a side get exactly the same point on it.</summary>
        private static IEnumerable<Point3d[]> Split(Point3d[] face, double height)
        {
            const double same = 1e-9;
            if (face.All(p => p.Z <= height + same) || face.All(p => p.Z >= height - same)) return new[] { face };
            List<Point3d> below = new List<Point3d>(), above = new List<Point3d>();
            for (int i = 0; i < face.Length; i++)
            {
                Point3d p = face[i], q = face[(i + 1) % face.Length];
                if (p.Z <= height + same) below.Add(p);
                if (p.Z >= height - same) above.Add(p);
                if (!(p.Z < height - same && q.Z > height + same) && !(p.Z > height + same && q.Z < height - same)) continue;
                var (low, high) = p.Z < q.Z ? (p, q) : (q, p);
                var cut = low + (high - low) * ((height - low.Z) / (high.Z - low.Z));
                cut.Z = height;
                below.Add(cut); above.Add(cut);
            }
            return new[] { below.ToArray(), above.ToArray() }.Where(f => f.Length > 2);
        }

        /// <summary>
        /// Turns the slope at the end of a wing into a wall.  Such a slope is a triangle, and its tip is an end of the ridge.  The ridge is made longer until
        /// it reaches the wall, so the slopes on both sides of it stay flat.
        /// </summary>
        /// <param name="half">True to do that for the lower half only.</param>
        private void RaiseEnds(List<List<Point3d>> faces, bool half)
        {
            double top = _skeleton.Height;
            var ends = new List<(List<Point3d> End, List<Point3d> Before, List<Point3d> After, Point3d Tip, Point3d Next, Point3d Top)>();
            foreach (var end in faces.Where(f => f.Count == 3))
            {
                Point3d a = end[0], b = end[1], tip = end[2];
                var around = faces.Where(f => f != end && f.Contains(tip)).ToList();
                if (around.Count != 2) continue;
                // The neighbors share the walls' corners a and b with this one.  The other line from the tip, between the two of them, is the ridge
                var before = around.Find(f => f.Contains(a)); var after = around.Find(f => f.Contains(b));
                if (before == null || after == null || before == after) continue;
                if (!IsSquare(before[0], a, b) || !IsSquare(a, b, after[1])) continue;   // not for the cut corners of a bay window
                var next = before[(before.IndexOf(tip) + before.Count - 1) % before.Count];
                if (next == a) next = before[(before.IndexOf(tip) + 1) % before.Count];
                if (!after.Contains(next)) continue;
                double near = Side(tip, a, b), far = Side(next, a, b);
                if (far - near < 1e-6) continue;
                var up = tip + (tip - next) * (near / (far - near));
                double along = (up - a) * (b - a) / (b - a).SquareLength;
                if (along < 0.1 || along > 0.9 || up.Z <= 0 || up.Z > top * 1.2) continue;
                ends.Add((end, before, after, tip, next, up));
            }
            foreach (var e in ends)
            {
                Point3d a = e.End[0], b = e.End[1];
                if (!half)
                {
                    e.Before[e.Before.IndexOf(e.Tip)] = e.Top;
                    e.After[e.After.IndexOf(e.Tip)] = e.Top;
                    faces.Remove(e.End);
                    continue;
                }
                Point3d onA = a + (e.Top - a) / 2, onB = b + (e.Top - b) / 2, tip = e.Tip + (e.Top - e.Tip) / 2;
                // The tip becomes two corners.  The one on the wall comes next to the corner of that wall
                void Replace(List<Point3d> face, Point3d corner, Point3d onWall)
                {
                    int i = face.IndexOf(e.Tip);
                    bool first = face[(i + face.Count - 1) % face.Count] == corner;
                    face[i] = first ? onWall : tip;
                    face.Insert(i + 1, first ? tip : onWall);
                }
                Replace(e.Before, a, onA); Replace(e.After, b, onB);
                e.End[0] = onA; e.End[1] = onB; e.End[2] = tip;
            }
        }

        /// <summary>True if a corner is between 60 and 120 degrees, and points outward.</summary>
        private static bool IsSquare(Point3d a, Point3d corner, Point3d b)
        {
            Vector3d one = corner - a, two = b - corner;
            one.Z = two.Z = 0;
            return Vector3d.CrossProduct(one, two).Z > 0.86 * one.Length * two.Length;
        }

        // ---------- The solid ----------

        /// <summary>
        /// Closes the roof with walls and a bottom.  A wall goes from a side of the outline up to all points of the roof above that side.
        /// </summary>
        private Mesh Close(PolygonPiece piece, List<Point3d[]> faces, double from)
        {
            var bottom = PolygonRegion.ToMesh(piece);
            if (bottom == null) return null;
            var mesh = new Mesh();
            mesh.Vertices.UseDoublePrecisionVertices = true;

            // Points that should be the same can differ in the last decimals.  The first one is used for all of them
            double weld = 1e-6 * _metersToModel;
            var known = new Dictionary<(long, long, long), Point3d>();
            Point3d Same(Point3d p)
            {
                long x = (long)Math.Floor(p.X / weld), y = (long)Math.Floor(p.Y / weld), z = (long)Math.Floor(p.Z / weld);
                for (long i = -1; i <= 1; i++) for (long j = -1; j <= 1; j++) for (long k = -1; k <= 1; k++)
                    if (known.TryGetValue((x + i, y + j, z + k), out var q) && q.DistanceTo(p) <= weld) return q;
                known[(x, y, z)] = p;
                return p;
            }
            // Every face gets corners of its own, so that Rhino shades the edges between them sharp.  All faces here bulge outward or are straight, so
            // triangles from one corner always fit
            void Add(IEnumerable<Point3d> corners)
            {
                var c = new List<Point3d>();
                foreach (var p in corners.Select(Same)) if (!c.Contains(p)) c.Add(p);
                if (c.Count < 3) return;
                int first = mesh.Vertices.Count;
                foreach (var p in c) mesh.Vertices.Add(p);
                if (c.Count == 4) { mesh.Faces.AddFace(first, first + 1, first + 2, first + 3); return; }
                for (int i = 1; i + 1 < c.Count; i++) mesh.Faces.AddFace(first, first + i, first + i + 1);
            }

            var rings = new[] { piece.Outline }.Concat(piece.Holes).ToList();
            foreach (var p in rings.SelectMany(r => r)) Same(new Point3d(p.X, p.Y, from));
            foreach (var face in faces) Add(face);
            var above = faces.SelectMany(f => f).Select(Same).Distinct().ToList();
            foreach (var ring in rings)
                for (int i = 0; i < ring.Count; i++)
                {
                    Point3d a = ring[i], b = ring[(i + 1) % ring.Count];
                    var way = b - a;
                    double length = way.Length;
                    way /= length;
                    // From b back to a.  An onion bulges out again above the wall, so of points right above each other only the lowest is part of it
                    var over = new List<Point3d>();
                    foreach (var p in above.Where(p => Math.Abs(Side(p, a, b)) < 10 * weld).Select(p => (Point: p, At: (OnGround(p) - a) * way))
                        .Where(p => p.At > -10 * weld && p.At < length + 10 * weld).OrderByDescending(p => p.At).Select(p => p.Point))
                    {
                        if (over.Count == 0 || OnGround(over[over.Count - 1]).DistanceTo(OnGround(p)) > 10 * weld) over.Add(p);
                        else if (p.Z < over[over.Count - 1].Z) over[over.Count - 1] = p;
                    }
                    // At both ends there has to be a point of the roof right above the corner
                    if (over.Count < 2 || OnGround(over[0]).DistanceTo(b) > 10 * weld || OnGround(over[over.Count - 1]).DistanceTo(a) > 10 * weld) return null;
                    Add(new[] { new Point3d(a.X, a.Y, from), new Point3d(b.X, b.Y, from) }.Concat(over));
                }

            var corner = rings.SelectMany(r => r).ToList();
            var under = Enumerable.Range(0, bottom.Vertices.Count).Select(i =>
            {
                var v = bottom.Vertices.Point3dAt(i);
                var p = corner.OrderBy(q => q.DistanceToSquared(v)).First();
                return new Point3d(p.X, p.Y, from);
            }).ToList();
            foreach (var f in bottom.Faces) Add(f.IsQuad ? new[] { under[f.D], under[f.C], under[f.B], under[f.A] } : new[] { under[f.C], under[f.B], under[f.A] });
            mesh.Normals.ComputeNormals();
            return mesh;
        }

        /// <summary>
        /// A smooth Brep for a dome or onion on a round footprint.  In OpenStreetMap a circle is drawn with many short lines, and this replaces them by a real one
        /// if they are at most 2% of the radius away from it.  Null if the footprint isn't round.
        /// </summary>
        private Brep Smooth(double from, double eaves, double to)
        {
            var m = _middle.Value;
            var o = _piece.Outline;
            double radius = o.Average(p => p.DistanceTo(m));
            if (o.Count < 12 || o.Any(p => Math.Abs(p.DistanceTo(m) - radius) > 0.02 * radius)) return null;
            if (o.Select((p, i) => FlatOutline.Distance(m, p, o[(i + 1) % o.Count])).Any(d => radius - d > 0.04 * radius)) return null;

            Point3d At(double width, double z) => new Point3d(m.X + radius * width, m.Y, z);
            Curve line;
            if (_shape == OsmRoof.Dome)
            {
                line = new Arc(new Plane(At(0, eaves), Vector3d.XAxis, Vector3d.ZAxis), radius, Math.PI / 2).ToNurbsCurve();
                line.Transform(Transform.Scale(new Plane(At(0, eaves), Vector3d.ZAxis), 1, 1, (to - eaves) / radius));
            }
            else line = Curve.CreateInterpolatedCurve((_hasWalls ? OnionLine : OnionLine.Skip(2).Prepend((Width: 1.0, Height: 0.0))).Select(s => At(s.Width, eaves + (to - eaves) * s.Height)), 3);
            var parts = new List<Curve>();
            if (_hasWalls) parts.Add(new LineCurve(At(1, from), At(1, eaves)));
            if (_shape == OsmRoof.Onion && _hasWalls) parts.Add(new LineCurve(At(1, eaves), At(OnionLine[0].Width, eaves)));
            parts.Add(line);
            var joined = Curve.JoinCurves(parts, _tolerance);
            if (joined.Length != 1) return null;
            var brep = RevSurface.Create(joined[0], new Line(m, m + Vector3d.ZAxis))?.ToBrep()?.CapPlanarHoles(_tolerance);
            if (brep == null || !brep.IsSolid) return null;
            // One face for the walls and one for the roof.  As a single face with a sharp bend in it, Rhino needs about ten times as many mesh faces to show it
            brep.Faces.SplitKinkyFaces(Rhino.RhinoMath.DefaultAngleTolerance, true);
            if (!brep.IsValid || !brep.IsSolid) return null;
            if (brep.SolidOrientation == BrepSolidOrientation.Inward) brep.Flip();
            return brep;
        }
    }
}
