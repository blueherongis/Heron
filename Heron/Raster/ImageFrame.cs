// Image frames: the rectangle an image covers in the model, and placing an image on meshes by it.
// Cesium Raster, Google Raster and Slippy Raster all output an Image Frame: a rectangle in the Heron SRS, which in the
// model can be a slightly slanted parallelogram (images made before the grid north fix, in UTM for example). Its first
// corner is the image's bottom left, the second its bottom right, the fourth its top left.
// Used by the raster components (for their own meshes) and Cesium Topography (to drape an image on the terrain).

using Heron.Utilities.Google3DTiles;
using Rhino.Geometry;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Heron
{
    public static class ImageFrame
    {
        /// <summary>
        /// The frame for a boundary: its bounding rectangle in the Heron SRS, back in model coordinates, plus that
        /// rectangle's corners in Heron SRS units (min x, min y, max x, max y). If the north of the EarthAnchorPoint is turned,
        /// the frame is turned with it, and large enough to hold the whole boundary. Needs GeoUtils.SetSpatialReferences first.
        /// </summary>
        public static Polyline ForBoundary(Polyline aoi, out double[] extent)
        {
            // All four corners of the boundary's box, because with a turned north any of them can be the one farthest out
            var bb = new BoundingBox(aoi);
            extent = new[] { double.MaxValue, double.MaxValue, double.MinValue, double.MinValue };
            foreach (double x in new[] { bb.Min.X, bb.Max.X })
                foreach (double y in new[] { bb.Min.Y, bb.Max.Y })
                {
                    var p = new Point3d(x, y, 0); p.Transform(GeoUtils._modelToHeronSrsTransform);
                    extent[0] = Math.Min(extent[0], p.X); extent[1] = Math.Min(extent[1], p.Y);
                    extent[2] = Math.Max(extent[2], p.X); extent[3] = Math.Max(extent[3], p.Y);
                }
            var frame = new Polyline(new[]
            {
                new Point3d(extent[0], extent[1], 0), new Point3d(extent[2], extent[1], 0),
                new Point3d(extent[2], extent[3], 0), new Point3d(extent[0], extent[3], 0), new Point3d(extent[0], extent[1], 0)
            });
            frame.Transform(GeoUtils._heronSrsToModelTransform);
            return frame;
        }

        /// <summary>
        /// The rectangle around a boundary along the model's own X and Y, to cut terrain to. With a turned north the frame above
        /// is turned and larger than the boundary, so cutting to the frame would leave terrain outside the boundary.
        /// Without a turned north the two are the same.
        /// </summary>
        public static Polyline BoundaryRectangle(Polyline aoi)
        {
            var bb = new BoundingBox(aoi);
            return new Rectangle3d(Plane.WorldXY, new Point3d(bb.Min.X, bb.Min.Y, 0), new Point3d(bb.Max.X, bb.Max.Y, 0)).ToPolyline();
        }

        /// <summary>The height of a frame divided by its width, along its own sides, so a turned frame works too.</summary>
        public static double HeightOverWidth(Polyline f) => f[0].DistanceTo(f[3]) / Math.Max(1e-9, f[0].DistanceTo(f[1]));

        /// <summary>A frame from a curve (an Image Frame output): its first four corners. Null if it has fewer.</summary>
        public static Polyline FromCurve(Curve c)
        {
            if (c == null) return null;
            if (!c.TryGetPolyline(out Polyline pl))
            {
                var nc = c.ToNurbsCurve();
                if (nc == null) return null;
                pl = new Polyline(nc.Points.Select(p => p.Location));
            }
            if (pl.Count < 4) return null;
            return new Polyline(new[] { pl[0], pl[1], pl[2], pl[3], pl[0] });
        }

        /// <summary>
        /// Gives each mesh point texture coordinates from where it sits (seen from above) in the frame: 0,0 at the first
        /// corner, 1,1 at the opposite one. Worked out along the frame's two edges, so a slanted frame works too.
        /// </summary>
        public static bool MapTexture(Mesh mesh, Polyline f)
        {
            if (mesh == null || f == null || f.Count < 4) return false;
            Vector3d u = f[1] - f[0], v = f[3] - f[0];
            double det = u.X * v.Y - u.Y * v.X;
            if (Math.Abs(det) < 1e-12) return false;
            mesh.TextureCoordinates.Clear();
            foreach (Point3f pt in mesh.Vertices)
            {
                double dx = pt.X - f[0].X, dy = pt.Y - f[0].Y;
                mesh.TextureCoordinates.Add((dx * v.Y - dy * v.X) / det, (u.X * dy - u.Y * dx) / det);
            }
            return true;
        }

        /// <summary>
        /// The part of a mesh inside a closed boundary, seen from above. A mesh entirely outside gives null.
        /// Done in three steps, to stay quick on detailed tiles:
        ///   1. each point is checked against the boundary (inside or not);
        ///   2. faces wholly inside, and away from the boundary's sides, are kept as they are; faces wholly outside are dropped;
        ///   3. only the few faces along the boundary are cut, by a vertical wall standing on it, keeping the pieces inside.
        /// </summary>
        public static Mesh Trim(Mesh mesh, PolylineCurve boundary, BoundingBox boundaryBox, double tolerance)
        {
            if (mesh == null || boundary == null) return mesh;
            var mb = mesh.GetBoundingBox(false);
            if (mb.Max.X < boundaryBox.Min.X || mb.Min.X > boundaryBox.Max.X || mb.Max.Y < boundaryBox.Min.Y || mb.Min.Y > boundaryBox.Max.Y) return null;
            if (!boundary.TryGetPolyline(out Polyline poly)) return mesh;

            // 1. Inside or not, for each point.
            var inside = new bool[mesh.Vertices.Count];
            for (int i = 0; i < inside.Length; i++) inside[i] = Contains(poly, mesh.Vertices[i].X, mesh.Vertices[i].Y);

            // 2. Sort the faces. A face "touches" the boundary if its box (from above) overlaps the box of one of the boundary's sides.
            var keep = new List<int>(); var edge = new List<int>();
            for (int f = 0; f < mesh.Faces.Count; f++)
            {
                var face = mesh.Faces[f];
                int n = face.IsQuad ? 4 : 3;
                int ins = 0;
                double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
                for (int k = 0; k < n; k++)
                {
                    int vi = face[k];
                    if (inside[vi]) ins++;
                    var p = mesh.Vertices[vi];
                    x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y);
                }
                if (TouchesSide(poly, x0, y0, x1, y1)) edge.Add(f);
                else if (ins == n) keep.Add(f);
                // else wholly outside: dropped
            }
            if (edge.Count == 0 && keep.Count == mesh.Faces.Count) return mesh; // all inside, nothing to cut
            if (edge.Count == 0 && keep.Count == 0) return null;

            var result = Subset(mesh, keep);

            // 3. Cut the faces along the boundary with a wall standing on it, and keep the pieces whose faces are inside.
            if (edge.Count > 0)
            {
                var strip = Subset(mesh, edge);
                var sb = strip.GetBoundingBox(false);
                var wall = Wall(poly, sb, sb.Min.Z - 10, sb.Max.Z + 10);
                Mesh[] pieces = null;
                try { pieces = wall == null ? null : strip.Split(new[] { wall }, tolerance, false, null, System.Threading.CancellationToken.None, null); } catch { }
                if (pieces == null || pieces.Length == 0) pieces = new[] { strip };
                foreach (var piece in pieces)
                {
                    var ids = new List<int>();
                    for (int f = 0; f < piece.Faces.Count; f++)
                    {
                        var c = piece.Faces.GetFaceCenter(f);
                        if (Contains(poly, c.X, c.Y)) ids.Add(f);
                    }
                    if (ids.Count > 0) result.Append(ids.Count == piece.Faces.Count ? piece : Subset(piece, ids));
                }
            }
            if (result.Faces.Count == 0) return null;
            result.Vertices.CombineIdentical(true, true); // join the cut pieces back to the rest
            result.Normals.ComputeNormals();
            return result;
        }

        /// <summary>A new mesh of some faces of a mesh, with their points and texture coordinates.</summary>
        private static Mesh Subset(Mesh mesh, List<int> faces)
        {
            var m = new Mesh();
            var map = new Dictionary<int, int>();
            bool tc = mesh.TextureCoordinates.Count == mesh.Vertices.Count;
            int Index(int vi)
            {
                if (!map.TryGetValue(vi, out int ni))
                {
                    ni = m.Vertices.Add(mesh.Vertices[vi]);
                    if (tc) m.TextureCoordinates.Add(mesh.TextureCoordinates[vi]);
                    map[vi] = ni;
                }
                return ni;
            }
            foreach (int f in faces)
            {
                var face = mesh.Faces[f];
                if (face.IsQuad) m.Faces.AddFace(Index(face.A), Index(face.B), Index(face.C), Index(face.D));
                else m.Faces.AddFace(Index(face.A), Index(face.B), Index(face.C));
            }
            return m;
        }

        /// <summary>Whether a point (seen from above) is inside a closed polyline: counts the sides a line going east crosses.</summary>
        private static bool Contains(Polyline poly, double x, double y)
        {
            bool inside = false;
            for (int i = 0, j = poly.Count - 2; i < poly.Count - 1; j = i++)
            {
                double xi = poly[i].X, yi = poly[i].Y, xj = poly[j].X, yj = poly[j].Y;
                if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
            }
            return inside;
        }

        /// <summary>Whether a box (seen from above) overlaps the box of any side of the polyline.</summary>
        private static bool TouchesSide(Polyline poly, double x0, double y0, double x1, double y1)
        {
            for (int i = 0; i < poly.Count - 1; i++)
            {
                Point3d a = poly[i], b = poly[i + 1];
                if (Math.Max(a.X, b.X) < x0 || Math.Min(a.X, b.X) > x1 || Math.Max(a.Y, b.Y) < y0 || Math.Min(a.Y, b.Y) > y1) continue;
                return true;
            }
            return false;
        }

        /// <summary>
        /// A vertical wall mesh standing on the boundary, from z0 to z1, used as a cutter. Only the boundary's sides that
        /// pass over the tile (its box, seen from above) are included, which keeps the cut quick.
        /// </summary>
        private static Mesh Wall(Polyline pl, BoundingBox tile, double z0, double z1)
        {
            if (pl == null || pl.Count < 3) return null;
            var m = new Mesh();
            for (int i = 0; i < pl.Count - 1; i++)
            {
                Point3d a = pl[i], b = pl[i + 1];
                if (Math.Max(a.X, b.X) < tile.Min.X || Math.Min(a.X, b.X) > tile.Max.X ||
                    Math.Max(a.Y, b.Y) < tile.Min.Y || Math.Min(a.Y, b.Y) > tile.Max.Y) continue;
                int n = m.Vertices.Count;
                m.Vertices.Add(a.X, a.Y, z0); m.Vertices.Add(b.X, b.Y, z0); m.Vertices.Add(b.X, b.Y, z1); m.Vertices.Add(a.X, a.Y, z1);
                m.Faces.AddFace(n, n + 1, n + 2, n + 3);
            }
            if (m.Faces.Count == 0) return null;
            m.Normals.ComputeNormals();
            return m;
        }
    }
}
