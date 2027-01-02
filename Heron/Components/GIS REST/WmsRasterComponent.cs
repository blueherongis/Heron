// Get WMS Raster: downloads a layer of a WMS (Web Map Service) as one image for each boundary. The Layer Source comes from Get OGC
// Service Layers. This file reads the inputs; the download is in Raster/WmsRaster.cs, and showing and baking the image is
// shared with the tile rasters, in Raster/RasterImageComponent.cs.

using System;
using System.IO;
using Grasshopper.Kernel;
using Heron.Utilities.Google3DTiles;
using Rhino;
using Rhino.Geometry;

namespace Heron
{
    public class WmsRasterComponent : RasterImageComponent
    {
        private const string CacheService = "WMSRaster";
        private const int LargestResolution = 8192;

        public WmsRasterComponent()
          : base("Get WMS Raster", "WMSRaster",
                 "Download a layer of a WMS (Web Map Service) for each boundary, as one image in the Heron SRS cut to the boundary.  Find layers " +
                 "with Get OGC Service Layers.  Outputs the image file, its frame and a textured mesh.  Downloads run in the background.",
                 "GIS REST")
        { }

        // The icon on the Heron tab and on the canvas
        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_get_wms_raster;

        public override Guid ComponentGuid => new Guid("3923fd9e-80c0-41cb-b670-82614d41cbbf");

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddCurveParameter("Boundary", "boundary", "Boundary (planar) in model coordinates.  Only its bounding rectangle is used.  " +
                "Several boundaries give one image each.", GH_ParamAccess.item);
            p.AddTextParameter("Layer Source", "layerSource", "The layer to download: a WMS: text from the Layer Sources output, or the Layer List, " +
                "of Get OGC Service Layers.", GH_ParamAccess.item);
            p.AddIntegerParameter("Resolution", "resolution", "Size of the image's longest side in pixels.  Many services draw different things at " +
                "different scales, so this can also change what is shown.", GH_ParamAccess.item, 1024);
            p.AddTextParameter("Style", "style", "Name of the layer's style, if it has several (see Layer Details).  Empty for the default.", GH_ParamAccess.item, "");
            p.AddTextParameter("Time", "time", "Time of the data, for a layer that has several (see Layer Details), such as 2024-06-01.  Empty for the default.", GH_ParamAccess.item, "");
            p.AddTextParameter("Folder", "folder", "Parent folder for the images.  They go in its " + CacheService +
                " subfolder.  Default: HeronCache in the system temp folder.", GH_ParamAccess.item, HeronCache.Root);
            p.AddTextParameter("Prefix", "prefix", "Prefix for the image file names, followed by the boundary's number.  " +
                "Leave empty for names made from the inputs.", GH_ParamAccess.item, "");
            p.AddBooleanParameter("Run", "run", "Download the image.", GH_ParamAccess.item, false);
            p[3].Optional = p[4].Optional = p[6].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("Info", "info", "Status messages.", GH_ParamAccess.list);
            p.AddTextParameter("Image", "image", "The image file (PNG).  Parts the service leaves empty are transparent.", GH_ParamAccess.item);
            p.AddCurveParameter("Image Frame", "imageFrame", "Rectangle the image covers in the model, for mapping it onto geometry.", GH_ParamAccess.item);
            p.AddMeshParameter("Mesh", "mesh", "A flat mesh of the boundary, with texture coordinates placing the image on it.", GH_ParamAccess.item);
            p.AddTextParameter("Query", "query", "What was asked of the service, as the XML description GDAL opens.", GH_ParamAccess.item);
            p.AddTextParameter("Attribution", "attribution", "Credits for the image, to show with it.  Empty if the service doesn't give any.", GH_ParamAccess.item);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            Curve boundary = null;
            string source = "", style = "", time = "", folder = "", prefix = "";
            int resolution = 1024;
            bool run = false;
            DA.GetData(0, ref boundary);
            DA.GetData(1, ref source);
            DA.GetData(2, ref resolution);
            DA.GetData(3, ref style);
            DA.GetData(4, ref time);
            DA.GetData(5, ref folder);
            DA.GetData(6, ref prefix);
            DA.GetData(7, ref run);
            if (!run) return;

