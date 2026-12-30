// The new version of Multi Move to Topo, which will replace the one in MultiMoveToTopo.cs.  While it is being built both are on
// the Utilities tab with the same name; this one says "New" under the component.
//
// Solid objects move straight up or down without changing shape, in three steps:
// 1. Find the base of every object, then the ground under it.
// 2. Decide how far each object moves.  Objects in a group share one move, so they keep their places relative to each other.
// 3. Copy and move the objects.  The input geometry itself is never changed.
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
              "their shape and come out as the type they went in.  The ground is checked under the whole base of each object, and it does " +
              "not matter whether an object starts above or below the topography.  Objects on one branch move together, so a building made of " +
              "several parts stays in one piece.  Objects with no topography under them come out as " +
              "empty items, so the output still lines up with the input.",
              "Utilities")
        {
            Message = "New";
        }

        public override GH_Exposure Exposure => GH_Exposure.tertiary;

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddMeshParameter("Topography Mesh", "topoMesh", "Mesh representing the topography to which to move objects.", GH_ParamAccess.item);
            pManager.AddGeometryParameter("Feature Geometry", "featureGeometry", "Geometry to move to the topography: Breps, extrusions, boxes, " +
                "closed meshes and closed SubDs.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Placement", "placement", "Where the base of an object sits when the ground under it is not level.  " +
                "Lowest (the default) puts it at the lowest ground, so nothing floats, but the uphill side is partly buried.  " +
                "Highest puts it at the highest ground, so nothing is buried, but the downhill side floats.  Average is in between.",
                GH_ParamAccess.item, "Lowest");
            pManager.AddBooleanParameter("Group", "group", "True (the default) moves all objects on a branch by the same amount, so they keep their " +
                "places relative to each other.  False moves each object on its own.", GH_ParamAccess.item, true);
            pManager.AddBooleanParameter("Sub-Branches", "subBranches", "True moves a branch and its sub-branches together as one group.  Turn " +
                "this on for buildings from Import OSM: it puts the parts of a building, such as the upper floors of a tower, on sub-branches of " +
                "the building's branch, for example {1;7;0} and {1;7;1} under {1;7}, and without this every part drops to the ground.  " +
                "False (the default) treats every branch as its own group.  It has no effect when Group is False.",
                GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Detailed", "detailed", "For curves, surfaces and open meshes, which this version does not move yet.  " +
                "It makes no difference to solid objects.", GH_ParamAccess.item, false);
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
            public Footprint Footprint;   // the base, or null if this is not a solid object
            public bool RidesAlong;       // not a solid object, but in a group with one, so it moves with that
            public double BaseZ;
            public GroundHeights Ground;
            public string Problem;        // why it can't be moved, or null
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            GH_Mesh topo = null;
            string placement = "Lowest";
            bool grouped = true, subBranches = false;
            if (!DA.GetData(0, ref topo) || topo?.Value == null) return;
            if (!DA.GetDataTree(1, out GH_Structure<IGH_GeometricGoo> features)) return;
            DA.GetData(2, ref placement);
            DA.GetData(3, ref grouped);
            DA.GetData(4, ref subBranches);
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

            ///Step 1: the base of each object and the ground under it.  An error is kept with its object, so one bad object can't
            ///stop the rest.
            foreach (Item item in items)
            {
                try
                {
                    item.Footprint = FindFootprint(item, tolerance);
                    if (item.Footprint != null) item.BaseZ = item.Footprint.BaseZ;
                }
                catch (Exception) { item.Problem = "could not be read"; }
            }
            Item[] solids = items.Where(i => i.Footprint != null).ToArray();
            TerrainGround terrain = new TerrainGround(topo.Value, solids.Select(i => i.Footprint), tolerance);
            Parallel.For(0, solids.Length, threads, i => solids[i].Ground = terrain.Under(solids[i].Footprint));

            ///Step 2: the groups
            if (grouped)
                foreach (List<Item> group in GroupsOf(features.Paths, branches, subBranches)) PlaceGroup(group, tolerance);

            ///Step 3: move
            foreach (Item item in items.Where(i => i.Footprint != null || i.RidesAlong))
            {
                if (!item.Ground.Found) { item.Problem = "no topography under them"; continue; }
                double target = placement == "lowest" ? item.Ground.Lowest : placement == "highest" ? item.Ground.Highest : item.Ground.Average;
                try { item.Output = MovedCopy(item.Input, new Vector3d(0, 0, target - item.BaseZ)); }
                catch (Exception) { item.Problem = "could not be moved"; }
            }

            WarnAbout(items);

            GH_Structure<IGH_GeometricGoo> moved = new GH_Structure<IGH_GeometricGoo>();
            for (int b = 0; b < branches.Count; b++)
                moved.AppendRange(branches[b].Select(i => i.Output), features.Paths[b]);
            DA.SetDataTree(0, moved);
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
            if (group.Count < 2) return;
            List<Item> solids = group.Where(i => i.Footprint != null).ToList();
            if (solids.Count == 0) return;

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
                ///Curves, points and so on move with the solids, such as the outline Import OSM leaves on a building's own branch
                if (i.Footprint == null && i.Input != null && i.Input.IsValid) { i.RidesAlong = true; i.Problem = null; }
            }
        }

        /// <summary>
        /// Finds the base of an object, or returns null and says why it can't be moved.
        /// </summary>
        private static Footprint FindFootprint(Item item, double tolerance)
        {
            Footprint footprint = null;
            switch (item.Input)
            {
                case null:
                    item.Problem = "empty";
                    return null;
                case GH_Brep brep when brep.Value != null:
                    footprint = FootprintFinder.FromBrep(brep.Value, tolerance);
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
                case GH_Mesh mesh when mesh.Value != null:
                    item.Problem = "open meshes, not supported in this version yet";
                    return null;
                case GH_SubD subD when subD.Value != null:
                    item.Problem = "open SubDs, not supported in this version yet";
                    return null;
                default:
                    item.Problem = item.Input.IsValid ? item.Input.TypeName + " objects, not supported in this version yet" : "not valid geometry";
                    return null;
            }
            if (footprint.Edges.Count == 0) { item.Problem = "could not be read"; return null; }
            return footprint;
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
                default:   // anything that rides along in a group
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
            int partly = items.Count(i => i.Output != null && i.Ground.PartlyOff);
            string text = "";
            if (parts.Count > 0)
                text = "Not moved, out of " + items.Length + " objects: " + string.Join(", ", parts) + ".  They are empty items in the output.";
            if (partly > 0)
                text += (text == "" ? "" : "  ") + partly + " of " + items.Length + " objects are partly off the topography, alone or as part of a " +
                    "group.  They were placed using the ground that is there.";
            if (text != "") AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, text);
        }

        protected override System.Drawing.Bitmap Icon => Properties.Resources.shp;

        public override Guid ComponentGuid => new Guid("51fbafe6-7e75-42c7-8d59-b578f9fbd6d5");
    }
}
