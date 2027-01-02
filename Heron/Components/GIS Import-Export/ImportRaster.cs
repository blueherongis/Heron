using Grasshopper.Kernel;
using OSGeo.GDAL;
using OSGeo.OSR;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Render;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace Heron
{
    public class ImportRaster : HeronRasterPreviewComponent
    {
        //Class Constructor
        public ImportRaster() : base("Import Raster", "ImportRaster", "Import georeferenced raster data.", "GIS Import | Export")
        {

        }

        protected override void RegisterInputParams(GH_Component.GH_InputParamManager pManager)
        {
            pManager.AddCurveParameter("Boundary", "boundary", "Boundary curve(s) for raster data", GH_ParamAccess.item);
            pManager.AddTextParameter("Raster Location", "rasterLocation", "File path for the raster data.", GH_ParamAccess.item);
            pManager.AddTextParameter("Clipped Location", "clippedLocation", "Output folder path for the clipped raster data and preview image.", GH_ParamAccess.item, Path.GetTempPath());
            pManager[0].Optional = true;
        }

        protected override void RegisterOutputParams(GH_Component.GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("rasterInfo", "rasterInfo", "List of information about the source dataset.", GH_ParamAccess.item);
            pManager.AddRectangleParameter("rasterExtent", "rasterExtent", "Bounding box for the raster data.", GH_ParamAccess.item);
            pManager.AddTextParameter("clippedRaster", "clippedRaster", "File path for the raster data clipped to the boundary.", GH_ParamAccess.item);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            Curve boundary = null;
            DA.GetData<Curve>(0, ref boundary);

            string sourceFileLocation = string.Empty;
            DA.GetData<string>(1, ref sourceFileLocation);

            string clippedLocation = string.Empty;
            DA.GetData<string>(2, ref clippedLocation);
            if (!Directory.Exists(clippedLocation))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Folder " + clippedLocation + " does not exist.  Using your system's temp folder " + Path.GetTempPath() + " instead.");
                clippedLocation = Path.GetTempPath();
            }

            ///Reset lists for baking
            rects = new List<Rectangle3d>();
            bitmapPaths = new List<string>();

            if (!Heron.GdalConfiguration.Configure(this)) return;
            OSGeo.GDAL.Gdal.AllRegister();
            ///Specific settings for getting WMS images
            OSGeo.GDAL.Gdal.SetConfigOption("GDAL_HTTP_UNSAFESSL", "YES");

            ///Read in the raster data
            string problem = SourceFile.Problem(sourceFileLocation);
            if (problem != null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, problem); return; }
            Dataset datasource = RasterSource.Open(sourceFileLocation);
            string srcInfo = string.Empty;

            if (datasource == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "The raster datasource was unreadable by this component. It may not a valid file type for this component or otherwise null/empty.");
                return;
            }


            ///Get the spatial reference of the input raster file and set to WGS84 if not known
            ///Set up transform from source to WGS84
            OSGeo.OSR.SpatialReference sr = new SpatialReference(Osr.SRS_WKT_WGS84_LAT_LONG);

            if (datasource.GetProjection() == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Spatial Reference System (SRS) is missing.  SRS set automatically set to WGS84.");
            }

            else
            {
                sr = new SpatialReference(datasource.GetProjection());

                if (sr.Validate() != 0)
                {
                    ///Check if SRS needs to be converted from ESRI format to WKT to avoid error:
                    ///"No translation for Lambert_Conformal_Conic to PROJ.4 format is known."
                    ///https://gis.stackexchange.com/questions/128266/qgis-error-6-no-translation-for-lambert-conformal-conic-to-proj-4-format-is-kn
                    SpatialReference srEsri = sr;
                    srEsri.MorphFromESRI();
                    string projEsri = string.Empty;
                    srEsri.ExportToWkt(out projEsri, null);

                    ///If no SRS exists, check Ground Control Points SRS
                    SpatialReference srGCP = new SpatialReference(datasource.GetGCPProjection());
                    string projGCP = string.Empty;
                    srGCP.ExportToWkt(out projGCP, null);

                    if (!string.IsNullOrEmpty(projEsri))
                    {
                        datasource.SetProjection(projEsri);
                        sr = srEsri;
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Spatial Reference System (SRS) morphed form ESRI format.");
                    }
                    else if (!string.IsNullOrEmpty(projGCP))
                    {
                        datasource.SetProjection(projGCP);
                        sr = srGCP;
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Spatial Reference System (SRS) set from Ground Control Points (GCPs).");
                    }
                    else
                    {
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Spatial Reference System (SRS) is unknown or unsupported.  SRS assumed to be WGS84." +
                            "Try setting the SRS with the GdalWarp component using -t_srs EPSG:4326 for the option input.");
                        sr.SetWellKnownGeogCS("WGS84");
                    }

                }
                else { AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Data source SRS: " + SrsText.Label(sr)); }
            }

            ///Get info about image
            srcInfo = RasterSource.Info(datasource);

            ///Get HeronSRS
            OSGeo.OSR.SpatialReference heronSRS = new OSGeo.OSR.SpatialReference("");
            heronSRS.SetFromUserInput(HeronSRS.Instance.SRS);
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Heron's Spatial Spatial Reference System (SRS): " + HeronSRS.Instance.SRS);
            Message = SrsText.Label(heronSRS);

            if (ModelLocation.IsMissing(this)) return;
            ///Apply EAP to HeronSRS
            Transform heronToUserSRSTransform = Heron.Convert.GetUserSRSToHeronSRSTransform(heronSRS);
            Transform userSRSToHeronTransform = Heron.Convert.GetHeronSRSToUserSRSTransform(heronSRS);

            //OSGeo.OSR.SpatialReference dst = new OSGeo.OSR.SpatialReference("");
            //dst.SetWellKnownGeogCS("WGS84");
            OSGeo.OSR.CoordinateTransformation coordTransform = new OSGeo.OSR.CoordinateTransformation(sr, heronSRS);
            OSGeo.OSR.CoordinateTransformation revTransform = new OSGeo.OSR.CoordinateTransformation(heronSRS, sr);

            double[] adfGeoTransform = new double[6];
            double[] invTransform = new double[6];
            datasource.GetGeoTransform(adfGeoTransform);
            Gdal.InvGeoTransform(adfGeoTransform, invTransform);
            Band band = datasource.GetRasterBand(1);

            int width = datasource.RasterXSize;
            int height = datasource.RasterYSize;

            ///Dataset bounding box
            double oX = adfGeoTransform[0] + adfGeoTransform[1] * 0 + adfGeoTransform[2] * 0;
            double oY = adfGeoTransform[3] + adfGeoTransform[4] * 0 + adfGeoTransform[5] * 0;
            double eX = adfGeoTransform[0] + adfGeoTransform[1] * width + adfGeoTransform[2] * height;
            double eY = adfGeoTransform[3] + adfGeoTransform[4] * width + adfGeoTransform[5] * height;

            ///Transform to WGS84. 
            ///TODO: Allow for UserSRS
            double[] extMinPT = new double[3] { oX, eY, 0 };
            double[] extMaxPT = new double[3] { eX, oY, 0 };
            coordTransform.TransformPoint(extMinPT);
            coordTransform.TransformPoint(extMaxPT);
            Point3d dsMin = new Point3d(extMinPT[0], extMinPT[1], extMinPT[2]);
            Point3d dsMax = new Point3d(extMaxPT[0], extMaxPT[1], extMaxPT[2]);

            ///Get bounding box for entire raster data
            //Rectangle3d datasourceBBox = new Rectangle3d(Plane.WorldXY, Heron.Convert.WGSToXYZ(dsMin), Heron.Convert.WGSToXYZ(dsMax));
            ///Made in the Heron SRS and then moved to the model, so that it turns with the north of the EAP
            Rectangle3d datasourceBBox = new Rectangle3d(Plane.WorldXY, dsMin, dsMax);
            datasourceBBox.Transform(heronToUserSRSTransform);

            ///https://gis.stackexchange.com/questions/312440/gdal-translate-bilinear-interpolation
            ///set output to georeferenced tiff as a catch-all

            string clippedRasterFile = Path.Combine(clippedLocation, Path.GetFileNameWithoutExtension(sourceFileLocation) + "_clipped.tif");
            string previewPNG = Path.Combine(clippedLocation, Path.GetFileNameWithoutExtension(sourceFileLocation) + "_preview.png");
            if (sourceFileLocation.Contains("http://") || sourceFileLocation.Contains("https://"))
            {
                previewPNG = Path.Combine(clippedLocation, "ImportRaster_preview.png");
                clippedRasterFile = Path.Combine(clippedLocation, "ImportRaster_clipped.tif");
            }

            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Original Resolution: " + datasource.RasterXSize.ToString() + "x" + datasource.RasterYSize.ToString());

            ///An online map service can have pixels of a few millimeters, so even a small boundary could mean downloading for hours.
            ///Its longest side is kept to this many pixels.  Files keep their own resolution.
            const int mostOnlinePixels = 2048;
            bool online = RasterSource.IsOnlineService(datasource);

            if (boundary != null)
            {

                ///The box around the boundary in the Heron SRS.  With a turned north it is larger than the boundary, and the image is turned
                BoundingBox clipper = boundary.GetBoundingBox(true);
                clipper.Transform(userSRSToHeronTransform);
                Point3d clipperMin = clipper.Corner(true, false, true);
                Point3d clipperMax = clipper.Corner(false, true, true);
                Rectangle3d clippedRect = new Rectangle3d(Plane.WorldXY, new Point3d(clipper.Min.X, clipper.Min.Y, 0), new Point3d(clipper.Max.X, clipper.Max.Y, 0));
                clippedRect.Transform(heronToUserSRSTransform);
                if (Heron.Convert.NorthTurn() == 0) clippedRect = BBoxToRect(boundary.GetBoundingBox(true));

                double lonWest = clipperMin.X;
                double lonEast = clipperMax.X;
                double latNorth = clipperMin.Y;
                double latSouth = clipperMax.Y;

                ///GDALTranslate should also be its own component with full control over options
                var translateOptions = new List<string>
                {
                    "-of", "GTiff",
                    //"-a_nodata", "0",
                    "-projwin_srs", HeronSRS.Instance.SRS,
                    "-projwin", $"{lonWest}", $"{latNorth}", $"{lonEast}", $"{latSouth}"
                };

                if (online)
                {
                    ///Size of the boundary in the service's own pixels
                    double[] corner1 = { lonWest, latNorth, 0 }, corner2 = { lonEast, latSouth, 0 };
                    revTransform.TransformPoint(corner1);
                    revTransform.TransformPoint(corner2);
                    double pixelsX = Math.Abs((corner2[0] - corner1[0]) / adfGeoTransform[1]);
                    double pixelsY = Math.Abs((corner2[1] - corner1[1]) / adfGeoTransform[5]);
                    if (Math.Max(pixelsX, pixelsY) > mostOnlinePixels)
                    {
                        ///A size of 0 lets GDAL work out that side, to keep the proportions
                        translateOptions.AddRange(pixelsX >= pixelsY
                            ? new[] { "-outsize", mostOnlinePixels.ToString(), "0" } : new[] { "-outsize", "0", mostOnlinePixels.ToString() });
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "This is an online map service, so the image is limited to " + mostOnlinePixels +
                            " pixels on its longest side.  For more detail, use a smaller boundary.");
                    }
                }

                using (Dataset clippedDataset = Gdal.wrapper_GDALTranslate(clippedRasterFile, datasource, new GDALTranslateOptions(translateOptions.ToArray()), null, null))
                {
                    Dataset previewDataset = Gdal.wrapper_GDALTranslate(previewPNG, clippedDataset, null, null, null);

                    AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Clipped Resolution: " + clippedDataset.RasterXSize.ToString() + "x" + clippedDataset.RasterYSize.ToString());

                    ///clean up
                    clippedDataset.FlushCache();
                    clippedDataset.Dispose();
                    previewDataset.FlushCache();
                    previewDataset.Dispose();

                    AddPreviewItem(previewPNG, clippedRect);
                    rects.Add(clippedRect);
                    bitmapPaths.Add(previewPNG);
                }

            }

            else
            {
                GDALTranslateOptions previewOptions = null;
                if (online && Math.Max(width, height) > mostOnlinePixels)
                {
                    previewOptions = new GDALTranslateOptions(width >= height
                        ? new[] { "-outsize", mostOnlinePixels.ToString(), "0" } : new[] { "-outsize", "0", mostOnlinePixels.ToString() });
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "This is an online map service, so the preview is limited to " + mostOnlinePixels +
                        " pixels on its longest side.  Use a boundary to get part of it in more detail.");
                }
                Dataset previewDataset = Gdal.wrapper_GDALTranslate(previewPNG, datasource, previewOptions, null, null);

                ///clean up
                previewDataset.FlushCache();
                previewDataset.Dispose();

                AddPreviewItem(previewPNG, datasourceBBox);
                rects.Add(datasourceBBox);
                bitmapPaths.Add(previewPNG);
            }

            ///clean up
            datasource.FlushCache();
            datasource.Dispose();

            DA.SetData(0, srcInfo);
            DA.SetData(1, datasourceBBox);
            DA.SetData(2, clippedRasterFile);

        }



        public override void AppendAdditionalMenuItems(ToolStripDropDown menu)
        {
            ToolStripMenuItem bakePreview = new ToolStripMenuItem("Bake Preview");
            bakePreview.ToolTipText = "Bake this component's preview image(s) to the current layer in Rhino.  A new material is created with each bake.";
            bakePreview.Click += BakePreview;
            menu.Items.Add(bakePreview);

            base.AppendAdditionalComponentMenuItems(menu);
        }

        ///Add the ability to bake the preview
        private List<Rectangle3d> rects = new List<Rectangle3d>();
        private List<string> bitmapPaths = new List<string>();
        private void BakePreview(object sender, EventArgs e)
        {
            ToolStripMenuItem item = sender as ToolStripMenuItem;
            if (item == null)
                return;

            var rhinoDoc = RhinoDoc.ActiveDoc;
            var undoRecord = rhinoDoc.BeginUndoRecord("Bake Heron preview mesh and material from Grasshopper");

            for (int r = 0; r < rects.Count; r++)
            {
                ///Add a unique material to the document based on the preview bitmap
                string matName = "Heron_" + Path.GetFileNameWithoutExtension(bitmapPaths[r]) + "_Preview";
                int increment = rhinoDoc.Materials.Where(s => s.Name.Contains(matName)).Count();
                matName = matName + "-" + increment;
                string previewPath = Path.Combine(Path.GetDirectoryName(bitmapPaths[r]),
                    Path.GetFileNameWithoutExtension(bitmapPaths[r]) + "_Preview-" + increment +
                    Path.GetExtension(bitmapPaths[r]));
                File.Copy(bitmapPaths[r], previewPath, true);

                int matIndex = rhinoDoc.Materials.Add();
                Material previewMat = rhinoDoc.Materials[matIndex];
                previewMat.Name = matName;
                previewMat.SetBitmapTexture(previewPath);
                bool worked = rhinoDoc.Materials.Modify(previewMat, matIndex, true);

                ///Add the preview mesh to the rhino doc
                var rect = rects[r];

                var mesh = Mesh.CreateFromPlanarBoundary(rect.ToNurbsCurve(), MeshingParameters.FastRenderMesh, 0.1);
                TextureMapping tm = TextureMapping.CreatePlaneMapping(rect.Plane, rect.X, rect.Y, new Interval(-1, 1));
                mesh.SetTextureCoordinates(tm, Transform.Identity, true);

                var att = new ObjectAttributes();
                att.MaterialIndex = matIndex;
                att.MaterialSource = ObjectMaterialSource.MaterialFromObject;

                Guid guid = rhinoDoc.Objects.AddMesh(mesh, att);
            }
            rhinoDoc.EndUndoRecord(undoRecord);
        }

        protected override System.Drawing.Bitmap Icon
        {
            get
            {
                return Properties.Resources.icon_import_raster;
            }
        }

        public override Guid ComponentGuid
        {
            get { return new Guid("{6834C93A-5FC3-40AE-A7C3-153E96232990}"); }
        }
    }
}
