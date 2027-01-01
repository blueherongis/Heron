// Color Preview: shows shapes in color, with light and shadow and dark edges, like the preview of Import OSM.
//
// Grasshopper's own preview draws meshes with stored colors flat, so buildings of the same color run together, and its Custom Preview leaves them out in some
// display modes.  The drawing itself is in Osm/OsmPreview.cs, which Import OSM uses too.
//
// The steps:
// 1. Find the color for every shape: the given one, the ones stored in the mesh, or gray.
// 2. Hand everything to OsmPreview.  It joins the shapes the first time they are drawn.
// 3. The few kinds of shapes that it can't draw, such as blocks, are drawn by Grasshopper in the same color.
//
// Baking gives every object the color it is shown in, as its object color and, for meshes with colors, also stored in the mesh.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using Heron.Osm;
using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace Heron
{
    public class ColorPreview : HeronComponent
    {
        public ColorPreview()
          : base("Color Preview", "ColorPreview",
              "Show shapes in color, with light and shadow and dark edges, in all display modes.  Use it for the buildings and parks from Import OSM after they " +
              "were moved, for example with Multi Move to Topo.  Turn off the preview of the component before this one, or both are drawn on top of each other.  " +
              "Bake this component to get the shapes in Rhino in the colors shown here.",
              "Utilities")
        {
        }

        public override GH_Exposure Exposure => GH_Exposure.tertiary;

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddGeometryParameter("Geometry", "geometry", "Shapes to show: meshes, Breps, curves, points and others.  Turn off the preview of the " +
                "component they come from, or both are drawn on top of each other.", GH_ParamAccess.tree);
            pManager.AddColourParameter("Colors", "colors", "Colors to use instead of those stored in the meshes.  One color is used for everything.  Several are matched " +
                "to the shapes in order, branch by branch, and the last one repeats.  A building whose walls already have the given color keeps the color of its " +
                "roof, so the Colors of Import OSM can be used here.  If this is empty, meshes have their stored colors, and everything else is gray.", GH_ParamAccess.tree);
            pManager[1].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            if (!DA.GetDataTree(0, out GH_Structure<IGH_GeometricGoo> shapes)) return;
            DA.GetDataTree(1, out GH_Structure<GH_Colour> colors);
            // Branches without colors, such as those of an empty parameter, don't count if there are no colors at all
            bool given = colors != null && colors.DataCount > 0;
            if (given && colors.PathCount > 1 && colors.PathCount != shapes.PathCount)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"Geometry has {shapes.PathCount} branches and Colors has {colors.PathCount}, so some shapes may have the wrong color.");

            for (int b = 0; b < shapes.PathCount; b++)
            {
                var row = given ? colors.Branches[Math.Min(b, colors.PathCount - 1)] : null;
                for (int i = 0; i < shapes.Branches[b].Count; i++)
                {
                    var shape = shapes.Branches[b][i];
                    if (shape == null || !shape.IsValid) continue;
                    Color? color = row == null || row.Count == 0 ? null : row[Math.Min(i, row.Count - 1)]?.Value;
                    if (color != null) color = Color.FromArgb(255, color.Value);
                    _shapes.Add((shape, color));
                    _box.Union(shape.Boundingbox);
                    if (!_preview.AddAny(shape, color) && shape is IGH_PreviewData other) _others.Add((other, color));
                }
            }
        }

        // ---------- Baking ----------

        private readonly List<(IGH_GeometricGoo Shape, Color? Color)> _shapes = new List<(IGH_GeometricGoo, Color?)>();   // everything, with the given colors

        // Grasshopper only offers to bake a component if it has an output with shapes, or if it says so itself
        public override bool IsBakeCapable => !Locked && _shapes.Count > 0;

        public override void BakeGeometry(RhinoDoc doc, List<Guid> ids) => BakeGeometry(doc, null, ids);

        public override void BakeGeometry(RhinoDoc doc, ObjectAttributes chosen, List<Guid> ids)
        {
            if (Locked) return;
            chosen = chosen ?? doc.CreateDefaultAttributes();
            foreach (var (shape, given) in _shapes)
            {
                IGH_Goo bakes = shape;
                var color = given ?? OsmColors.Neutral;
                // A mesh with another color than the one stored in it needs a copy, because the stored one would win in Rhino.  A mesh without any color stays
                // like that, so that it has light and shadow in Rhino
                if (shape is GH_Mesh mesh && !OsmPreview.KeepsColors(mesh.Value, given, out color) && given != null && !HasOnly(mesh.Value, color))
                {
                    var copy = mesh.Value.DuplicateMesh();
                    copy.VertexColors.CreateMonotoneMesh(color);
                    bakes = new GH_Mesh(copy);
                }
                FeatureGeometryParam.BakeShape(doc, chosen, bakes, color, ids);
            }
        }

        private static bool HasOnly(Mesh mesh, Color color) => mesh.VertexColors.Count == mesh.Vertices.Count && mesh.VertexColors.All(c => c.ToArgb() == color.ToArgb());

        // ---------- The preview ----------

        private readonly OsmPreview _preview = new OsmPreview { OnTerrain = true };
        private readonly List<(IGH_PreviewData Shape, Color? Color)> _others = new List<(IGH_PreviewData, Color?)>();   // what Grasshopper draws
        private BoundingBox _box = BoundingBox.Empty;

        // Grasshopper calls this before every run, and also when the component can't run any more
        public override void ClearData()
        {
            base.ClearData();
            _preview.Clear();
            _others.Clear();
            _shapes.Clear();
            _box = BoundingBox.Empty;
        }

        // Grasshopper only asks a component to draw if it has an output with shapes, or if it says so itself
        public override bool IsPreviewCapable => true;

        public override BoundingBox ClippingBox => _box;

        public override void DrawViewportMeshes(IGH_PreviewArgs args)
        {
            if (Hidden || Locked) return;
            bool selected = Attributes.Selected;
            foreach (var (shape, color) in _others)
            {
                var material = selected ? args.ShadeMaterial_Selected : new DisplayMaterial(color ?? OsmColors.Neutral);
                if (selected && shape is GH_Mesh mesh)
                {
                    // Grasshopper would draw the stored colors, so the green look needs a copy without them
                    var plain = mesh.Value.DuplicateMesh();
                    plain.VertexColors.Clear();
                    args.Display.DrawMeshShaded(plain, material);
                    continue;
                }
                shape.DrawViewportMeshes(new GH_PreviewMeshArgs(args.Viewport, args.Display, material, args.MeshingParameters));
            }
            _preview.DrawMeshes(args, selected);
        }

        public override void DrawViewportWires(IGH_PreviewArgs args)
        {
            if (Hidden || Locked) return;
            bool selected = Attributes.Selected;
            foreach (var (shape, color) in _others)
                shape.DrawViewportWires(new GH_PreviewWireArgs(args.Viewport, args.Display, selected ? args.WireColour_Selected : color ?? OsmColors.Neutral, args.DefaultCurveThickness));
            _preview.DrawWires(args, selected);
        }

        protected override Bitmap Icon => Properties.Resources.icon_color_preview;

        public override Guid ComponentGuid => new Guid("6AE6D95B-B10A-464C-8DC5-FE98975F3153");
    }
}
