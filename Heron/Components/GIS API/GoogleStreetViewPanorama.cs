using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Grasshopper.Kernel;
using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace Heron
{
    /// <summary>Downloads the Google Street View panorama nearest a point, as one image and a textured sphere.</summary>
    ///How it works (the web requests are in StreetView/StreetViewApi.cs):
    ///  1. The point is turned into a latitude and longitude with the EarthAnchorPoint and Set SRS.
    ///  2. Google finds the nearest panorama within the radius, and describes it: where the camera was, which way it faced, the date and
    ///     the copyright, which Google requires to be shown with the image.
    ///  3. The panorama's tiles at the chosen zoom are downloaded in the background and pasted into one image, with north in the middle.
    ///  4. A sphere around the camera shows the image from inside, so a camera placed at its center sees the street as Google's did.
    public class GoogleStreetViewPanorama : HeronComponent, IUsesHeronSrs
    {
        public GoogleStreetViewPanorama()
          : base("Google Street View Panorama", "StreetViewPano",
              "Download the Google Street View panorama nearest a point as one 360 degree image, with a textured sphere around the camera " +
              "to view it from inside.  Uses the Map Tiles API with a Google Maps Platform API key.  Each tile is a billed request: zoom 0 is " +
              "1 tile, and zoom 5, the full size, is up to 512.", "GIS API")
        {
            runs = new LasToolsRuns(this);
        }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddPointParameter("Location", "location", "Point in the model to find the nearest panorama to.  Needs the EarthAnchorPoint to be set.", GH_ParamAccess.item);
            pManager.AddNumberParameter("Search Radius", "radius", "How far from the location to look for a panorama, in meters.", GH_ParamAccess.item, 50);
            pManager.AddIntegerParameter("Zoom", "zoom", "Image size, from 0 to 5.  Zoom 0 is the whole panorama in one tile, about 512 pixels wide.  " +
                "Each level doubles the width, to 13,312 or 16,384 pixels at zoom 5 for Google's own panoramas.  Higher zooms download many more tiles: " +
                "zoom 3 is about 30 and zoom 5 up to 512.  Panoramas that people add may be smaller and stop at a lower zoom.", GH_ParamAccess.item, 3);
            pManager.AddNumberParameter("Sphere Radius", "sphereRadius", "Radius of the sphere the panorama is shown on, in model units.", GH_ParamAccess.item, 10);
            pManager.AddNumberParameter("Transparency", "transparency", "How see-through the sphere is, from 0 (solid) to 1 (invisible).  " +
                "Used for the preview and for the baked material, so the model shows through from inside the sphere.", GH_ParamAccess.item, 0);
            pManager.AddTextParameter("Panorama ID", "panoId", "Optional ID of a panorama to use instead of the one nearest the location, such as one of the Neighbors.", GH_ParamAccess.item);
            pManager.AddTextParameter("API Key", "key", "Google Maps Platform API key with the Map Tiles API enabled.  " +
                "Or set an Environment Variable 'HERONGOOGLEAPIKEY' with your key as the string.", GH_ParamAccess.item, "");
            pManager.AddBooleanParameter("Run", "run", "Download the panorama.", GH_ParamAccess.item, false);
            pManager[5].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Info", "info", "The panorama's ID, date and size, and how many tiles were downloaded.", GH_ParamAccess.list);
            pManager.AddTextParameter("Image", "image", "The panorama image, with north in the middle and east to its right.  It is kept in a temporary folder " +
                "only as long as Google allows, usually a day or so.", GH_ParamAccess.item);
            pManager.AddPointParameter("Camera", "camera", "Where the camera was, in the model, at the height of the Location.", GH_ParamAccess.item);
            pManager.AddNumberParameter("Heading", "heading", "The direction the Street View car faced, in degrees clockwise from north.", GH_ParamAccess.item);
            pManager.AddTextParameter("Neighbors", "neighbors", "The IDs of the panoramas next to this one.  Use one as the Panorama ID to step along the street.", GH_ParamAccess.list);
            pManager.AddMeshParameter("Sphere", "sphere", "A sphere around the camera with the panorama on its inside.  It is previewed and baked with its texture.", GH_ParamAccess.item);
            pManager.AddTextParameter("Attribution", "attribution", "Google's copyright for this panorama, and its link to report a problem.  " +
                "Google requires both to be shown with the image.", GH_ParamAccess.list);
            ///The component draws the sphere with its texture itself, so Grasshopper's own plain preview of it is turned off
            pManager.HideParameter(5);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            ///Steps: 1. the inputs, 2. the location in latitude and longitude, 3. start the download or pick up its result, 4. the outputs
            Point3d location = Point3d.Unset;
            if (!DA.GetData(0, ref location)) return;
            double radius = 50, sphereRadius = 10;
            transparency = 0;
            int zoom = 3;
            string panoId = "", key = "";
            bool run = false;
            DA.GetData(1, ref radius);
            DA.GetData(2, ref zoom);
            DA.GetData(3, ref sphereRadius);
            DA.GetData(4, ref transparency);
            DA.GetData(5, ref panoId);
            DA.GetData(6, ref key);
            DA.GetData(7, ref run);
            if (transparency < 0 || transparency > 1)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Transparency goes from 0 to 1.");
                transparency = Math.Max(0, Math.Min(1, transparency));
            }
            if (zoom < 0 || zoom > StreetViewApi.MaxZoom)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Zoom goes from 0 to 5, so " + zoom + " was changed to " + Math.Max(0, Math.Min(5, zoom)) + ".");
                zoom = Math.Max(0, Math.Min(5, zoom));
            }
            if (string.IsNullOrWhiteSpace(key)) key = System.Environment.GetEnvironmentVariable("HERONGOOGLEAPIKEY") ?? "";
            if (string.IsNullOrWhiteSpace(key))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "An API key is required.  Give one, or set the HERONGOOGLEAPIKEY environment variable.");
                return;
            }

            ///Step 2
            var doc = RhinoDoc.ActiveDoc;
            if (doc == null || !doc.EarthAnchorPoint.EarthLocationIsSet())
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Rhino's EarthAnchorPoint is not set.  Set it with Set EarthAnchorPoint first.");
                return;
            }
            if (!GdalConfiguration.Configure(this)) return;
            using var placement = new HeronPlacement();
            ///Gives longitude as X and latitude as Y
            var wgs = placement.ToWgs(location);

            ///Step 3.  The key changes when anything that changes the result changes, which starts a new download.
            ///The API key is in it so another key starts again, but only as a hash, so the key itself is not kept around.
            string runKey = string.Join("|", panoId?.Trim() ?? "", Math.Round(wgs.Y, 7).ToString(CultureInfo.InvariantCulture),
                Math.Round(wgs.X, 7).ToString(CultureInfo.InvariantCulture), radius.ToString(CultureInfo.InvariantCulture), zoom, key.GetHashCode());
            string id = panoId?.Trim() ?? "";
            var result = runs.Get(runKey, run ? async cancel =>
            {
                StreetViewPano pano = string.IsNullOrEmpty(id)
                    ? await StreetViewApi.FindAsync(key, wgs.Y, wgs.X, radius, cancel)
                    : await StreetViewApi.FromIdAsync(key, id, cancel);
                if (pano == null) throw new InvalidOperationException("There is no Street View panorama within " + radius + " meters of the location.");
                var image = await StreetViewApi.DownloadAsync(key, pano, zoom, cancel);
                return new LasToolsResult { Payload = image };
            } : null, out string failure);

            if (failure != null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, failure); return; }
            if (result == null) return; // not run yet, or still downloading

            ///Step 4
            var download = (StreetViewImage)result.Payload;
            var p = download.Pano;
            var camera = placement.ToModel(new Point3d(p.Lng, p.Lat, 0));
            camera.Z = location.Z;
            sphere = PanoramaSphere(camera, North(placement, p.Lat, p.Lng), sphereRadius);
            texture = download.ImagePath;
            displayMaterial?.Dispose();
            displayMaterial = new DisplayMaterial(System.Drawing.Color.White, transparency);
            displayMaterial.SetBitmapTexture(texture, true);
            ///The sphere is seen from inside, which is its back from Rhino's point of view, so both sides get the same transparency
            displayMaterial.BackTransparency = transparency;

            var info = new List<string>
            {
                "Panorama ID: " + p.PanoId,
                "Date: " + (string.IsNullOrEmpty(p.Date) ? "not given" : p.Date) + (string.IsNullOrEmpty(p.ImageryType) ? "" : ", " + p.ImageryType),
                "Camera: latitude " + p.Lat.ToString("F6", CultureInfo.InvariantCulture) + ", longitude " + p.Lng.ToString("F6", CultureInfo.InvariantCulture) +
                    ", " + location.DistanceTo(new Point3d(camera.X, camera.Y, location.Z)).ToString("F1", CultureInfo.InvariantCulture) + " model units from the location",
                "Image: zoom " + download.Zoom + ", " + download.Width + " x " + download.Height + " pixels, from " + download.Tiles + " tiles" +
                    (download.MissingTiles > 0 ? " (" + download.MissingTiles + " missing, shown gray)" : ""),
                "Full size: " + p.ImageWidth + " x " + p.ImageHeight + " pixels"
            };
            if (Math.Abs(p.Tilt - 90) > 1 || Math.Abs(p.Roll) > 1 && Math.Abs(p.Roll - 360) > 1)
                info.Add("The camera leaned (tilt " + p.Tilt.ToString("F1", CultureInfo.InvariantCulture) + ", roll " + p.Roll.ToString("F1", CultureInfo.InvariantCulture) +
                    "), which the sphere does not correct for.");
            if (download.Zoom < zoom)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "This panorama's largest size is zoom " + download.Zoom + ", so that was used.");
            if (download.MissingTiles > 0)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, download.MissingTiles + " of " + download.Tiles + " tiles could not be downloaded and are gray.");

            ///Google requires the copyright to be shown with every panorama, so it is shown on the component too
            var attribution = new List<string> { p.Copyright, "Report a problem with this image: " + p.ReportProblemLink };
            if (!string.IsNullOrEmpty(p.Copyright)) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, p.Copyright + " (Google Street View)");

            DA.SetDataList(0, info);
            DA.SetData(1, download.ImagePath);
            DA.SetData(2, camera);
            DA.SetData(3, p.Heading);
            DA.SetDataList(4, p.Links.Select(l => l.PanoId));
            DA.SetData(5, sphere);
            DA.SetDataList(6, attribution);
        }

        /// <summary>The direction of true north in the model at a latitude and longitude.  With a map grid such as UTM that isn't quite the Y direction.</summary>
        private static Vector3d North(HeronPlacement placement, double lat, double lng)
        {
            var here = placement.ToModel(new Point3d(lng, lat, 0));
            var north = placement.ToModel(new Point3d(lng, lat + 0.0001, 0));
            var v = north - here;
            v.Z = 0;
            return v.Unitize() ? v : Vector3d.YAxis;
        }

        /// <summary>
        /// A sphere whose inside shows the panorama.  The image has north in its middle and goes around clockwise from left to right,
        /// with the sky at the top, so each point of the sphere takes the color of the image in its compass direction and height.
        /// </summary>
        private static Mesh PanoramaSphere(Point3d center, Vector3d north, double radius)
        {
            const int around = 96, up = 48;
            var east = Vector3d.CrossProduct(north, Vector3d.ZAxis);
            var mesh = new Mesh();
            ///One row of points for each height, from straight down to straight up, and one column for each direction.  The first and
            ///last columns are both due south, so the image's left and right edges each get their own points.
            for (int j = 0; j <= up; j++)
            {
                double elevation = -Math.PI / 2 + Math.PI * j / up;
                for (int i = 0; i <= around; i++)
                {
                    ///u goes from 0 at the left of the image (south, facing west) to 1 at the right; north is u = 0.5
                    double u = (double)i / around;
                    double compass = (u - 0.5) * 2 * Math.PI;
                    var direction = Math.Cos(elevation) * (Math.Sin(compass) * east + Math.Cos(compass) * north) + Math.Sin(elevation) * Vector3d.ZAxis;
                    mesh.Vertices.Add(center + direction * radius);
                    ///v is 0 at the bottom of the image and 1 at the top
                    mesh.TextureCoordinates.Add(u, (double)j / up);
                }
            }
            int row = around + 1;
            for (int j = 0; j < up; j++)
                for (int i = 0; i < around; i++)
                {
                    int a = j * row + i;
                    ///Wound so the faces point inward, toward the camera.  The rows at the very bottom and top meet at one point,
                    ///so their faces are triangles: a four-sided face with two corners in the same place would make the mesh invalid.
                    if (j == 0) mesh.Faces.AddFace(a, a + row + 1, a + row);
                    else if (j == up - 1) mesh.Faces.AddFace(a, a + 1, a + row);
                    else mesh.Faces.AddFace(a, a + 1, a + row + 1, a + row);
                }
            mesh.Normals.ComputeNormals();
            mesh.Compact();
            return mesh;
        }

        ///The sphere and its texture, kept for drawing and baking
        private Mesh sphere;
        private string texture;
        private DisplayMaterial displayMaterial;
        private double transparency;

        private readonly LasToolsRuns runs;

        protected override void BeforeSolveInstance()
        {
            base.BeforeSolveInstance();
            sphere = null;
            texture = null;
            runs.BeforeSolution();
        }

        protected override void AfterSolveInstance()
        {
            runs.AfterSolution();
            base.AfterSolveInstance();
        }

        public override BoundingBox ClippingBox => sphere == null ? base.ClippingBox : BoundingBox.Union(base.ClippingBox, sphere.GetBoundingBox(false));

        public override void DrawViewportMeshes(IGH_PreviewArgs args)
        {
            base.DrawViewportMeshes(args);
            if (sphere != null && !Hidden) args.Display.DrawMeshShaded(sphere, displayMaterial ?? args.ShadeMaterial);
        }

        public override bool IsBakeCapable => sphere != null;

        public override void BakeGeometry(RhinoDoc doc, List<Guid> obj_ids) => BakeGeometry(doc, null, obj_ids);

        /// <summary>Bakes the sphere with a material that has the panorama as its texture.  The image is embedded in the .3dm when saved.</summary>
        public override void BakeGeometry(RhinoDoc doc, ObjectAttributes att, List<Guid> obj_ids)
        {
            if (sphere == null || doc == null) return;
            var attributes = att?.Duplicate() ?? doc.CreateDefaultAttributes();
            if (!string.IsNullOrEmpty(texture) && System.IO.File.Exists(texture))
            {
                var material = new Material { Name = "StreetView-" + System.IO.Path.GetFileNameWithoutExtension(texture), DiffuseColor = System.Drawing.Color.White, Transparency = transparency };
                material.SetBitmapTexture(texture);
                var renderMaterial = Rhino.Render.RenderMaterial.CreateBasicMaterial(material, doc);
                if (renderMaterial != null)
                {
                    renderMaterial.Name = material.Name;
                    doc.RenderMaterials.Add(renderMaterial);
                    attributes.RenderMaterial = renderMaterial;
                    attributes.MaterialSource = ObjectMaterialSource.MaterialFromObject;
                }
            }
            var id = doc.Objects.AddMesh(sphere, attributes);
            if (id != Guid.Empty) obj_ids.Add(id);
        }

        public override GH_Exposure Exposure => GH_Exposure.secondary;

        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_google_street_view_panorama;

        public override Guid ComponentGuid => new Guid("63FAF8E6-A728-4914-A30C-4144C8AF73CF");
    }
}
