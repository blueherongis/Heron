// Small calculations on flat outlines, seen from above.  An outline is a closed list of corners where the first corner is not
// repeated at the end.  Heights are ignored.

using System;
using System.Collections.Generic;
using Rhino.Geometry;

namespace Heron.Osm
{
    internal static class OsmFlat
    {
        /// <summary>The area of an outline: positive if it runs counterclockwise, negative if clockwise.</summary>
        public static double SignedArea(IReadOnlyList<Point3d> outline)
        {
            // Measured from the first corner, because the numbers of map coordinates are so large that digits would get lost
            double sum = 0;
            for (int i = 1; i + 1 < outline.Count; i++)
                sum += (outline[i].X - outline[0].X) * (outline[i + 1].Y - outline[0].Y) - (outline[i + 1].X - outline[0].X) * (outline[i].Y - outline[0].Y);
            return sum / 2;
        }

        /// <summary>
        /// True if a point is inside an outline.  Draws a line from the point to the right and counts the sides it crosses: an odd number
        /// means inside.
        /// </summary>
        public static bool Contains(IReadOnlyList<Point3d> outline, Point3d p)
        {
            bool inside = false;
            for (int i = 0, j = outline.Count - 1; i < outline.Count; j = i++)
            {
                Point3d a = outline[i], b = outline[j];
                if (a.Y > p.Y != b.Y > p.Y && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
            }
            return inside;
        }

        /// <summary>The distance from a point to the line between a and b.</summary>
        public static double Distance(Point3d p, Point3d a, Point3d b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y, length = dx * dx + dy * dy;
            double t = length > 0 ? Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / length)) : 0;
            double x = a.X + t * dx - p.X, y = a.Y + t * dy - p.Y;
            return Math.Sqrt(x * x + y * y);
        }

        /// <summary>True if a point is within a distance of one of an outline's sides.</summary>
        public static bool IsOnEdge(IReadOnlyList<Point3d> outline, Point3d p, double distance)
        {
            for (int i = 0, j = outline.Count - 1; i < outline.Count; j = i++)
            {
                Point3d a = outline[i], b = outline[j];
                // Quick check first: most sides are nowhere near the point
                if (p.X < Math.Min(a.X, b.X) - distance || p.X > Math.Max(a.X, b.X) + distance || p.Y < Math.Min(a.Y, b.Y) - distance || p.Y > Math.Max(a.Y, b.Y) + distance) continue;
                if (Distance(p, a, b) <= distance) return true;
            }
            return false;
        }

        /// <summary>True if the lines a-b and c-d cross or touch.</summary>
        public static bool Cross(Point3d a, Point3d b, Point3d c, Point3d d)
        {
            if (Math.Max(a.X, b.X) < Math.Min(c.X, d.X) || Math.Max(c.X, d.X) < Math.Min(a.X, b.X) ||
                Math.Max(a.Y, b.Y) < Math.Min(c.Y, d.Y) || Math.Max(c.Y, d.Y) < Math.Min(a.Y, b.Y)) return false;
            // Each line must have the ends of the other one on different sides of it (or on it)
            return Side(a, b, c) * Side(a, b, d) <= 0 && Side(c, d, a) * Side(c, d, b) <= 0;
        }

        /// <summary>1 if p is to the left of the line from a to b, -1 if it is to the right, 0 if it is on it.</summary>
        private static int Side(Point3d a, Point3d b, Point3d p) => Math.Sign((b.X - a.X) * (p.Y - a.Y) - (p.X - a.X) * (b.Y - a.Y));

        public static BoundingBox Box(IReadOnlyList<Point3d> points)
        {
            double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
            foreach (var p in points) { x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y); }
            return new BoundingBox(x0, y0, 0, x1, y1, 0);
        }
    }
}
