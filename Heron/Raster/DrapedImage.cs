// Draping an image on terrain meshes: the Image and Image Frame inputs of Import Topo and Mapbox Topo (Cesium Topography
// has its own, which this follows).  Texture coordinates come from the Image Frame, or from the frame a raster component
// (Slippy Raster, Cesium Raster, Google Raster) makes for the same boundary, so the image from one of those lines up.
// The textured meshes are kept here for the component's preview and bake.

using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Heron.Utilities.Google3DTiles;
using Rhino.Geometry;
using System;
using System.Collections.Generic;

namespace Heron
{
    internal sealed class DrapedImage
    {
        private readonly List<Mesh> _meshes = new List<Mesh>();
        private readonly List<GH_Material> _mats = new List<GH_Material>();
        private readonly Dictionary<string, GH_Material> _materials = new Dictionary<string, GH_Material>(StringComparer.OrdinalIgnoreCase);

        /// <summary>True if any mesh has an image to show: the component then draws and bakes them itself.</summary>
        public bool Any => _meshes.Count > 0;

        /// <summary>Forget the meshes of the last solution (call in BeforeSolveInstance).</summary>
        public void Clear() { _meshes.Clear(); _mats.Clear(); }

        /// <summary>
        /// The frame for one boundary: the Image Frame given, or the one a raster component makes for the boundary.
        /// Null (with a reason) if neither can be had.
        /// </summary>
        public static Polyline Frame(Curve frameInput, Curve boundary, out string error)
        {
            error = null;
            if (frameInput != null)
            {
                var f = ImageFrame.FromCurve(frameInput);
                if (f == null) error = "Image Frame must be a rectangle (four corners).";
                return f;
            }
            if (boundary == null) { error = "An Image Frame is needed when there is no boundary."; return null; }
            GeoUtils.SetSpatialReferences();
            var aoi = GeoUtils.GetAoiBoundingPolyline(boundary);
            if (aoi == null) { error = "Invalid boundary."; return null; }
            return ImageFrame.ForBoundary(aoi, out _);
        }

        /// <summary>
        /// Gives the mesh texture coordinates from the frame (or keeps the ones it has, if frame is null), and keeps it
        /// with the image for the preview and bake.  Returns a warning if the image file isn't found (the mesh still gets
        /// its texture coordinates).
        /// </summary>
        public string Add(Mesh mesh, Polyline frame, string image)
        {
            if (mesh == null) return null;
            if (frame != null) ImageFrame.MapTexture(mesh, frame);
            else if (mesh.TextureCoordinates.Count != mesh.Vertices.Count) return null;
            if (string.IsNullOrWhiteSpace(image)) return null;
            if (!System.IO.File.Exists(image)) return "Image " + image + " not found.";
            if (!_materials.TryGetValue(image, out GH_Material mat))
            {
                var dm = new Rhino.Display.DisplayMaterial(System.Drawing.Color.White);
                dm.SetBitmapTexture(image, true);
                mat = new GH_Material(dm);
                TilePreview.RegisterTexture(mat, image);
                _materials[image] = mat;
            }
            // Rhino shades a mesh by its normals, the direction each part faces. Without them the image is drawn almost black
            if (mesh.Normals.Count != mesh.Vertices.Count) mesh.Normals.ComputeNormals();
            _meshes.Add(mesh); _mats.Add(mat);
            return null;
        }

        public void Draw(IGH_PreviewArgs args) => TilePreview.Draw(args, _meshes, _mats);

        public void Bake(Rhino.RhinoDoc doc, Rhino.DocObjects.ObjectAttributes att, List<Guid> ids) =>
            TilePreview.Bake(doc, att ?? doc.CreateDefaultAttributes(), ids, _meshes, _mats);
    }
}
