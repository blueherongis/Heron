// The new version of Multi Move to Topo, which will replace the one in MultiMoveToTopo.cs.  While it is being built both are on
// the Utilities tab with the same name; this one says "New" under the component.
//
// Buildings and other solid objects move straight up or down without changing shape.  Points, curves, surfaces and open meshes are
// draped: they take on the shape of the terrain (see Topography/DrapedShape.cs).  Flat regions, such as the parks and plazas from
// Import OSM, are draped in Detailed mode; otherwise they stay flat and move like a building.
//
// The steps:
// 1. Read every object and decide what it is.
// 2. Sort the objects into groups.  Only a group with a building in it moves as one piece.
// 3. Find the ground under everything.
// 4. Copy and move the solid objects, and make the draped ones.  The input geometry itself is never changed.
//
// Only finding the ground runs on several threads at once.  Finding the bases and copying the objects were measured to be two to
// three times slower that way, because the threads keep waiting for each other to be given memory.
//
// How a group is placed (see PlaceGroup): the objects whose base is at the group's lowest height are the ones that stand on the
// ground, and only the ground under those counts.  Everything else in the group rides along.  So the upper floors of a tower stay
// at their height, and one that sticks out over lower ground can't pull the tower down with it.
//
// Which branches make a group (see GroupsOf): normally each branch is one.  With Sub-Branches on, a branch and its sub-branches are.
//
// Finding the ground is explained in Topography/TerrainGround.cs and finding an object's base in Topography/FootprintFinder.cs.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Heron.Topography;
using Rhino.Geometry;

namespace Heron
{
    public class MultiMoveToTopoNew : HeronComponent
    {
        public MultiMoveToTopoNew()
          : base("Multi Move to Topo", "MMoveToTopo",
              "Move objects straight up or down onto a topography mesh.  Breps, extrusions, boxes, closed meshes and closed SubDs keep " +
              "their shape.  Points, curves, surfaces and open meshes are draped over the topography.  The " +
              "ground is checked under the whole base of each solid object, and it does not matter whether an object " +
              "starts above or below the topography.  Solid objects on one branch move together, so a building " +
              "made of several parts stays in one piece.  Draped shapes are trimmed at the edge of the " +
              "topography; solid objects, flat Breps that stay flat and surfaces moved by their control points stay whole.  Objects with no " +
              "topography under them come out as empty items.",
              "Utilities")
        {
            Message = "New";
        }

        public override GH_Exposure Exposure => GH_Exposure.tertiary;

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddMeshParameter("Topography Mesh", "topoMesh", "Mesh representing the topography to which to move objects.", GH_ParamAccess.item);
            pManager.AddGeometryParameter("Feature Geometry", "featureGeometry", "Geometry to move to the topography: points, curves, surfaces, " +
                "Breps, extrusions, boxes, meshes and SubDs.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Placement", "placement", "Where the base of a solid object sits when the ground under it is not level.  " +
                "Lowest (the default) puts it at the lowest ground, so nothing floats, but the uphill side is partly buried.  " +
                "Highest puts it at the highest ground, so nothing is buried, but the downhill side floats.  Average is in between.",
                GH_ParamAccess.item, "Lowest");
            pManager.AddBooleanParameter("Group", "group", "True (the default) moves all objects on a branch by the same amount if there is a solid object " +
                "among them, so the parts of a building keep their places relative to each other.  A branch without solid objects is not a " +
                "group: each object on it is draped on its own.  False treats every object on its own.", GH_ParamAccess.item, true);
            pManager.AddBooleanParameter("Sub-Branches", "subBranches", "True moves a branch and its sub-branches together as one group.  Turn " +
                "this on for buildings from Import OSM: it puts the parts of a building, such as the upper floors of a tower, on sub-branches of " +
                "the building's branch, for example {1;7;0} and {1;7;1} under {1;7}, and without this every part drops to the ground.  " +
                "False (the default) treats every branch as its own group.  It has no effect when Group is False.",
                GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Detailed", "detailed", "True makes draped shapes lie on the topography everywhere: curves get a point " +
                "at every edge of the topography mesh they cross, and open meshes and flat regions (such as roads and parks) become meshes cut " +
                "from the topography mesh, with their holes.  False (the default) is faster: it only moves the corners of curves and open meshes " +
                "and the control points of surfaces, and flat Breps stay flat.  It makes no difference to buildings.", GH_ParamAccess.item, false);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddGeometryParameter("Moved Geometry", "movedGeometry", "Resulting moved feature geometry, in the same order as the input.  " +
                "Objects that could not be placed are empty items.", GH_ParamAccess.tree);
        }

