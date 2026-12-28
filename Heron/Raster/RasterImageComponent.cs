// Shared base for the components that save one image per boundary and show it as a textured rectangle: Cesium, Google, Slippy and
// Mapbox Raster (through TileRasterComponent.cs) and Get WMS Raster.
// It keeps the background jobs (see BackgroundJobs.cs), and draws and bakes the images.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Heron.Utilities.Google3DTiles;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace Heron
{
    public abstract class RasterImageComponent : HeronComponent, IUsesHeronSrs
    {
        protected RasterImageComponent(string name, string nickname, string description, string tab)
          : base(name, nickname, description, tab)
        {
            Jobs = new BackgroundJobs<RasterResult>(this);
        }

        protected override System.Drawing.Bitmap Icon => Properties.Resources.raster;

        // ---- Background jobs, one per boundary ----
        protected readonly BackgroundJobs<RasterResult> Jobs;
        protected bool AnyError;

        // What the viewport shows and bakes: the textured rectangles.
        private readonly List<Mesh> _previewMeshes = new List<Mesh>();
        private readonly List<GH_Material> _previewMats = new List<GH_Material>();

        protected override void BeforeSolveInstance()
        {
            _previewMeshes.Clear(); _previewMats.Clear();
            AnyError = false;
            Jobs.BeginSolve();
            base.BeforeSolveInstance();
        }

        protected override void AfterSolveInstance()
        {
            Jobs.EndSolve();
            // Under the component: the service's name once everything is done, progress while not.
            if (Jobs.Count == 0) Message = "";
            else if (!Jobs.AllDone) Message = Jobs.ProgressMessage();
            else Message = AnyError ? "Error" : string.Join(", ", Jobs.Results.Select(r => r.Name).Where(n => !string.IsNullOrEmpty(n)).Distinct());
            base.AfterSolveInstance();
        }

        /// <summary>Makes the boundary's mesh with the image on it, and adds it to what the viewport shows and bakes.</summary>
        protected Mesh AddPreview(Curve boundary, Polyline frame, string picture)
        {
            var mesh = BoundaryMesh(boundary, frame);
            var dm = new Rhino.Display.DisplayMaterial(System.Drawing.Color.White);
            dm.SetBitmapTexture(picture, true);
            var mat = new GH_Material(dm);
            TilePreview.RegisterTexture(mat, picture);
            if (Path.GetExtension(picture) == ".png") TilePreview.RegisterSeeThrough(picture); // the tile rasters make JPEGs, which have no see-through parts
            _previewMeshes.Add(mesh); _previewMats.Add(mat);
            return mesh;
        }

        /// <summary>
        /// With a prefix, the image keeps the same name (prefix_0.jpg) when the inputs change. Rhino keeps pictures it has
        /// shown by file name and would go on showing the old one, so the viewport (and bake) use a copy with a name of
        /// its own, in the "preview" subfolder. Older copies of the same image are deleted when they can be.
        /// </summary>
        protected static string PreviewCopy(string imagePath, string hash)
        {
            string dir = Path.Combine(Path.GetDirectoryName(imagePath), "preview");
            Directory.CreateDirectory(dir);
            string stem = Path.GetFileNameWithoutExtension(imagePath);
            string type = Path.GetExtension(imagePath); // .jpg or .png
            string copy = Path.Combine(dir, stem + "_" + hash + type);
            foreach (var old in Directory.GetFiles(dir, stem + "_*" + type))
                if (!string.Equals(old, copy, StringComparison.OrdinalIgnoreCase)) { try { File.Delete(old); } catch { } }
            File.Copy(imagePath, copy, true);
            return copy;
        }

        /// <summary>
        /// A mesh of the boundary itself (like Slippy Raster), so a turned or odd-shaped boundary isn't covered by the whole
        /// image rectangle. Each vertex gets texture coordinates from where it sits in the frame (see ImageFrame.MapTexture).
        /// Falls back to the frame's
        /// rectangle if the boundary can't be meshed (not closed or not planar).
        /// </summary>
        private static Mesh BoundaryMesh(Curve boundary, Polyline f)
        {
            var mesh = boundary.IsClosed ? Mesh.CreateFromPlanarBoundary(boundary, MeshingParameters.FastRenderMesh, 0.01) : null;
            if (mesh == null || mesh.Vertices.Count == 0 || !ImageFrame.MapTexture(mesh, f)) return FrameMesh(f);
            mesh.Normals.ComputeNormals();
            return mesh;
        }

        /// <summary>A flat two-triangle mesh over the frame, with the image's corners at its corners.</summary>
        private static Mesh FrameMesh(Polyline f)
        {
            var m = new Mesh();
            m.Vertices.Add(f[0]); m.Vertices.Add(f[1]); m.Vertices.Add(f[2]); m.Vertices.Add(f[3]);
            m.TextureCoordinates.Add(0, 0); m.TextureCoordinates.Add(1, 0); m.TextureCoordinates.Add(1, 1); m.TextureCoordinates.Add(0, 1);
            m.Faces.AddFace(0, 1, 2, 3);
            m.Normals.ComputeNormals();
            return m;
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            Jobs.CancelAll();
            base.RemovedFromDocument(document);
        }

        // ---- Textured preview and bake (replaces Grasshopper's plain preview of the Mesh output) ----

        public override BoundingBox ClippingBox
        {
            get
            {
                var box = base.ClippingBox;
                foreach (var m in _previewMeshes) box.Union(m.GetBoundingBox(false));
                return box;
            }
        }

        public override void DrawViewportMeshes(IGH_PreviewArgs args)
        {
            if (Hidden || Locked) return;
            TilePreview.Draw(args, _previewMeshes, _previewMats);
        }

        public override bool IsBakeCapable => _previewMeshes.Count > 0;

        public override void BakeGeometry(RhinoDoc doc, List<Guid> obj_ids) => BakeGeometry(doc, null, obj_ids);

        public override void BakeGeometry(RhinoDoc doc, ObjectAttributes att, List<Guid> obj_ids)
        {
            if (doc == null || obj_ids == null) return;
            TilePreview.Bake(doc, att ?? doc.CreateDefaultAttributes(), obj_ids, _previewMeshes, _previewMats);
        }

        protected static string F(double d) => d.ToString("0.#######", CultureInfo.InvariantCulture);

        /// <summary>A file name without characters Windows or macOS refuse.</summary>
        protected static string Safe(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == ' ' ? '_' : c));

        protected static string ShortHash(string s)
        {
            using (var md5 = MD5.Create())
                return string.Concat(md5.ComputeHash(Encoding.UTF8.GetBytes(s)).Take(6).Select(b => b.ToString("x2")));
        }
    }
}
