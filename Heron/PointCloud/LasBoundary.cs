using System;
using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace Heron
{
    /// <summary>
    /// A clipping boundary for point clouds: a box (from boxes and Breps) or closed curves seen from above, with a height range.
    /// Plain numbers, so it can be used on any thread.
    /// </summary>
    ///Grasshopper geometry is turned into plain numbers once, here on the main thread, because the point readers on other
    ///threads test millions of points against it and shouldn't touch Rhino objects.
    internal sealed class LasBoundary
    {
        ///Infinity means no limit on that side, so the default boundary keeps every point
        public double MinX = double.NegativeInfinity, MinY = double.NegativeInfinity, MinZ = double.NegativeInfinity;
        public double MaxX = double.PositiveInfinity, MaxY = double.PositiveInfinity, MaxZ = double.PositiveInfinity;

        /// <summary>Outlines as x,y pairs, or null for a box.  A point inside an odd number of them is inside.</summary>
        public List<double[]> Rings;

        /// <summary>Text that changes whenever the boundary does, to tell runs apart.</summary>
        public string Key => string.Join("|", MinX, MinY, MaxX, MaxY, MinZ, MaxZ,
            Rings == null ? "" : string.Join(";", Rings.Select(r => string.Join(",", r))));

        /// <summary>
        /// Reads the boundary inputs.  Returns null and adds an error if they cannot be used.  With no boundary and no height range,
        /// returns a boundary that keeps everything.
        /// </summary>
        public static LasBoundary FromInputs(GH_Component component, IEnumerable<IGH_GeometricGoo> boundary, Interval zRange)
        {
            ///Steps: 1. turn each input into an outline or a box, 2. check they can be used together, 3. set the limits
            var result = new LasBoundary();
            bool hasZ = zRange.IsValid;
            double tolerance = Rhino.RhinoDoc.ActiveDoc?.ModelAbsoluteTolerance ?? 0.01;
            var rings = new List<double[]>();
            var bbox = BoundingBox.Empty;
            bool hasCurves = false, hasBoxes = false, any = false;

            ///Step 1.  "goo" is Grasshopper's name for a value on a wire.  "??" uses an empty list if no boundary was given.
            foreach (var goo in boundary ?? Enumerable.Empty<IGH_GeometricGoo>())
            {
                if (goo == null) continue;
                any = true;
                if (goo.CastTo(out Curve curve) && curve != null)
                {
                    if (!curve.IsClosed)
                    {
                        component.AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Skipped a curve that is not closed.");
                        continue;
                    }
                    ///Curves are turned into straight-sided outlines within the model's tolerance, and only their x and y are kept
                    var polyline = curve.ToPolyline(tolerance, Rhino.RhinoMath.ToRadians(1), 0, 0);
                    if (polyline == null || !polyline.TryGetPolyline(out Polyline pl) || pl.Count < 4) continue;
                    var ring = new double[(pl.Count - 1) * 2];
                    for (int i = 0; i < pl.Count - 1; i++) { ring[2 * i] = pl[i].X; ring[2 * i + 1] = pl[i].Y; }
                    rings.Add(ring);
                    bbox.Union(curve.GetBoundingBox(true));
                    hasCurves = true;
                }
                else
                {
                    ///Anything else (a box, a Brep, a mesh...) is used for its bounding box
                    var gb = goo.Boundingbox;
                    if (!gb.IsValid) continue;
                    bbox.Union(gb);
                    hasBoxes = true;
                }
            }

            ///Step 2
            if (hasCurves && hasBoxes)
            {
                component.AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Use either closed curves or boxes and Breps as the boundary, not both.");
                return null;
            }
            if (any && (!bbox.IsValid || (hasCurves && rings.Count == 0)))
            {
                component.AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "No usable clipping boundary.  Use a box, a Brep or closed curves.");
                return null;
            }

            ///Step 3.  Curves are seen from above, so they only limit x and y; a box also limits z.  A height range, if given, sets z.
            if (bbox.IsValid)
            {
                result.MinX = bbox.Min.X; result.MinY = bbox.Min.Y;
                result.MaxX = bbox.Max.X; result.MaxY = bbox.Max.Y;
                if (hasBoxes) { result.MinZ = bbox.Min.Z; result.MaxZ = bbox.Max.Z; }
            }
            if (hasZ) { result.MinZ = zRange.Min; result.MaxZ = zRange.Max; }
            if (hasCurves) result.Rings = rings;
            return result;
        }
    }
}