        /// <summary>
        /// What is known about one object while it is being worked on.
        /// </summary>
        private sealed class Item
        {
            public IGH_GeometricGoo Input;
            public IGH_GeometricGoo Output;
            public List<IGH_GeometricGoo> Pieces;   // all parts, if a curve was cut into several; Output is the first
            public Footprint Footprint;   // the base, if this object can move without changing shape
            public bool IsFlat;           // a flat region: it has a base, but it isn't a building
            public bool MovesWithGroup;   // in a group with a building
            public DrapedShape Shape;     // the shape to drape, or null if this object moves without changing shape
            public double BaseZ;
            public GroundHeights Ground;
            public string Problem;        // why it can't be moved, or null
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            GH_Mesh topo = null;
            string placement = "Lowest";
            bool grouped = true, subBranches = false, detailed = false;
            if (!DA.GetData(0, ref topo) || topo?.Value == null) return;
            if (!DA.GetDataTree(1, out GH_Structure<IGH_GeometricGoo> features)) return;
            DA.GetData(2, ref placement);
            DA.GetData(3, ref grouped);
            DA.GetData(4, ref subBranches);
            DA.GetData(5, ref detailed);
            if (subBranches && !grouped)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Sub-Branches has no effect while Group is False.");

            placement = (placement ?? "").Trim().ToLowerInvariant();
            if (placement != "lowest" && placement != "average" && placement != "highest")
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Placement must be Lowest, Average or Highest.");
                return;
            }
            if (topo.Value.Faces.Count == 0)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "The Topography Mesh has no faces.");
                return;
            }

            double tolerance = DocumentTolerance();
            ///Put the objects of all branches in one list, so the threads always have work, even when everything is on one branch.
            ///Keep the branches as well, for the groups and the output.
            List<Item[]> branches = features.Branches.Select(b => b.Select(g => new Item { Input = g }).ToArray()).ToList();
            Item[] items = branches.SelectMany(b => b).ToArray();

            ///Leave one processor free for the screen
            ParallelOptions threads = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) };

            ///Step 1: read every object.  An error is kept with its object, so one bad object can't stop the rest.
            foreach (Item item in items) Try(item, "could not be read", () => ReadSolid(item, tolerance));

            ///Step 2: the groups.  Everything that isn't in a group with a building is on its own, and draped if it can be.
            List<List<Item>> groups = grouped
                ? GroupsOf(features.Paths, branches, subBranches).Where(g => g.Count > 1 && g.Any(i => i.Footprint != null && !i.IsFlat)).ToList()
                : new List<List<Item>>();
            foreach (List<Item> group in groups) foreach (Item item in group) item.MovesWithGroup = true;
            foreach (Item item in items)
            {
                if (item.Problem != null || item.MovesWithGroup || item.Footprint != null && !(item.IsFlat && detailed)) continue;
                Try(item, "could not be read", () => item.Shape = DrapedShape.Read(item.Input, detailed, tolerance));
                if (item.Shape == null && item.Problem == null) item.Problem = item.Input.TypeName + " objects, not supported";
            }

            ///Step 3: the ground
            Item[] placed = items.Where(i => i.Shape == null && i.Footprint != null).ToArray();
            Item[] draped = items.Where(i => i.Shape != null).ToArray();
            TerrainGround terrain = new TerrainGround(topo.Value,
                placed.Select(i => i.Footprint).Concat(draped.Select(i => i.Shape.Footprint)), tolerance);
            Parallel.For(0, placed.Length, threads, i => placed[i].Ground = terrain.Under(placed[i].Footprint));
            Parallel.For(0, draped.Length, threads, i => Try(draped[i], "could not be draped", () => draped[i].Shape.Find(terrain)));
            foreach (List<Item> group in groups) PlaceGroup(group, tolerance);

            ///Step 4: move and make
            foreach (Item item in items)
            {
                if (item.Problem != null) continue;
                if (item.Shape != null) Try(item, "could not be draped", () =>
                {
                    item.Pieces = item.Shape.Make();
                    item.Output = item.Pieces.FirstOrDefault();
                });
                else if (item.Ground.Found)
                {
                    double target = placement == "lowest" ? item.Ground.Lowest : placement == "highest" ? item.Ground.Highest : item.Ground.Average;
                    Try(item, "could not be moved", () => item.Output = MovedCopy(item.Input, new Vector3d(0, 0, target - item.BaseZ)));
                }
                if (item.Output == null && item.Problem == null) item.Problem = "no topography under them";
            }

            WarnAbout(items);

            GH_Structure<IGH_GeometricGoo> moved = new GH_Structure<IGH_GeometricGoo>();
            for (int b = 0; b < branches.Count; b++)
            {
                ///Every branch comes out on its own path, also an empty one, so data on the same paths still belongs to it.
                ///All pieces of a cut curve stay on the curve's branch.
                moved.EnsurePath(features.Paths[b]);
                foreach (Item item in branches[b])
                {
                    if (item.Pieces != null && item.Pieces.Count > 1) moved.AppendRange(item.Pieces, features.Paths[b]);
                    else moved.Append(item.Output, features.Paths[b]);
                }
            }
            DA.SetDataTree(0, moved);
        }

        /// <summary>
        /// Runs one step for one object.  If it fails, the object is left out and the reason is kept for the warning.
        /// </summary>
        private static void Try(Item item, string problem, Action step)
        {
            try { step(); }
            catch (Exception) { item.Problem = problem; }
        }

        /// <summary>
        /// Sorts the objects into groups that move together.
        /// </summary>
        private static IEnumerable<List<Item>> GroupsOf(IList<GH_Path> paths, List<Item[]> branches, bool subBranches)
        {
            if (!subBranches) return branches.Select(b => b.ToList());

            ///A path is a list of numbers, and a sub-branch has the numbers of its branch plus one or more of its own.  To find the
            ///branch a path belongs to, we need to know how many numbers to keep.  Import OSM puts ways under {1;...}, relations
            ///under {2;...} and loose building parts under {3;...}, so look at each first number separately: the shortest path that
            ///starts with it shows how long a building's own path is.  For example, {1;5}, {1;6}, {1;7;0} and {1;7;1} are three
            ///groups: {1;5}, {1;6} and {1;7}.  This also works if branch {1;7} itself was filtered out on the way here.
            Dictionary<int, int> shortest = new Dictionary<int, int>();
            foreach (GH_Path path in paths)
                if (path.Length > 0 && (!shortest.TryGetValue(path[0], out int length) || path.Length < length)) shortest[path[0]] = path.Length;

            ///Use the path's text as the key, because a dictionary sees two GH_Paths with the same numbers as different
            Dictionary<string, List<Item>> groups = new Dictionary<string, List<Item>>();
            for (int b = 0; b < branches.Count; b++)
            {
                GH_Path path = paths[b];
                string key = path.Length == 0 ? "" : string.Join(";", path.Indices.Take(shortest[path[0]]));
                if (!groups.TryGetValue(key, out List<Item> group)) groups[key] = group = new List<Item>();
                group.AddRange(branches[b]);
            }
            return groups.Values;
        }

        /// <summary>
        /// Gives every object in a group the same base and the same ground, which makes them all move by the same amount.
        /// </summary>
        private static void PlaceGroup(List<Item> group, double tolerance)
        {
            List<Item> solids = group.Where(i => i.Footprint != null).ToList();

            ///Only the lowest objects stand on the ground
            double baseZ = solids.Min(i => i.BaseZ);
            GroundHeights ground = new GroundHeights();
            foreach (Item i in solids) if (i.BaseZ <= baseZ + tolerance) ground.Add(i.Ground);

            ///If those are all off the topography, the ground under the rest is the best there is
            if (!ground.Found) foreach (Item i in solids) ground.Add(i.Ground);

            foreach (Item i in group)
            {
                i.Ground = ground;
                i.BaseZ = baseZ;
                ///This includes curves, points and so on, such as the outline Import OSM leaves on a building's own branch
            }
        }

        /// <summary>
        /// Finds the base of an object that can move without changing shape.  Leaves the base empty for shapes to drape.
        /// </summary>
        private static void ReadSolid(Item item, double tolerance)
        {
            Footprint footprint = null;
            switch (item.Input)
            {
                case null:
                    item.Problem = "empty";
                    return;
                case GH_Brep brep when brep.Value != null:
                    ///An open Brep that isn't flat, such as walls without a roof, keeps its shape like a building
                    item.IsFlat = FootprintFinder.IsFlatRegion(brep.Value, tolerance);
                    footprint = FootprintFinder.FromBrep(brep.Value, tolerance);
                    break;
                case GH_Surface surface when surface.Value != null && (surface.Value.IsSolid || surface.Value.Faces.Count > 1 || !surface.Value.IsSurface):
                    ///A trimmed or closed surface.  Moving its control points would lose the trimming, so it is treated as a Brep.
                    item.IsFlat = FootprintFinder.IsFlatRegion(surface.Value, tolerance);
                    footprint = FootprintFinder.FromBrep(surface.Value, tolerance);
                    break;
                case GH_Extrusion extrusion when extrusion.Value != null:
                    footprint = FootprintFinder.FromExtrusion(extrusion.Value, tolerance);
                    break;
                case GH_Box box when box.Value.IsValid:
                    using (Brep boxBrep = box.Value.ToBrep()) footprint = FootprintFinder.FromBrep(boxBrep, tolerance);
                    break;
                case GH_Mesh mesh when mesh.Value != null && mesh.Value.IsClosed:
                    footprint = FootprintFinder.FromMesh(mesh.Value, tolerance);
                    break;
                case GH_SubD subD when subD.Value != null && subD.Value.IsSolid:
                    footprint = FootprintFinder.FromSubD(subD.Value, tolerance);
                    break;
                default:
                    if (!item.Input.IsValid) item.Problem = "not valid geometry";
                    return;
            }
            if (footprint.Edges.Count == 0) { item.Problem = "could not be read"; return; }
            item.Footprint = footprint;
            item.BaseZ = footprint.BaseZ;
        }

        /// <summary>
        /// Copies an object and moves the copy.  Moving the input itself would move it again every time Grasshopper recomputes.
        /// </summary>
        private static IGH_GeometricGoo MovedCopy(IGH_GeometricGoo input, Vector3d move)
        {
            switch (input)
            {
                case GH_Brep brep:
                    Brep b = brep.Value.DuplicateBrep();
                    b.Translate(move);
                    return new GH_Brep(b);
                case GH_Extrusion extrusion:
                    Extrusion e = (Extrusion)extrusion.Value.Duplicate();
                    e.Translate(move);
                    return new GH_Extrusion(e);
                case GH_Box box:
                    Box x = box.Value;   // Box is a struct, so this is already a copy
                    x.Transform(Transform.Translation(move));
                    return new GH_Box(x);
                case GH_Mesh mesh:
                    Mesh m = mesh.Value.DuplicateMesh();
                    m.Translate(move);
                    return new GH_Mesh(m);
                case GH_SubD subD:
                    SubD s = (SubD)subD.Value.Duplicate();
                    s.Translate(move);
                    return new GH_SubD(s);
                default:   // trimmed surfaces, and curves, points and so on in a group with a building
                    return input.DuplicateGeometry().Transform(Transform.Translation(move));
            }
        }

        /// <summary>
        /// One warning for everything that was left out or only partly on the topography.
        /// </summary>
        private void WarnAbout(Item[] items)
        {
            List<string> parts = items.Where(i => i.Output == null && i.Problem != null).GroupBy(i => i.Problem)
                .Select(g => g.Count() + " (" + g.Key + ")").ToList();
            int partly = items.Count(i => i.Output != null && (i.Shape == null ? i.Ground.PartlyOff : i.Shape.PartlyOff));
            string text = "";
            if (parts.Count > 0)
                text = "Not moved, out of " + items.Length + " objects: " + string.Join(", ", parts) + ".  They are empty items in the output.";
            if (partly > 0)
                text += (text == "" ? "" : "  ") + partly + " of " + items.Length + " objects are partly off the topography, alone or as part of a " +
                    "group.  They were placed whole, using the ground that is there.";
            if (text != "") AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, text);

            ///Trimming is expected, so it is only a remark
            int trimmed = items.Count(i => i.Output != null && i.Shape != null && i.Shape.Trimmed);
            int split = items.Count(i => i.Pieces != null && i.Pieces.Count > 1);
            if (trimmed > 0)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, trimmed + " of " + items.Length + " objects reach past the topography and were " +
                    "trimmed at its edge." + (split == 0 ? "" : "  " + split + " of them became several curves, so items after them on the same branch have moved down."));
        }

        protected override System.Drawing.Bitmap Icon => Properties.Resources.shp;

        public override Guid ComponentGuid => new Guid("51fbafe6-7e75-42c7-8d59-b578f9fbd6d5");
    }
}
