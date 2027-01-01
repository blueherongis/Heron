// Straight Skeleton: the lines where the slopes of a roof meet, for any closed outline, and the line through the middle of a road or river.
//
// The steps:
// 1. Sort the curves of a branch into outlines and holes.  Curved parts become short straight lines.
// 2. Make the straight skeleton of each outline (see StraightSkeletons/StraightSkeleton.cs).  This is the same code that makes the roofs in Import OSM.
// 3. Give its lines and faces.  With an angle they go up like a roof.
// 4. Take the ridge lines of the skeleton and trim them to centerlines (see StraightSkeletons/Centerlines.cs).
//    If the skeleton can't be made, the centerlines come from a backup method (see StraightSkeletons/CenterlinesBackup.cs).
// Outlines don't depend on each other, so step 2 to 4 run on several threads.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Heron.Osm;
using Heron.StraightSkeletons;
using Rhino;
using Rhino.Geometry;

namespace Heron
{
    public class StraightSkeletonComponent : HeronComponent
    {
        public StraightSkeletonComponent()
          : base("Straight Skeleton", "Skeleton",
              "Find the straight skeleton of closed curves: the lines where the slopes meet if a roof goes up from all sides at the same angle.  " +
              "Also finds centerlines, the lines through the middle of long shapes such as roads, rivers and lakes.",
              "Utilities")
        {
        }

        public override GH_Exposure Exposure => GH_Exposure.quarternary;

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddCurveParameter("Boundary", "boundary", "Closed, flat curves.  Curves on the same branch belong together: a curve inside another one is a hole.", GH_ParamAccess.tree);
            pManager.AddNumberParameter("Angle", "angle", "The angle of the roof in degrees.  With 0 (the default) everything stays flat.  With 30, for example, " +
                "Skeleton and Faces go up from the boundary like a hipped roof of 30 degrees.", GH_ParamAccess.item, 0);
            pManager.AddNumberParameter("Trim", "trim", "How long a side branch of a centerline has to be to stay, compared with the width of the shape where the branch starts.  " +
                "With 1 (the default) branches shorter than the width are cut off.  A higher number cuts off more.  0 keeps everything, also the lines into the corners.",
                GH_ParamAccess.item, 1);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddLineParameter("Skeleton", "skeleton", "The lines of the straight skeleton.  Every outline gets its own branch.", GH_ParamAccess.tree);
            pManager.AddBrepParameter("Faces", "faces", "The faces between the lines, one for each side of the boundary, in the order of the sides.", GH_ParamAccess.tree);
            pManager.AddCurveParameter("Centerlines", "centerlines", "The lines through the middle, from junction to junction or up to the end of the shape.  They are always flat.", GH_ParamAccess.tree);
            pManager.AddNumberParameter("Widths", "widths", "The average width of the shape along each centerline.", GH_ParamAccess.tree);
        }

        /// <summary>One outline with its holes, and what was made of it.</summary>
        private sealed class Job
        {
            public GH_Path Path;
            public OsmPiece Piece;       // in the plane of the curves
            public Transform Back;       // from there to where the curves are
            public List<Line> Skeleton;
            public List<Brep> Faces;
            public List<Curve> Centerlines;
            public List<double> Widths;
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            if (!DA.GetDataTree(0, out GH_Structure<GH_Curve> boundary)) return;
            double angle = 0, trim = 1;
            DA.GetData(1, ref angle);
            DA.GetData(2, ref trim);
            if (!(angle >= 0 && angle < 90)) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Angle has to be at least 0 and less than 90 degrees."); return; }
            if (!(trim >= 0)) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Trim can't be less than 0."); return; }

            if (!GdalConfiguration.Configure(this)) return;   // GDAL checks the outlines
            double tolerance = DocumentTolerance();
            double unitsPerMeter = RhinoMath.UnitScale(UnitSystem.Meters, RhinoDoc.ActiveDoc?.ModelUnitSystem ?? UnitSystem.Meters);
            var jobs = new List<Job>();
            foreach (var path in boundary.Paths) Prepare(boundary.get_Branch(path).Cast<GH_Curve>().Select(c => c?.Value).ToList(), path, tolerance, jobs);

            double slope = Math.Tan(RhinoMath.ToRadians(angle));
            Parallel.ForEach(jobs, job =>
            {
                try { Solve(job, slope, trim, tolerance, unitsPerMeter); }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { /* told below */ }
            });

            var skeletons = new GH_Structure<GH_Line>();
            var faces = new GH_Structure<GH_Brep>();
            var centerlines = new GH_Structure<GH_Curve>();
            var widths = new GH_Structure<GH_Number>();
            foreach (var job in jobs)
            {
                skeletons.EnsurePath(job.Path); faces.EnsurePath(job.Path); centerlines.EnsurePath(job.Path); widths.EnsurePath(job.Path);
                if (job.Skeleton != null) skeletons.AppendRange(job.Skeleton.Select(l => new GH_Line(l)), job.Path);
                if (job.Faces != null) faces.AppendRange(job.Faces.Select(b => new GH_Brep(b)), job.Path);
                if (job.Centerlines != null) centerlines.AppendRange(job.Centerlines.Select(c => new GH_Curve(c)), job.Path);
                if (job.Widths != null) widths.AppendRange(job.Widths.Select(w => new GH_Number(w)), job.Path);
            }
            Tell(jobs.Where(j => j.Skeleton == null && j.Centerlines != null).Select(j => j.Path),
                "The straight skeleton could not be made, so Skeleton and Faces are empty, and Centerlines and Widths come from a backup method, for the outline on");
            Tell(jobs.Where(j => j.Skeleton == null && j.Centerlines == null).Select(j => j.Path), "Neither the straight skeleton nor the centerlines could be made for the outline on");
            Tell(jobs.Where(j => j.Faces != null && j.Faces.Contains(null)).Select(j => j.Path), "Some faces could not be made for the outline on");
            Tell(jobs.Where(j => j.Skeleton != null && j.Centerlines == null).Select(j => j.Path), "Centerlines could not be made for the outline on");
            DA.SetDataTree(0, skeletons);
            DA.SetDataTree(1, faces);
            DA.SetDataTree(2, centerlines);
            DA.SetDataTree(3, widths);
        }

