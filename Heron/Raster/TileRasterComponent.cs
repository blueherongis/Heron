// Shared base for Cesium Raster, Google Raster and Slippy Raster: web map tiles for each boundary, saved as one image per boundary
// and placed in the model as a textured rectangle.
// The work (tiles, downloads, joining and warping the image) is in Raster/TileRaster.cs; where the tiles come from is
// decided by each component (MakeSource). This file reads the inputs and runs one background job per boundary; showing and
// baking the results is in RasterImageComponent.cs.
//
// Inputs: 0 Boundary, 1 Zoom Level, 2 the service's own input (Asset ID, Map Type or Service), 3 Folder, 4 Prefix,
// 5 key or token (not for Slippy Raster, whose services need none), then Run.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Grasshopper.Kernel;
using Heron.Utilities.Google3DTiles;
using Rhino;
using Rhino.Geometry;

namespace Heron
{
    public abstract class TileRasterComponent : RasterImageComponent
    {
        protected TileRasterComponent(string name, string nickname, string description)
          : base(name, nickname, description, "GIS API") { }

        /// <summary>Subfolder of the Heron cache for this service (see HeronCache.cs).</summary>
        protected abstract string CacheService { get; }

        /// <summary>Adds the service's own input (position 2).</summary>
        protected abstract void RegisterServiceInput(GH_InputParamManager p);

        /// <summary>False for a service without a key or token: then there is no key input, and Run comes right after Prefix.</summary>
        protected virtual bool UsesCredential => true;

        /// <summary>Adds the key or token input (position 5). Not called when UsesCredential is false.</summary>
        protected virtual void RegisterCredentialInput(GH_InputParamManager p) { }

        /// <summary>The key or token: the input, or an environment variable. Null (with an error) if there is none.</summary>
        protected virtual string Credential(string input, out string error) { error = null; return ""; }

        /// <summary>
        /// Reads the service's own input and returns the work that finds the tiles (run in the background), and a short
        /// text for the job key and file names. Null (with an error) if the input is wrong.
        /// </summary>
        protected abstract Func<RasterRequest, (TileSource Source, List<string> Info)> MakeSource(IGH_DataAccess DA, string credential,
                                                                                                    out string keyPart, out string error);

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddCurveParameter("Boundary", "boundary", "Boundary (planar) in model coordinates.  Only its bounding rectangle is used.  " +
                "Several boundaries give one image each.", GH_ParamAccess.item);
            p.AddIntegerParameter("Zoom Level", "zoom", "Tile zoom level.  Higher is more detail and more tiles: about 0.6 m per pixel at 18 " +
                "and 0.3 m at 19 (in mid latitudes).  Where a level isn't available, the deepest one that is is used.", GH_ParamAccess.item);
            RegisterServiceInput(p);
            p.AddTextParameter("Folder", "folder", "Parent folder for the images and downloaded tiles.  They go in its " + CacheService +
                " subfolder.  Default: HeronCache in the system temp folder.", GH_ParamAccess.item, HeronCache.Root);
            p.AddTextParameter("Prefix", "prefix", "Prefix for the image file names, followed by the boundary's number.  " +
                "Leave empty for names made from the service, zoom and boundary.", GH_ParamAccess.item, "");
            if (UsesCredential) RegisterCredentialInput(p);
            p.AddBooleanParameter("Run", "run", "Download the imagery.", GH_ParamAccess.item, false);
            p[4].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("Info", "info", "Status messages.", GH_ParamAccess.list);
            p.AddTextParameter("Image", "image", "The image file (JPEG).", GH_ParamAccess.item);
            p.AddCurveParameter("Image Frame", "imageFrame", "Rectangle the image covers in the model, for mapping it onto geometry.", GH_ParamAccess.item);
            p.AddMeshParameter("Mesh", "mesh", "A flat mesh of the boundary, with texture coordinates placing the image on it.", GH_ParamAccess.item);
            p.AddTextParameter("Attribution", "attribution", "Credits for the imagery, to show with it.", GH_ParamAccess.item);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            Curve boundary = null;
            int zoom = -1;
            string folder = "", prefix = "", credentialInput = "";
            bool run = false;
            DA.GetData(0, ref boundary);
            if (!DA.GetData(1, ref zoom)) { AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Set a Zoom Level."); return; }
            DA.GetData(3, ref folder);
            DA.GetData(4, ref prefix);
            if (UsesCredential) DA.GetData(5, ref credentialInput);
            DA.GetData(UsesCredential ? 6 : 5, ref run);
            if (!run) return;

            string credential = Credential(credentialInput, out string credError);
            if (credential == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, credError); return; }
            if (boundary == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Boundary is required."); return; }
            var makeSource = MakeSource(DA, credential, out string keyPart, out string sourceError);
            if (makeSource == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, sourceError); return; }
            var doc = RhinoDoc.ActiveDoc;
            if (doc?.EarthAnchorPoint == null || !doc.EarthAnchorPoint.EarthLocationIsSet())
            { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "EarthAnchorPoint not set."); return; }
            folder = HeronCache.Folder(folder, CacheService, out string folderWarning);
            if (folderWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, folderWarning);

