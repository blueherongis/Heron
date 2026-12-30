// Finds the footprint of a solid object: the part of it that rests on the ground, used by Multi Move to Topo.
//
// Most buildings have a flat base, and its outline is the footprint.  The base is found by collecting the edges whose ends
// and middle are at the object's lowest height, allowing for rounding.  They count as a base if they form closed loops, that is,
// if every corner is reached by an even number of edges.
//
// Some objects have no flat base: a pipe on its side, a sphere, a tilted box.  Then the footprint is the object's whole outline
// seen from above, like its shadow at noon, made by meshing the object and looking at every face from above.

using System;
using System.Collections.Generic;
using Rhino.Geometry;

namespace Heron.Topography
{
    internal static class FootprintFinder
    {
        ///Curved edges are replaced by short straight pieces that turn by at most this much (about 11 degrees)
        private const double AngleTolerance = 0.2;

        /// <summary>
        /// A footprint of one single place, for a block that stands on its insertion point.
        /// </summary>
        public static Footprint AtPoint(Point3d point)
        {
            Footprint footprint = new Footprint { BaseZ = point.Z };
            footprint.Edges.Add(new Line(point, point));   // a piece without length
            return footprint;
        }

        public static Footprint FromExtrusion(Extrusion extrusion, double tolerance)
        {
            ///An upright extrusion, which is how Heron makes buildings: its lower profile is the base.
            ///Reading the profile avoids turning the extrusion into a Brep, which is slow.
            Vector3d direction = extrusion.PathTangent;
            if (Math.Abs(direction.Z) > 1.0 - 1e-9)
            {
                Footprint footprint = new Footprint { BaseZ = Math.Min(extrusion.PathStart.Z, extrusion.PathEnd.Z) };
                double end = extrusion.PathStart.Z <= extrusion.PathEnd.Z ? 0.0 : 1.0;
                bool flat = true, closed = true;
                for (int i = 0; i < extrusion.ProfileCount; i++)   // profile 0 is the outline, any others are holes
                {
                    using (Curve profile = extrusion.Profile3d(i, end))
                    {
                        if (profile == null) { flat = false; break; }
                        closed &= profile.IsClosed;
                        AddCurve(profile, tolerance, footprint.Edges);
                    }
                }
                ///Mitered ends are not flat, and an open profile has no inside
                foreach (Line e in footprint.Edges)
                    flat &= Math.Abs(e.FromZ - footprint.BaseZ) <= tolerance && Math.Abs(e.ToZ - footprint.BaseZ) <= tolerance;
                if (flat && footprint.Edges.Count > 0)
                {
                    if (closed) footprint.Regions.Add(footprint.Edges);
                    return footprint;
                }
            }
            using (Brep brep = extrusion.ToBrep()) return FromBrep(brep, tolerance);
        }

        public static Footprint FromBrep(Brep brep, double tolerance)
        {
            double[] z = new double[brep.Vertices.Count];
            double lowest = double.MaxValue;
            for (int i = 0; i < z.Length; i++)
            {
                z[i] = brep.Vertices[i].Location.Z;
                lowest = Math.Min(lowest, z[i]);
            }
            ///A curved face can hang below every corner.  The quick bounding box is never smaller than the object, so if it goes no
            ///lower than the corners, nothing hangs below them.  Otherwise get the exact box, which is slower.
            if (brep.GetBoundingBox(false).Min.Z < lowest - tolerance)
                lowest = Math.Min(lowest, brep.GetBoundingBox(true).Min.Z);

            HashSet<int> baseEdges = new HashSet<int>();
            foreach (BrepEdge edge in brep.Edges)
            {
                BrepVertex a = edge.StartVertex, b = edge.EndVertex;
                if (a == null || b == null || z[a.VertexIndex] > lowest + tolerance || z[b.VertexIndex] > lowest + tolerance) continue;
                if (Math.Abs(edge.PointAt(edge.Domain.Mid).Z - lowest) <= tolerance) baseEdges.Add(edge.EdgeIndex);
            }

            Footprint footprint = new Footprint { BaseZ = lowest };
            Dictionary<int, bool> baseFaces = new Dictionary<int, bool>();
            Dictionary<int, int> ends = new Dictionary<int, int>();   // how many outline edges reach each corner
            foreach (int e in baseEdges)
            {
                BrepEdge edge = brep.Edges[e];
                ///A base can be made of several faces.  An edge with base faces on both sides is inside the outline, not part of it.
                int sides = 0;
                foreach (int f in edge.AdjacentFaces())
                {
                    if (!baseFaces.TryGetValue(f, out bool isBase)) baseFaces[f] = isBase = IsBaseFace(brep.Faces[f], baseEdges, lowest, tolerance);
                    if (isBase) sides++;
                }
                if (sides > 1) continue;
                int a = edge.StartVertex.VertexIndex, b = edge.EndVertex.VertexIndex;
                ends[a] = ends.TryGetValue(a, out int na) ? na + 1 : 1;
                ends[b] = ends.TryGetValue(b, out int nb) ? nb + 1 : 1;
                AddCurve(edge, tolerance, footprint.Edges);
            }
            bool closed = footprint.Edges.Count > 0;
            foreach (int n in ends.Values) closed &= n % 2 == 0;
            if (closed)
            {
                footprint.Regions.Add(footprint.Edges);
                return footprint;
            }

            ///No flat base, so use the whole outline seen from above
            footprint = new Footprint { BaseZ = lowest };
            foreach (Mesh part in Mesh.CreateFromBrep(brep, MeshingParameters.FastRenderMesh) ?? new Mesh[0])
            {
                AddFaces(part, footprint, double.MaxValue);
                part.Dispose();
            }
            return footprint;
        }