        private void Tell(IEnumerable<GH_Path> paths, string what)
        {
            var all = paths.ToList();
            if (all.Count > 0) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, what + " " + string.Join(", ", all.Take(10)) + (all.Count > 10 ? " and " + (all.Count - 10) + " more" : "") + ".");
        }

        /// <summary>Makes the outlines and holes of a branch.  Each outline gets its own branch: that of the curves, with a number added.</summary>
        private void Prepare(List<Curve> curves, GH_Path path, double tolerance, List<Job> jobs)
        {
            var rings = new List<OsmRing>();
            Plane? plane = null;
            foreach (var curve in curves)
            {
                if (curve == null) continue;
                if (!curve.IsClosed) { AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "A curve on " + path + " isn't closed, so it was left out."); continue; }
                if (!curve.TryGetPlane(out Plane own, Math.Max(tolerance, curve.GetBoundingBox(false).Diagonal.Length * 1e-5)))
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "A curve on " + path + " isn't flat, so it was left out.");
                    continue;
                }
                // All curves of a branch are used in the plane of the first one.  Level curves use the X and Y of the model
                if (plane == null) plane = own.ZAxis.IsParallelTo(Vector3d.ZAxis, 1e-6) != 0 ? new Plane(own.Origin, Vector3d.XAxis, Vector3d.YAxis) : own;
                if (!curve.TryGetPolyline(out Polyline line)) line = curve.ToPolyline(tolerance, 0.1, 0, 0)?.ToPolyline();
                if (line == null || line.Count < 4) { AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "A curve on " + path + " has no area, so it was left out."); continue; }
                rings.Add(new OsmRing
                {
                    Role = "",
                    Points = line.Take(line.Count - 1).Select(p => { plane.Value.ClosestParameter(p, out double u, out double v); return new Point3d(u, v, 0); }).ToList()
                });
            }
            if (rings.Count == 0) return;
            int number = 0;
            foreach (var piece in OsmRegion.Make(rings, tolerance))
                jobs.Add(new Job { Path = path.AppendElement(number++), Piece = piece, Back = Transform.PlaneToPlane(Plane.WorldXY, plane.Value) });
            if (number == 0) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "The curves on " + path + " are too small or too thin, so they were left out.");
        }

        private static void Solve(Job job, double slope, double trim, double tolerance, double unitsPerMeter)
        {
            var rings = new[] { job.Piece.Outline }.Concat(job.Piece.Holes).ToList();
            var skeleton = StraightSkeleton.Make(rings, unitsPerMeter);
            Point3d Place(Point3d p, double up) { var q = new Point3d(p.X, p.Y, p.Z * up); q.Transform(job.Back); return q; }
            Centerlines middle;
            if (skeleton == null)
            {
                // Only the centerlines can still be made, with a backup that doesn't need the skeleton.  The caller tells that the rest is missing
                middle = Centerlines.FromEdgePoints(rings);
            }
            else
            {
                job.Skeleton = skeleton.Lines().Select(l => new Line(Place(l.From, slope), Place(l.To, slope))).ToList();
                // The skeleton is right within a millimeter, so the corners of a sloped face can be that far from flat, also if the model has a smaller tolerance
                double flatness = Math.Max(tolerance, 0.002 * unitsPerMeter * Math.Max(1, slope));
                job.Faces = skeleton.Faces.Select(f => Face(f.Points.Select(p => Place(p, slope)).ToList(), flatness)).ToList();

                // Without trimming everything stays, also the lines into the corners
                middle = Centerlines.From(skeleton, trim == 0);
            }

            job.Widths = new List<double>();
            job.Centerlines = new List<Curve>();
            foreach (var line in middle.Make(trim))
            {
                double length = 0, sum = 0;
                for (int i = 1; i < line.Count; i++)
                {
                    double part = new Point3d(line[i].X, line[i].Y, 0).DistanceTo(new Point3d(line[i - 1].X, line[i - 1].Y, 0));
                    length += part;
                    sum += part * (line[i].Z + line[i - 1].Z);   // twice the average of the two halves
                }
                if (length <= tolerance) continue;
                double width = sum / length;
                var flat = new Polyline(line.Select(p => new Point3d(p.X, p.Y, 0)));
                flat.ReduceSegments(Math.Max(tolerance, width * 0.005));   // fewer points, at most half a percent of the width away
                job.Widths.Add(width);
                job.Centerlines.Add(new Polyline(flat.Select(p => Place(p, 0))).ToPolylineCurve());
            }
        }

        private static Brep Face(List<Point3d> corners, double tolerance)
        {
            if (corners.Count == 3) return Brep.CreateFromCornerPoints(corners[0], corners[1], corners[2], tolerance);
            var line = new Polyline(corners);
            line.Add(line[0]);
            var made = Brep.CreatePlanarBreps(line.ToPolylineCurve(), tolerance);
            return made != null && made.Length == 1 ? made[0] : null;
        }

        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_straight_skeleton;

        public override Guid ComponentGuid => new Guid("3B0E8D52-7C41-4E6A-9F1B-D25A86C4E713");
    }
}