            // The boundary as longitude/latitude (to pick tiles) and in the Heron SRS (to cut the image).
            GeoUtils.SetSpatialReferences();
            var aoi = GeoUtils.GetAoiBoundingPolyline(boundary);
            if (aoi == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Invalid boundary."); return; }
            var wgs = GeoUtils.AoiToWgs(aoi);
            // The frame: the boundary's rectangle in the Heron SRS (to cut the image), back in model coordinates.
            var frame = ImageFrame.ForBoundary(aoi, out double[] extent);

            // Everything that changes the image: inputs, and where the model sits on the Earth.
            var eap = doc.EarthAnchorPoint;
            string key = string.Join("|", keyPart, zoom, folder, prefix, DA.Iteration, credential.GetHashCode(),
                F(wgs.minLon), F(wgs.minLat), F(wgs.maxLon), F(wgs.maxLat),
                F(eap.EarthBasepointLatitude), F(eap.EarthBasepointLongitude), doc.ModelUnitSystem, HeronSRS.Instance.SRS);

            var req = new RasterRequest
            {
                Zoom = zoom, Folder = folder,
                West = wgs.minLon, South = wgs.minLat, East = wgs.maxLon, North = wgs.maxLat,
                TargetExtent = extent, TargetSrs = HeronSRS.Instance.SRS,
                // The frame's proportions in the model (it can be a bit larger than the boundary where the SRS grid is turned from north).
                HeightOverWidth = frame.BoundingBox.Diagonal.Y / Math.Max(1e-9, frame.BoundingBox.Diagonal.X),
                // With a prefix: prefix_0.jpg, prefix_1.jpg... like Slippy Raster. Without: a name made from the inputs, so a
                // new boundary never reuses an older picture's name.
                OutputName = string.IsNullOrWhiteSpace(prefix)
                    ? Safe(keyPart) + "_z" + zoom + "_" + ShortHash(key) + ".jpg"
                    : Safe(prefix.Trim()) + "_" + DA.Iteration + ".jpg"
            };

            bool done = Jobs.Get(key,
                (ct, progress) =>
                {
                    var (src, info) = makeSource(req);
                    var res = TileRaster.Run(src, req, progress, ct);
                    res.Info.InsertRange(0, info);
                    res.PreviewPath = res.ImagePath;
                    if (!string.IsNullOrWhiteSpace(prefix)) res.PreviewPath = PreviewCopy(res.ImagePath, ShortHash(key));
                    return res;
                },
                ex => { var r = new RasterResult { Error = ex.Message, Name = "Error" }; r.Info.Add("Error: " + ex.Message); return r; },
                out RasterResult result, out string progressText);

            if (!done)
            {
                DA.SetDataList(0, new[] { "Loading in the background: " + progressText });
                return;
            }

            DA.SetDataList(0, result.Info);
            DA.SetData(4, result.Attribution);
            if (result.Error != null) { AnyError = true; AddRuntimeMessage(GH_RuntimeMessageLevel.Error, result.Error); return; }
            foreach (string warning in result.Warnings) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, warning);
            if (!File.Exists(result.ImagePath)) return;

            var mesh = AddPreview(boundary, frame, result.PreviewPath);
            DA.SetData(1, result.ImagePath);
            DA.SetData(2, frame.ToNurbsCurve());
            DA.SetData(3, mesh);
        }
    }
}