            void Fail(string message) => AddRuntimeMessage(GH_RuntimeMessageLevel.Error, message);

            if (boundary == null) { Fail("Boundary is required."); return; }
            source = (source ?? "").Trim();
            if (source == "") { Fail("Layer Source is required.  Get one from Get OGC Service Layers."); return; }
            if (source.StartsWith("WFS:", StringComparison.OrdinalIgnoreCase))
            { Fail("This is a layer of a WFS, which gives vector data, not images.  Use Get WFS Vector for it."); return; }
            if (!source.StartsWith("WMS:", StringComparison.OrdinalIgnoreCase))
            { Fail("The Layer Source should start with WMS:.  Get one from the Layer Sources output of Get OGC Service Layers."); return; }
            if (resolution < 16 || resolution > LargestResolution) { Fail("Resolution should be from 16 to " + LargestResolution + " pixels."); return; }

            if (!GdalConfiguration.Configure(this)) return;
            var doc = RhinoDoc.ActiveDoc;
            if (doc?.EarthAnchorPoint == null || !doc.EarthAnchorPoint.EarthLocationIsSet()) { Fail("EarthAnchorPoint not set."); return; }
            folder = HeronCache.Folder(folder, CacheService, out string folderWarning);
            if (folderWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, folderWarning);

            // The frame: the boundary's rectangle in the Heron SRS (to cut the image), back in model coordinates.
            GeoUtils.SetSpatialReferences();
            var aoi = GeoUtils.GetAoiBoundingPolyline(boundary);
            if (aoi == null) { Fail("Invalid boundary."); return; }
            var frame = ImageFrame.ForBoundary(aoi, out double[] extent);
            var size = frame.BoundingBox.Diagonal;
            if (!(size.X > 0) || !(size.Y > 0)) { Fail("The boundary has no area."); return; }
            double shape = ImageFrame.HeightOverWidth(frame);

            // Everything that changes the image. A new key starts a new download and cancels the old one.
            string key = string.Join("|", source, resolution, style, time, folder, prefix, DA.Iteration, HeronSRS.Instance.SRS,
                R(extent[0]), R(extent[1]), R(extent[2]), R(extent[3]), R(shape));

            var request = new WmsRequest
            {
                Source = source, Style = style, Time = time, Resolution = resolution, Folder = folder,
                TargetExtent = extent, TargetSrs = HeronSRS.Instance.SRS, HeightOverWidth = shape,
                // With a prefix: prefix_0.png, prefix_1.png... Without: a name made from the inputs, so a new boundary never
                // reuses an older picture's name.
                OutputName = string.IsNullOrWhiteSpace(prefix) ? "wms_" + ShortHash(key) + ".png" : Safe(prefix.Trim()) + "_" + DA.Iteration + ".png"
            };

            bool done = Jobs.Get(key,
                (cancel, progress) =>
                {
                    var r = WmsRaster.Run(request, progress, cancel);
                    r.PreviewPath = string.IsNullOrWhiteSpace(prefix) ? r.ImagePath : PreviewCopy(r.ImagePath, ShortHash(key));
                    return r;
                },
                e => new RasterResult { Error = e.Message, Name = "Error" },
                out RasterResult result, out string progressText);

            if (!done) { DA.SetDataList(0, new[] { "Loading in the background: " + progressText }); return; }
            if (result.Error != null) { AnyError = true; Fail(result.Error); return; }

            foreach (string warning in result.Warnings) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, warning);
            DA.SetDataList(0, result.Info);
            DA.SetData(4, result.Query);
            DA.SetData(5, result.Attribution);
            if (!File.Exists(result.ImagePath)) return;
            DA.SetData(1, result.ImagePath);
            DA.SetData(2, frame.ToNurbsCurve());
            DA.SetData(3, AddPreview(boundary, frame, result.PreviewPath));
        }

        /// <summary>A number with all its digits, for the key.</summary>
        private static string R(double d) => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
    }
}
