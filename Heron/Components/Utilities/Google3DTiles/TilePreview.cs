// Google 3D Tiles, step 6 (continued): draws the tiles with their textures in the viewport, and bakes them.
// (See TilesetModels.cs for how the files fit together.)
// Grasshopper would normally draw mesh outputs in plain red. The components draw through this file instead.

using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Heron.Utilities.Google3DTiles
{
    /// <summary>
    /// Textured viewport preview and bake for Google 3D Tiles meshes (Windows and Mac; no System.Drawing imaging).
    /// Texture files are tracked per GH_Material; display materials are cached per texture file.
    /// </summary>
    public static class TilePreview
    {
        // Extra information attached to a material: its texture file. A ConditionalWeakTable does not keep the
        // material alive, so the entry disappears by itself once the material is no longer used.
        private static readonly ConditionalWeakTable<GH_Material, string> _textureOf = new ConditionalWeakTable<GH_Material, string>();
        private static readonly Dictionary<string, DisplayMaterial> _displayByTexture = new Dictionary<string, DisplayMaterial>(StringComparer.OrdinalIgnoreCase);
        private static readonly object _lock = new object();

        // Pictures with see-through parts, such as the PNGs of Get WMS Raster. Without being told, Rhino paints those parts white.
        private static readonly HashSet<string> _seeThrough = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Says that a texture file has see-through parts to show as such.</summary>
        public static void RegisterSeeThrough(string texturePath) { lock (_lock) { _seeThrough.Add(texturePath); } }

        private static bool IsSeeThrough(string texturePath) { lock (_lock) { return _seeThrough.Contains(texturePath); } }

        /// <summary>Remember which texture file a tile material uses (called where the material is created).</summary>
        public static void RegisterTexture(GH_Material material, string texturePath)
        {
            if (material == null || string.IsNullOrEmpty(texturePath)) return;
            lock (_lock) { _textureOf.AddOrUpdate(material, texturePath); }
        }

        /// <summary>Texture file of a tile material, or null.</summary>
        public static string TextureOf(GH_Material material)
        {
            if (material == null) return null;
            lock (_lock) { if (_textureOf.TryGetValue(material, out var p)) return p; }
            string path = null;
            try { path = material.Value?.GetBitmapTexture(true)?.FileName; } catch { }
            if (!string.IsNullOrEmpty(path)) RegisterTexture(material, path);
            return path;
        }

        /// <summary>Display material for a tile mesh: white, with its texture (cached per texture file).</summary>
        public static DisplayMaterial DisplayMaterialFor(GH_Material material)
        {
            var tex = TextureOf(material);
            if (string.IsNullOrEmpty(tex)) return material?.Value;
            lock (_lock)
            {
                if (_displayByTexture.TryGetValue(tex, out var dm)) return dm;
                if (IsSeeThrough(tex))
                {
                    var m = new Material { DiffuseColor = System.Drawing.Color.White };
                    m.SetBitmapTexture(tex);
                    m.AlphaTransparency = true;
                    dm = new DisplayMaterial(m);
                }
                else
                {
                    dm = new DisplayMaterial(System.Drawing.Color.White);
                    try { dm.SetBitmapTexture(tex, true); } catch { }
                }
                _displayByTexture[tex] = dm;
                return dm;
            }
        }

        /// <summary>Frees the cached display materials.</summary>
        public static void ClearDisplayMaterials()
        {
            lock (_lock)
            {
                foreach (var dm in _displayByTexture.Values) { try { dm.Dispose(); } catch { } }
                _displayByTexture.Clear();
            }
        }

        /// <summary>Draws each mesh with the material at the same position in the list. Called on every redraw, so it has to be quick.</summary>
        public static void Draw(IGH_PreviewArgs args, IList<Mesh> meshes, IList<GH_Material> mats)
        {
            if (meshes == null) return;
            for (int i = 0; i < meshes.Count; i++)
            {
                var m = meshes[i];
                if (m == null) continue;
                var dm = (mats != null && i < mats.Count) ? DisplayMaterialFor(mats[i]) : null;
                args.Display.DrawMeshShaded(m, dm ?? args.ShadeMaterial);
            }
        }

        /// <summary>
        /// Bake meshes with their materials: one render material per texture file (re-used across bakes
        /// by name), assigned to each object.
        /// </summary>
        public static void Bake(RhinoDoc doc, ObjectAttributes att, List<Guid> ids, IList<Mesh> meshes, IList<GH_Material> mats)
        {
            if (doc == null || meshes == null) return;
            var byTexture = new Dictionary<string, Rhino.Render.RenderMaterial>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < meshes.Count; i++)
            {
                var mesh = meshes[i];
                if (mesh == null) continue;
                var a = att != null ? att.Duplicate() : doc.CreateDefaultAttributes();
                var tex = (mats != null && i < mats.Count) ? TextureOf(mats[i]) : null;
                if (!string.IsNullOrEmpty(tex))
                {
                    if (!byTexture.TryGetValue(tex, out var rm))
                    {
                        string name = "G3DTile-" + System.IO.Path.GetFileNameWithoutExtension(tex);
                        // Already in the document from an earlier bake? Then use that one instead of adding a copy.
                        foreach (var existing in doc.RenderMaterials)
                            if (string.Equals(existing.Name, name, StringComparison.Ordinal)) { rm = existing; break; }
                        if (rm == null)
                        {
                            var m = new Material { Name = name, DiffuseColor = System.Drawing.Color.White };
                            m.SetBitmapTexture(tex);
                            if (IsSeeThrough(tex)) m.AlphaTransparency = true;
                            rm = Rhino.Render.RenderMaterial.CreateBasicMaterial(m, doc);
                            if (rm != null)
                            {
                                rm.Name = name;
                                doc.RenderMaterials.Add(rm);
                            }
                        }
                        byTexture[tex] = rm;
                    }
                    if (rm != null)
                    {
                        a.RenderMaterial = rm;
                        a.MaterialSource = ObjectMaterialSource.MaterialFromObject;
                    }
                }
                // Properties of the feature (e.g. a building in Cesium OSM Buildings) become the object's attribute user text.
                var props = mesh.GetUserStrings();
                foreach (string k in props) a.SetUserString(k, props[k]);
                var id = doc.Objects.AddMesh(mesh, a);
                if (id != Guid.Empty) ids.Add(id);
            }
        }
    }

    /// <summary>What a tiles component shows and bakes (UI thread).</summary>
    public sealed class TilePreviewData
    {
        public readonly List<Mesh> Meshes = new List<Mesh>();
        public readonly List<GH_Material> Materials = new List<GH_Material>();
        public BoundingBox Box = BoundingBox.Empty;

        public bool IsEmpty => Meshes.Count == 0;

        /// <summary>Replaces what is shown.</summary>
        public void Set(IEnumerable<Mesh> meshes, IEnumerable<object> mats)
        {
            Clear();
            if (meshes != null) foreach (var m in meshes) { Meshes.Add(m); if (m != null) Box.Union(m.GetBoundingBox(false)); }
            if (mats != null) foreach (var o in mats) Materials.Add(o as GH_Material);
        }

        public void Clear() { Meshes.Clear(); Materials.Clear(); Box = BoundingBox.Empty; }

        public void Draw(IGH_PreviewArgs args) => TilePreview.Draw(args, Meshes, Materials);

        /// <summary>Mesh edges, only while the component is selected.</summary>
        public void DrawWires(IGH_PreviewArgs args, bool selected)
        {
            if (!selected) return;
            foreach (var m in Meshes) if (m != null) args.Display.DrawMeshWires(m, args.WireColour_Selected);
        }

        public void Bake(RhinoDoc doc, ObjectAttributes att, List<Guid> ids) => TilePreview.Bake(doc, att, ids, Meshes, Materials);
    }
}
