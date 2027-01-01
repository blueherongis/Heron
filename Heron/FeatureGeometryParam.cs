// A geometry output for components that import features with data, such as Import OSM.  It is a normal geometry output with one addition: what is baked
// from it takes its data along.  Each object in Rhino gets the fields and values of its feature as attribute user text and, if there are any, its name and
// color.
//
// To use it, register it with pManager.AddParameter, and call Remember with the output trees at the end of SolveInstance.  Baking the whole component
// works too, because Grasshopper then asks every output to bake itself.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.DocObjects;

namespace Heron
{
    public class FeatureGeometryParam : Param_Geometry, IGH_BakeAwareObject
    {
        /// <summary>What is known about one shape.  The lists are the branches of its feature in the output trees, so nothing is copied.</summary>
        private struct Data { public List<GH_String> Fields, Values; public Color? Color; }

        // The shape itself is the key and not its place in the output, so this also works after the user flattens or grafts the output
        private readonly Dictionary<IGH_Goo, Data> _shapes = new Dictionary<IGH_Goo, Data>(ReferenceEqualityComparer.Instance);
        private string _nameField;

        /// <summary>Remembers the data that belongs to the shapes, for baking.</summary>
        /// <param name="fields">Names of the fields, on the same branches as the shapes.</param>
        /// <param name="values">Values of the fields, in the same order.</param>
        /// <param name="colors">A color for each shape at the same place in the tree, or null.</param>
        /// <param name="nameField">The field whose value becomes the name of the object in Rhino, or null.</param>
        public void Remember(GH_Structure<IGH_GeometricGoo> shapes, GH_Structure<GH_String> fields, GH_Structure<GH_String> values,
            GH_Structure<GH_Colour> colors = null, string nameField = null)
        {
            _nameField = nameField;
            foreach (var path in shapes.Paths)
            {
                if (!fields.PathExists(path) || !values.PathExists(path)) continue;
                List<IGH_GeometricGoo> branch = shapes[path];
                List<GH_Colour> branchColors = colors != null && colors.PathExists(path) ? colors[path] : null;
                for (int i = 0; i < branch.Count; i++)
                    if (branch[i] != null)
                        _shapes[branch[i]] = new Data { Fields = fields[path], Values = values[path], Color = i < branchColors?.Count ? branchColors[i]?.Value : null };
            }
        }

        // Grasshopper calls this before every run
        public override void ClearData()
        {
            base.ClearData();
            _shapes.Clear();
        }

        // Grasshopper's own versions of these two can't be overridden, so they are replaced
        void IGH_BakeAwareObject.BakeGeometry(RhinoDoc doc, List<Guid> ids) => Bake(doc, null, ids);

        void IGH_BakeAwareObject.BakeGeometry(RhinoDoc doc, ObjectAttributes attributes, List<Guid> ids) => Bake(doc, attributes, ids);

        private void Bake(RhinoDoc doc, ObjectAttributes chosen, List<Guid> ids)
        {
            // These have the layer and everything else that was picked in the bake window.  Each object gets a copy
            chosen = chosen ?? doc.CreateDefaultAttributes();
            foreach (var shape in VolatileData.AllData(true))
            {
                if (_shapes.TryGetValue(shape, out var data)) BakeShape(doc, chosen, shape, data.Color, ids, attributes => AddData(attributes, data));
                else BakeShape(doc, chosen, shape, null, ids);
            }
        }

        /// <summary>Bakes one shape.  Color Preview uses this too.</summary>
        /// <param name="chosen">What was picked in the bake window.  It isn't changed.</param>
        /// <param name="color">The object color, or null to leave it as it was picked.</param>
        /// <param name="addMore">Adds anything else to the attributes of the object, such as its name.</param>
        internal static void BakeShape(RhinoDoc doc, ObjectAttributes chosen, IGH_Goo shape, Color? color, List<Guid> ids, Action<ObjectAttributes> addMore = null)
        {
            if (!(shape is IGH_BakeAwareData bakes)) return;
            var attributes = chosen.Duplicate();
            if (color != null)
            {
                attributes.ColorSource = ObjectColorSource.ColorFromObject;
                attributes.ObjectColor = color.Value;
            }
            addMore?.Invoke(attributes);
            if (bakes.BakeGeometry(doc, attributes, out Guid id)) ids.Add(id);
        }

        private void AddData(ObjectAttributes attributes, Data data)
        {
            // Rhino sees keys that only differ in capitals as the same, and a key can only have one value.  The second one gets a number, so nothing is lost
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Math.Min(data.Fields.Count, data.Values.Count); i++)
            {
                string field = data.Fields[i]?.Value, value = data.Values[i]?.Value;
                if (string.IsNullOrEmpty(field)) continue;   // Rhino can't store a value without a key
                if (field == _nameField && !string.IsNullOrWhiteSpace(value)) attributes.Name = value;
                string key = field;
                for (int n = 2; !used.Add(key); n++) key = field + " (" + n + ")";
                attributes.SetUserString(key, string.IsNullOrEmpty(value) ? " " : value);   // Rhino leaves out a key without a value, so it gets a space
            }
        }

        public override GH_Exposure Exposure => GH_Exposure.hidden;

        public override Guid ComponentGuid => new Guid("8F2D61B7-0C5E-4A39-B7D4-E16A93C05B28");
    }
}
