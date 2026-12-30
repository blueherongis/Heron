// Lays points, curves, surfaces, open meshes and flat regions over the terrain, used by Multi Move to Topo.
//
// There are two ways to do it:
// - Fast: move the points the shape is made of (the corners of a polyline or mesh, the control points of a surface) straight up or
//   down onto the terrain.  Between those points the shape can still cut through the terrain or float above it.
// - Detailed: a curve gets a new point wherever it crosses from one terrain triangle to the next, and an open mesh or flat region
//   is replaced by the terrain's own triangles, cut to its outline.  So the result lies on the terrain everywhere.
//
// The work is split in three, because reading and making Rhino geometry is faster on one thread, and the terrain search on many:
// Read, then Find (on many threads), then Make.

using System;
using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace Heron.Topography
{
    internal sealed class DrapedShape
    {
        private enum Kind { Point, Curve, Surface, Mesh }

        private Kind _kind;
        private NurbsSurface _surface;
        private Mesh _mesh;

        private Point3d[] _places;       // Fast: the points to move
        private Footprint _area;         // Detailed: the area to cut out of the terrain
        private bool[] _found;           // which of the places have terrain
        private List<Point3d> _points;   // Detailed: the points of the result
        private List<MeshFace> _faces;   // Detailed: the faces of the result

        /// <summary>What to look for on the terrain.</summary>
        public Footprint Footprint { get; private set; }

        /// <summary>True if part of the shape has no terrain under it.</summary>
        public bool PartlyOff { get; private set; }

        /// <summary>
        /// Reads a shape, or returns null if it is of a type that can't be draped.
        /// </summary>
        public static DrapedShape Read(IGH_GeometricGoo goo, bool detailed, double tolerance)
        {
            switch (goo)
            {
                case GH_Point point:
                    return AtPlaces(new DrapedShape { _kind = Kind.Point }, new[] { point.Value });

                case GH_Mesh mesh when mesh.Value != null:
                    return OfMesh(mesh.Value, detailed);

                case GH_SubD subD when subD.Value != null:
                    return OfMesh(Mesh.CreateFromSubD(subD.Value, 2), detailed);

                case GH_Brep brep when brep.Value != null:
                    ///Only flat regions in Detailed mode get here
                    return OfArea(FootprintFinder.AreaOfBrep(brep.Value, tolerance));

                case GH_Surface surface when surface.Value != null:
                    if (detailed && FootprintFinder.IsFlatRegion(surface.Value, tolerance))
                        return OfArea(FootprintFinder.AreaOfBrep(surface.Value, tolerance));
                    NurbsSurface nurbs = surface.Value.Faces[0].UnderlyingSurface().ToNurbsSurface();
                    Point3d[] controls = new Point3d[nurbs.Points.CountU * nurbs.Points.CountV];
                    for (int i = 0; i < controls.Length; i++) nurbs.Points.GetPoint(i / nurbs.Points.CountV, i % nurbs.Points.CountV, out controls[i]);
                    return AtPlaces(new DrapedShape { _kind = Kind.Surface, _surface = nurbs }, controls);
            }

            ///Lines, polylines, arcs, circles, rectangles and all other curves
            Curve curve = null;
            if (!GH_Convert.ToCurve(goo, ref curve, GH_Conversion.Both) || curve == null) return null;
            bool straight = curve.TryGetPolyline(out Polyline polyline);
            if (!straight)
            {
                ///Follow a curved line with short straight pieces that stay within the model tolerance of it
                using (PolylineCurve pieces = curve.ToPolyline(tolerance, 0.0, 0.0, 0.0)) polyline = pieces?.ToPolyline();
                if (polyline == null) return null;
            }
            DrapedShape shape = new DrapedShape { _kind = Kind.Curve };
            if (!detailed && straight) return AtPlaces(shape, polyline.ToArray());
            shape.Footprint = new Footprint();
            shape.Footprint.Edges.AddRange(polyline.GetSegments());
            return shape;
        }

        private static DrapedShape AtPlaces(DrapedShape shape, Point3d[] places)
        {
            shape._places = places;
            shape.Footprint = new Footprint();
            foreach (Point3d p in places) shape.Footprint.Edges.Add(new Line(p, p));
            return shape;
        }

        private static DrapedShape OfMesh(Mesh mesh, bool detailed)
        {
            if (detailed) return OfArea(FootprintFinder.AreaOfMesh(mesh));
            return AtPlaces(new DrapedShape { _kind = Kind.Mesh, _mesh = mesh }, mesh.Vertices.ToPoint3dArray());
        }

        private static DrapedShape OfArea(Footprint area)
        {
            return new DrapedShape { _kind = Kind.Mesh, _area = area, Footprint = area };
        }

        /// <summary>
        /// Finds the terrain under the shape.  This is safe to run for many shapes at the same time.
        /// </summary>
        public void Find(TerrainGround terrain)
        {
            bool partlyOff = false;
            if (_area != null)
            {
                _points = new List<Point3d>();
                _faces = new List<MeshFace>();
                terrain.CutTo(_area, _points, _faces, out partlyOff);
            }
            else if (_places == null)
            {
                _points = terrain.Drape(Footprint.Edges, out partlyOff);
            }
            else
            {
                _found = new bool[_places.Length];
                for (int i = 0; i < _places.Length; i++)
                {
                    _found[i] = terrain.TryTop(_places[i].X, _places[i].Y, out double z);
                    if (_found[i]) _places[i].Z = z; else partlyOff = true;
                }
            }
            PartlyOff = partlyOff;
        }

        /// <summary>
        /// Makes the draped geometry, or returns null if there is no terrain under the shape.
        /// </summary>
        public IGH_GeometricGoo Make()
        {
            if (_area != null)
            {
                if (_faces.Count == 0) return null;
                Mesh mesh = new Mesh();
                mesh.Vertices.UseDoublePrecisionVertices = true;   // keeps it exactly on the terrain, also far from the origin
                mesh.Vertices.AddVertices(_points);
                mesh.Faces.AddFaces(_faces);
                mesh.Normals.ComputeNormals();
                return new GH_Mesh(mesh);
            }
            if (_found != null && !_found.Any(f => f)) return null;

            switch (_kind)
            {
                case Kind.Point:
                    return new GH_Point(_places[0]);

                case Kind.Curve:
                    ///Corners without terrain are left out
                    Polyline polyline = new Polyline(_points ?? _places.Where((p, i) => _found[i]).ToList());
                    return polyline.IsValid ? new GH_Curve(polyline.ToPolylineCurve()) : null;

                case Kind.Surface:
                    FillMissing();
                    int countV = _surface.Points.CountV;
                    for (int i = 0; i < _places.Length; i++)
                        _surface.Points.SetPoint(i / countV, i % countV, _places[i], _surface.Points.GetWeight(i / countV, i % countV));
                    return new GH_Surface(_surface);

                default:
                    FillMissing();
                    Mesh moved = _mesh.DuplicateMesh();
                    for (int i = 0; i < _places.Length; i++) moved.Vertices.SetVertex(i, _places[i]);
                    moved.FaceNormals.Clear();
                    moved.Normals.ComputeNormals();
                    return new GH_Mesh(moved);
            }
        }

        /// <summary>
        /// Gives points without terrain the height of the nearest point that has it, so a shape that hangs over the edge of the
        /// terrain runs on level instead of jumping back to where it started.
        /// </summary>
        private void FillMissing()
        {
            if (!PartlyOff) return;
            List<Point3d> found = _places.Where((p, i) => _found[i]).ToList();
            int[] missing = Enumerable.Range(0, _places.Length).Where(i => !_found[i]).ToArray();
            ///Compare them seen from above, because the heights of the missing ones mean nothing
            int m = 0;
            foreach (int[] nearest in RTree.Point3dKNeighbors(found.Select(p => new Point3d(p.X, p.Y, 0)),
                missing.Select(i => new Point3d(_places[i].X, _places[i].Y, 0)), 1))
                _places[missing[m++]].Z = found[nearest[0]].Z;
        }
    }
}
