// Multi Move to Topo: puts buildings on a terrain and drapes everything else over it.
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
// A block, such as a tree, stands on its insertion point: only the ground at that one point counts, not the ground under the whole
// tree, and the block's own geometry is never looked at.  Blocks don't make a group, so a thousand trees on one branch each find
// their own place.  In a group with a building they ride along with it.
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
    public class MultiMoveToTopo : HeronComponent
    {
        public MultiMoveToTopo()
          : base("Multi Move to Topo", "MMoveToTopo",
              "Place the buildings, roads, parks and other objects of a site model on a terrain (topography) mesh.  " +
              "Solids move up or down and keep their shape.  Everything else is draped over the terrain.",
              "Utilities")
        {
        }

        public override GH_Exposure Exposure => GH_Exposure.tertiary;

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddMeshParameter("Topography Mesh", "topoMesh", "Terrain mesh to put the objects on.", GH_ParamAccess.item);
            pManager.AddGeometryParameter("Feature Geometry", "featureGeometry", "Objects to put on the topography: points, curves, surfaces, " +
                "Breps, extrusions, boxes, meshes, SubDs and blocks.  A block, such as a tree, moves so that its insertion point lands on the " +
                "topography, each one on its own.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Placement", "placement", "Where a building or other solid object sits on sloping ground.  " +
                "Lowest (the default): at the lowest ground under it, so nothing floats, but the uphill side is partly buried.  " +
                "Highest: at the highest ground, so nothing is buried, but the downhill side floats.  Average: in between.",
                GH_ParamAccess.item, "Lowest");
            pManager.AddBooleanParameter("Group", "group", "True (the default) moves everything on a branch together if there is a solid object " +
                "on it, so the parts of a building stay in place.  Branches without solid objects are not grouped; everything on them is " +
                "draped on its own.  False moves or drapes every object on its own.", GH_ParamAccess.item, true);
            pManager.AddBooleanParameter("Sub-Branches", "subBranches", "Turn this on for buildings from Import OSM.  True keeps a branch and " +
                "its sub-branches together as one group.  Import OSM puts the parts of a building, such as the upper floors of a tower, on " +
                "sub-branches like {0;0;6;7;0} and {0;0;6;7;1}, and without this every part drops to the ground.  False (the default) treats every " +
                "branch as its own group.  It has no effect when Group is False.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Detailed", "detailed", "True (the default) makes draped shapes follow the terrain everywhere.  Curves get a point " +
                "at every edge of the topography mesh they cross.  Flat regions, such as parks, and open meshes, such as roads, are cut from " +
                "the topography mesh, with their holes, and come out as meshes.  False only moves the corners of curves and open " +
                "meshes, and flat Breps stay flat.  Curves and open meshes are always trimmed at the edge of the topography, and flat regions " +
                "only when this is True.  Surfaces that aren't flat always move by their control points and are not trimmed.  " +
                "Turn it off for lighter results, or to keep flat Breps as Breps.  It makes no difference to buildings.", GH_ParamAccess.item, true);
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
            public bool IsBlock;          // a block: it stands on its insertion point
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
            bool grouped = true, subBranches = false, detailed = true;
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
            string groupRemark = null;
            List<List<Item>> groups = grouped
                ? GroupsOf(features.Paths, branches, subBranches, out groupRemark).Where(g => g.Count > 1 && g.Any(i => i.Footprint != null && !i.IsFlat && !i.IsBlock)).ToList()
                : new List<List<Item>>();
            if (groupRemark != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, groupRemark);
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
        /// Sorts the objects into groups that move together.  The remark tells the user when the paths alone don't show which
        /// branches belong together, and is null otherwise.
        /// </summary>
        private static IEnumerable<List<Item>> GroupsOf(IList<GH_Path> paths, List<Item[]> branches, bool subBranches, out string remark)
        {
            remark = null;
            if (!subBranches) return branches.Select(b => b.ToList());

            ///A path is a list of numbers, and a sub-branch has the numbers of its branch plus one or more of its own.  To find the
            ///branch a path belongs to, we need to know how many numbers to keep.  Look at each first number separately: the shortest
            ///path that starts with it shows how long a building's own path is.  For example, {0;0;6;5}, {0;0;6;7;0} and {0;0;6;7;1} are
            ///two groups: {0;0;6;5} and {0;0;6;7}.  This also works if branch {0;0;6;7} itself was filtered out on the way here, as long
            ///as one other branch of that length, such as {0;0;6;5}, is left.
            Dictionary<int, int> shortest = new Dictionary<int, int>(), longest = new Dictionary<int, int>();
            foreach (GH_Path path in paths)
            {
                if (path.Length == 0) continue;
                if (!shortest.TryGetValue(path[0], out int min) || path.Length < min) shortest[path[0]] = path.Length;
                if (!longest.TryGetValue(path[0], out int max) || path.Length > max) longest[path[0]] = path.Length;
            }

            ///If only the parts of buildings are left, the shortest path is a part and not a building, and every part would drop to the
            ///ground.  PartsOnly recognizes the numbers of Import OSM.  Then the last number is the part, and the rest is the building.
            HashSet<int> partsOnly = new HashSet<int>(), unsure = new HashSet<int>();
            foreach (int first in shortest.Keys.Where(k => shortest[k] == longest[k]))
            {
                bool? parts = PartsOnly(first, shortest[first], paths, branches, shortest.Values.Contains(shortest[first] - 1));
                if (parts == true) partsOnly.Add(first);
                else if (parts == null) unsure.Add(first);
            }
            foreach (int first in partsOnly) shortest[first]--;

            ///Use the path's text as the key, because a dictionary sees two GH_Paths with the same numbers as different
            Dictionary<string, List<Item>> groups = new Dictionary<string, List<Item>>();
            for (int b = 0; b < branches.Count; b++)
            {
                GH_Path path = paths[b];
                string key = path.Length == 0 ? "" : string.Join(";", path.Indices.Take(shortest[path[0]]));
                if (!groups.TryGetValue(key, out List<Item> group)) groups[key] = group = new List<Item>();
                group.AddRange(branches[b]);
            }

            ///Tell the user when we had to assume something, could not decide, or found nothing to keep together
            ///The remark names a branch from the tree itself: the first part, and the building it belongs to
            string First(HashSet<int> firsts, int leaveOut)
            {
                GH_Path path = paths.First(p => p.Length > 0 && firsts.Contains(p[0]));
                return "{" + string.Join(";", path.Indices.Take(path.Length - leaveOut)) + "}";
            }
            if (partsOnly.Count > 0)
                remark = "Sub-Branches: the buildings' own branches, such as " + First(partsOnly, 1) + ", are missing.  The branches were taken for parts from Import OSM, " +
                    "so " + First(partsOnly, 0) + " moved together with all other sub-branches of " + First(partsOnly, 1) + ".";
            else if (unsure.Count > 0)
                remark = "Sub-Branches: each branch was moved on its own, because the branches could be whole buildings or the parts of one building.  " +
                    "If they are parts, also connect the building's own branch, " + First(unsure, 1) + ".";
            else if (paths.Count > 1 && groups.Count == paths.Count)
                remark = "Sub-Branches is on, but no branch here has sub-branches, so each branch was moved on its own.";
            return groups.Values;
        }

        /// <summary>
        /// Looks at the branches with one first number, which are all equally long, and decides if they are the parts of buildings from Import
        /// OSM.  Gives null if they could be parts, but could be whole buildings just as well.
        /// </summary>
        /// <param name="length">How many numbers the paths have.</param>
        /// <param name="shorterElsewhere">True if other branches in the tree have paths that are one number shorter.</param>
        private static bool? PartsOnly(int first, int length, IList<GH_Path> paths, List<Item[]> branches, bool shorterElsewhere)
        {
            ///Import OSM up to Heron 0.6.1 gave a building two numbers, {1;7} or {2;7}, and a part three.  Don't do this for other paths of
            ///three numbers: {0;1;5} and {0;1;6} may well be two buildings, and grouping them would be wrong.
            if (length == 3) return first == 1 || first == 2;

            ///Now a building has {input path;file;primary feature;feature} and a part one number more.  The input path has at least one number, so a
            ///part has at least five.
            if (length < 5) return false;

            ///Two kinds of trees can have the same length:
            ///  parts:             {...;file;6;building;part}
            ///  whole buildings:   {...;...;file;6;building}, with an input path that is one number longer
            ///Buildings are always primary feature 6.  So in a tree of parts, the third number from the end is 6 everywhere.  In a tree of whole
            ///buildings, the second number from the end is 6 for every solid object.  If both are true, they could be the parts of
            ///building 6, or whole buildings from file 6, and we can't tell.
            const int building = Heron.Osm.OsmPrimaryFeatures.Building;
            bool wholeIsPossible = true, anySolid = false;
            for (int b = 0; b < paths.Count; b++)
            {
                GH_Path path = paths[b];
                if (path.Length == 0 || path[0] != first) continue;
                if (path[length - 3] != building) return false;
                if (!branches[b].Any(i => i.Footprint != null && !i.IsFlat && !i.IsBlock)) continue;
                anySolid = true;
                if (path[length - 2] != building) wholeIsPossible = false;
            }
            if (!anySolid) return false;
            ///A shorter path elsewhere settles it: input paths normally all have the same length, so that one is a building
            if (!wholeIsPossible || shorterElsewhere) return true;
            return null;
        }

        /// <summary>
        /// Gives every object in a group the same base and the same ground, which makes them all move by the same amount.
        /// </summary>
        private static void PlaceGroup(List<Item> group, double tolerance)
        {
            ///A block rides along, so a tree beside a building can't pull it down
            List<Item> solids = group.Where(i => i.Footprint != null && !i.IsBlock).ToList();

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
                case GH_InstanceReference block when block.Value != null:
                    ///A block's transform turns the origin of its definition into the insertion point
                    item.IsBlock = true;
                    footprint = FootprintFinder.AtPoint(block.Value.Xform * Point3d.Origin);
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
                default:   // blocks, trimmed surfaces, and curves, points and so on in a group with a building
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
