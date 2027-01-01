// The boundary of Import OSM.  Decides which features to keep: all those that touch the boundary's area or go around it.  A feature is
// kept whole.  It is never cut.

using System.Collections.Generic;
using System.Linq;
using Rhino.Geometry;

namespace Heron.Osm
{
    internal sealed class OsmBoundary
    {
        private readonly List<List<Point3d>> _outlines;
        private readonly BoundingBox _box;

        private OsmBoundary(List<List<Point3d>> outlines)
        {
            _outlines = outlines;
            _box = BoundingBox.Empty;
            foreach (var outline in outlines) _box.Union(FlatOutline.Box(outline));
        }

        /// <summary>
        /// Makes one boundary from one or more curves, seen from above.  A curve inside another one is a hole, as in Import Vector.  Curved
        /// parts become short straight lines, at most the tolerance away from the curve.  Gives null if a curve is missing or isn't closed.
        /// </summary>
        public static OsmBoundary From(IEnumerable<Curve> curves, double tolerance)
        {
            var outlines = new List<List<Point3d>>();
            foreach (var curve in curves)
            {
                var flat = curve == null ? null : Curve.ProjectToPlane(curve, Plane.WorldXY);
                if (flat == null || !flat.IsClosed) return null;
                if (!flat.TryGetPolyline(out Polyline outline))
                    outline = flat.ToPolyline(tolerance, 0.1, 0, 0)?.ToPolyline();
                if (outline == null || outline.Count < 4) return null;
                outlines.Add(outline.Take(outline.Count - 1).ToList());
            }
            return outlines.Count == 0 ? null : new OsmBoundary(outlines);
        }

        /// <summary>True if a point is inside the boundary, and not in one of its holes: it is then inside an odd number of the curves.</summary>
        public bool Touches(Point3d p) => p.X >= _box.Min.X && p.X <= _box.Max.X && p.Y >= _box.Min.Y && p.Y <= _box.Max.Y && _outlines.Count(o => FlatOutline.Contains(o, p)) % 2 == 1;

        /// <summary>
        /// True if a line has any part inside the boundary, or goes all the way around it.  The line can cross the boundary without having a
        /// corner inside it, such as a long straight road.
        /// </summary>
        public bool Touches(IReadOnlyList<Point3d> line)
        {
            if (line.Count == 0) return false;
            var box = FlatOutline.Box(line);
            if (box.Max.X < _box.Min.X || box.Min.X > _box.Max.X || box.Max.Y < _box.Min.Y || box.Min.Y > _box.Max.Y) return false;
            foreach (var p in line) if (Touches(p)) return true;
            foreach (var outline in _outlines)
                for (int i = 1; i < line.Count; i++)
                    for (int k = 0, j = outline.Count - 1; k < outline.Count; j = k++)
                        if (FlatOutline.Cross(line[i - 1], line[i], outline[j], outline[k])) return true;
            // Nothing inside and nothing crossing: either it goes around the boundary, or it is somewhere else.  A line that goes around a
            // hole of the boundary, but not around the boundary, would have had its corners inside
            return line[0] == line[line.Count - 1] && _outlines.Any(o => FlatOutline.Contains(line, o[0]));
        }
    }
}