        /// <summary>
        /// Is this a flat region, such as a park, rather than a building?  It is if it is open and all at one height.
        /// </summary>
        public static bool IsFlatRegion(Brep brep, double tolerance)
        {
            if (brep.IsSolid) return false;
            BoundingBox box = brep.GetBoundingBox(false);
            if (box.Max.Z - box.Min.Z > tolerance) box = brep.GetBoundingBox(true);   // slower, but exact
            return box.Max.Z - box.Min.Z <= tolerance;
        }

        /// <summary>
        /// The area of a mesh seen from above, as one small region for each face.
        /// </summary>
        public static Footprint AreaOfMesh(Mesh mesh)
        {
            Footprint area = new Footprint();
            AddFaces(mesh, area, double.MaxValue);
            area.Edges.Clear();   // only the regions are needed to cut the terrain
            return area;
        }

        /// <summary>
        /// The area of a flat region, with its holes.
        /// </summary>
        public static Footprint AreaOfBrep(Brep brep, double tolerance)
        {
            ///Simple planes gives as few faces as possible.  Curved outlines are followed to within ten times the model tolerance.
            Footprint area = new Footprint();
            using (MeshingParameters settings = new MeshingParameters { SimplePlanes = true, Tolerance = 10.0 * tolerance, JaggedSeams = false })
                foreach (Mesh part in Mesh.CreateFromBrep(brep, settings) ?? new Mesh[0])
                {
                    AddFaces(part, area, double.MaxValue);
                    part.Dispose();
                }
            area.Edges.Clear();
            return area;
        }

        private static bool IsBaseFace(BrepFace face, HashSet<int> baseEdges, double lowest, double tolerance)
        {
            ///Check the middle first, because it rules out walls straight away
            if (Math.Abs(face.PointAt(face.Domain(0).Mid, face.Domain(1).Mid).Z - lowest) > tolerance) return false;
            foreach (int e in face.AdjacentEdges()) if (!baseEdges.Contains(e)) return false;
            return true;
        }

        public static Footprint FromMesh(Mesh mesh, double tolerance)
        {
            Footprint footprint = new Footprint { BaseZ = double.MaxValue };
            for (int i = 0; i < mesh.Vertices.Count; i++) footprint.BaseZ = Math.Min(footprint.BaseZ, mesh.Vertices.Point3dAt(i).Z);
            AddFaces(mesh, footprint, footprint.BaseZ + tolerance);
            if (footprint.Edges.Count == 0) AddFaces(mesh, footprint, double.MaxValue);   // no flat base
            return footprint;
        }

        public static Footprint FromSubD(SubD subD, double tolerance)
        {
            ///Density 2 gives a mesh that follows the smooth surface closely enough to find where it touches the ground
            using (Mesh mesh = Mesh.CreateFromSubD(subD, 2)) return FromMesh(mesh, tolerance);
        }

        /// <summary>
        /// Adds every mesh face that has no corner above a height.  Each face is a small region of its own.
        /// </summary>
        private static void AddFaces(Mesh mesh, Footprint footprint, double highest)
        {
            Point3d[] points = mesh.Vertices.ToPoint3dArray();
            foreach (MeshFace face in mesh.Faces)
            {
                Point3d a = points[face.A], b = points[face.B], c = points[face.C], d = points[face.D];
                if (a.Z > highest || b.Z > highest || c.Z > highest || d.Z > highest) continue;
                List<Line> region = new List<Line>(4) { new Line(a, b), new Line(b, c) };
                if (face.IsQuad) region.Add(new Line(c, d));
                region.Add(new Line(d, a));   // in a triangle, D is the same corner as C
                footprint.Edges.AddRange(region);
                footprint.Regions.Add(region);
            }
        }

        /// <summary>
        /// Adds a curve as straight pieces.
        /// </summary>
        private static void AddCurve(Curve curve, double tolerance, List<Line> edges)
        {
            if (curve.IsLinear(tolerance)) { edges.Add(new Line(curve.PointAtStart, curve.PointAtEnd)); return; }
            if (!curve.TryGetPolyline(out Polyline polyline))
            {
                using (PolylineCurve pieces = curve.ToPolyline(0.0, AngleTolerance, 0.0, 0.0)) polyline = pieces?.ToPolyline();
            }
            if (polyline != null) edges.AddRange(polyline.GetSegments());
        }
    }
}
