using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using OSGeo.GDAL;
using Heron.Utilities.Google3DTiles;
using OSGeo.OSR;
using Rhino.Geometry;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;



namespace Heron
{
    public class ImportTopo : HeronComponent
    {
        public ImportTopo() : base("Import Topo", "ImportTopo", "Create a topographic mesh from a raster file (IMG, HGT, ASCII, DEM, TIF, etc) clipped to a boundary.  " +
            "If the file names its vertical datum (as REST Topo's downloads do), the heights are converted to the vertical datum set in Set SRS (EGM2008 by default).", "GIS Import | Export")
        {

        }

        protected override void RegisterInputParams(GH_Component.GH_InputParamManager pManager)
        {
            pManager.AddCurveParameter("Boundary", "boundary", "Boundary curve(s) for vector data", GH_ParamAccess.list);
            pManager.AddTextParameter("Topography Raster File", "topoFile", "Filepath(s) for the raster topography input", GH_ParamAccess.list);
            pManager.AddTextParameter("Image", "image", "Optional image file(s) to drape on the meshes in the preview and when baked, such as the Image " +
                "output of Slippy Raster, Cesium Raster or Google Raster.  One per boundary; the last is used for any boundaries after it.", GH_ParamAccess.list);
            pManager.AddCurveParameter("Image Frame", "imageFrame", "Optional rectangle(s) each image covers, such as the Image Frame output of a raster " +
                "component.  Without it, the frame a raster component would make for the same boundary is used.  The meshes always get " +
                "texture coordinates from the frame, so an image lines up when mapped or rendered.", GH_ParamAccess.list);
            pManager[0].Optional = true;
            pManager[2].Optional = true;
            pManager[3].Optional = true;
        }

        protected override void RegisterOutputParams(GH_Component.GH_OutputParamManager pManager)
        {
            pManager.AddMeshParameter("Topography Mesh", "topoMesh", "Resultant topographic mesh from the source file", GH_ParamAccess.tree);
            pManager.AddRectangleParameter("Topography Extent", "topoExtent", "Bounding box for the entire source file", GH_ParamAccess.item);
            pManager.AddTextParameter("Topography Source Info", "topoInfo", "Raster info about topography source", GH_ParamAccess.item);

        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            List<Curve> boundary = new List<Curve>();
            DA.GetDataList<Curve>(0, boundary);

            List<string> IMG_files = new List<string>();
            DA.GetDataList<string>(1, IMG_files);

            ///Images to drape, and the frames they cover (see DrapedImage.cs)
            var images = new List<string>();
            DA.GetDataList(2, images);
            var frames = new List<Curve>();
            DA.GetDataList(3, frames);

            if (!Heron.GdalConfiguration.Configure(this)) return;
            OSGeo.GDAL.Gdal.AllRegister();

            ///Say so if a file is missing
            string problem = IMG_files.Select(SourceFile.Problem).FirstOrDefault(p => p != null);
            if (problem != null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, problem); return; }

            /// Join several files into one grid, to avoid gaps between them.  Files in another coordinate system than the first are
            /// converted to it (see TopoFiles.cs)
            using var topoFiles = new TopoFiles(this, IMG_files);
            Dataset datasource = topoFiles.Grid;

            //Dataset datasource = Gdal.Open(IMG_file, Access.GA_ReadOnly);
            if (datasource == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "The topography datasource was unreadable by this component. It may not a valid file type for this component or otherwise null/empty.");
                return;
            }

            ///Get info about image
            string srcInfo = string.Empty;
            srcInfo = RasterSource.Info(datasource, IMG_files);


            ///Get the spatial reference of the input raster file and set to WGS84 if not known
            ///Set up transform from source to WGS84
            OSGeo.OSR.SpatialReference sr = new SpatialReference(Osr.SRS_WKT_WGS84_LAT_LONG);
            if (datasource.GetProjection() == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Coordinate Reference System (CRS) is missing.  CRS set automatically set to WGS84.");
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

                else
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Data source SRS: " + SrsText.Label(sr));
                }
            }
            ///Kept for the "Set Heron SRS to this data's SRS" menu item
            sr.ExportToWkt(out _dataSrs, null);

            ///Get HeronSRS
            OSGeo.OSR.SpatialReference heronSRS = new OSGeo.OSR.SpatialReference("");
            heronSRS.SetFromUserInput(HeronSRS.Instance.SRS);
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Heron's Spatial Spatial Reference System (SRS): " + HeronSRS.Instance.SRS);
            Message = SrsText.Label(heronSRS);

            if (ModelLocation.IsMissing(this)) return;
            ///Apply EAP to HeronSRS
            Transform heronToUserSRSTransform = Heron.Convert.GetUserSRSToHeronSRSTransform(heronSRS);
            Transform userSRSToHeronTransform = Heron.Convert.GetHeronSRSToUserSRSTransform(heronSRS);

            ///Set transforms between source and HeronSRS
            OSGeo.OSR.CoordinateTransformation coordTransform = new OSGeo.OSR.CoordinateTransformation(sr, heronSRS);
            OSGeo.OSR.CoordinateTransformation revTransform = new OSGeo.OSR.CoordinateTransformation(heronSRS, sr);

            double[] adfGeoTransform = new double[6];
            double[] invTransform = new double[6];
            datasource.GetGeoTransform(adfGeoTransform);
            Gdal.InvGeoTransform(adfGeoTransform, invTransform);
            ///Kept for the whole file: the two above are filled again for each boundary's part of it
            double[] fileToPixel = (double[])invTransform.Clone();

            int width = datasource.RasterXSize;
            int height = datasource.RasterYSize;

            ///Dataset bounding box
            double oX = adfGeoTransform[0] + adfGeoTransform[1] * 0 + adfGeoTransform[2] * 0;
            double oY = adfGeoTransform[3] + adfGeoTransform[4] * 0 + adfGeoTransform[5] * 0;
            double eX = adfGeoTransform[0] + adfGeoTransform[1] * width + adfGeoTransform[2] * height;
            double eY = adfGeoTransform[3] + adfGeoTransform[4] * width + adfGeoTransform[5] * height;

            ///Transform to Heron SRS
            double[] extMinPT = new double[3] { oX, eY, 0 };
            double[] extMaxPT = new double[3] { eX, oY, 0 };
            coordTransform.TransformPoint(extMinPT);
            coordTransform.TransformPoint(extMaxPT);
            Point3d dsMin = new Point3d(extMinPT[0], extMinPT[1], extMinPT[2]);
            Point3d dsMax = new Point3d(extMaxPT[0], extMaxPT[1], extMaxPT[2]);

            ///Made in the Heron SRS and then moved to the model, so that it turns with the north of the EAP
            Rectangle3d dsbox = new Rectangle3d(Plane.WorldXY, dsMin, dsMax);
            dsbox.Transform(heronToUserSRSTransform);

            ///Get pixel size for vertex adjustment
            double pixelWidth = dsbox.Width / width;
            double pixelHeight = dsbox.Height / height;

            ///Declare trees
            GH_Structure<GH_Point> pointcloud = new GH_Structure<GH_Point>();
            GH_Structure<GH_Integer> rCount = new GH_Structure<GH_Integer>();
            GH_Structure<GH_Integer> cCount = new GH_Structure<GH_Integer>();
            GH_Structure<GH_Mesh> tMesh = new GH_Structure<GH_Mesh>();

            ///Heights: from the file's vertical datum, if it names one, to the one set in Set SRS (see VerticalDatums.cs)
            var heights = new HeightConverter(sr, HeronSRS.Instance.VerticalDatum);

            ///Ensure there is a boundary for the for loop when clip is false and no boundaries are input
            if (!clip && boundary.Count == 0) { boundary.Add(dsbox.ToNurbsCurve()); }

            for (int i = 0; i < boundary.Count; i++)
            {
                GH_Path path = new GH_Path(i);

                Curve clippingBoundary = boundary[i];

                if (!clip) { clippingBoundary = dsbox.ToNurbsCurve(); }

                string clippedTopoFile = "/vsimem/topoclipped.tif";

                if (!(dsbox.BoundingBox.Contains(clippingBoundary.GetBoundingBox(true).Min) && (dsbox.BoundingBox.Contains(clippingBoundary.GetBoundingBox(true).Max))) && clip)
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "One or more boundaries may be outside the bounds of the topo dataset.");
                }

                ///Offsets to mesh/boundary based on pixel size
                Point3d clipperMinPreAdd = clippingBoundary.GetBoundingBox(true).Corner(true, false, true);
                Point3d clipperMinPostAdd = new Point3d(clipperMinPreAdd.X, clipperMinPreAdd.Y, clipperMinPreAdd.Z);
                clipperMinPostAdd.Transform(userSRSToHeronTransform);
                Point3d clipperMin = clipperMinPostAdd;

                Point3d clipperMaxPreAdd = clippingBoundary.GetBoundingBox(true).Corner(false, true, true);
                ///add/subtract pixel width if desired to get closer to boundary
                Point3d clipperMaxPostAdd = new Point3d();
                Point3d clipperMax = new Point3d();
                if (clip) 
                { 
                    clipperMaxPostAdd = new Point3d(clipperMaxPreAdd.X + pixelWidth, clipperMaxPreAdd.Y - pixelHeight, clipperMaxPreAdd.Z);
                    clipperMaxPostAdd.Transform(userSRSToHeronTransform);
                    clipperMax = clipperMaxPostAdd;
                }
                else 
                { 
                    ///The whole file, straight from its corners in the Heron SRS: in the model its rectangle can be turned
                    clipperMin = new Point3d(Math.Min(dsMin.X, dsMax.X), Math.Max(dsMin.Y, dsMax.Y), 0);
                    clipperMax = new Point3d(Math.Max(dsMin.X, dsMax.X), Math.Min(dsMin.Y, dsMax.Y), 0);
                }

                double lonWest = clipperMin.X;
                double lonEast = clipperMax.X;
                double latNorth = clipperMin.Y;
                double latSouth = clipperMax.Y;

                var translateOptions = new List<string>
                {
                    "-of", "GTiff",
                    //"-a_nodata", "0", ///Fill no data values with 0 to avoid causing errors in creating the mesh
                    "-projwin_srs", HeronSRS.Instance.SRS,
                    "-projwin", $"{lonWest}", $"{latNorth}", $"{lonEast}", $"{latSouth}"
                };

                ///With Clip on, the mesh is cut to the boundary's rectangle at the end.  An image for this boundary covers all of it (with a
                ///turned north the image is turned and larger than the boundary, but the terrain still stops at the boundary).
                ///The file's pixels can be turned from the Heron SRS, so read the pixels all around the rectangle and one more on each side
                Polyline around = clip ? GeoUtils.GetAoiBoundingPolyline(clippingBoundary) : null;
                Polyline cutTo = around == null ? null : ImageFrame.BoundaryRectangle(around);
                if (cutTo != null)
                {
                    int[] window = PixelsAround(cutTo, userSRSToHeronTransform, revTransform, fileToPixel, datasource.RasterXSize, datasource.RasterYSize);
                    if (window == null)
                    {
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Boundary " + i + " is outside the topo dataset.");
                        continue;
                    }
                    translateOptions = new List<string> { "-of", "GTiff", "-srcwin", $"{window[0]}", $"{window[1]}", $"{window[2]}", $"{window[3]}" };
                }

                bool noDataPresent = false;
                if (fillNoData)
                {
                    translateOptions.AddRange(new List<string> { "-a_nodata", "0" });
                }

                using (Dataset clippedDataset = Gdal.wrapper_GDALTranslate(clippedTopoFile, datasource, new GDALTranslateOptions(translateOptions.ToArray()), null, null))
                {
                    ///Heights go from the file's unit to the unit of the Heron SRS (from Set SRS), the same unit X and Y are in.
                    ///If the file names its vertical datum, that says the height unit (feet in some US files).  Otherwise heights are
                    ///taken to be in meters, as they usually are even when the file's X and Y are in feet
                    VerticalDatums.FromSrs(sr, out double heightUnits);
                    double heronUnits = heronSRS.IsGeographic() == 1 ? 1 : heronSRS.GetLinearUnits();
                    double verticalCorrection = heightUnits / heronUnits;

                    Band band = clippedDataset.GetRasterBand(1);
                    width = clippedDataset.RasterXSize;
                    height = clippedDataset.RasterYSize;
                    clippedDataset.GetGeoTransform(adfGeoTransform);
                    Gdal.InvGeoTransform(adfGeoTransform, invTransform);

                    rCount.Append(new GH_Integer(height), path);
                    cCount.Append(new GH_Integer(width), path);
                    Mesh mesh = new Mesh();
                    List<Point3d> verts = new List<Point3d>();
                    bool[] noDataAt = new bool[width * height];
                    //var vertsParallel = new System.Collections.Concurrent.ConcurrentDictionary<double[][], Point3d>(Environment.ProcessorCount, ((Urow - 1) * (Lrow - 1)));

                    double[] bits = new double[width * height];
                    band.ReadRaster(0, 0, width, height, bits, width, height, 0, 0);

                    for (int col = 0; col < width; col++)
                    {
                        for (int row = 0; row < height; row++)
                        {
                            // equivalent to bits[col][row] if bits is 2-dimension array
                            double pixel = bits[col + row * width];
                            bool noData = pixel < -9998 || Double.IsNaN(pixel) || pixel > 1000000;
                            if (noData)
                            {
                                if (fillNoData) { pixel = 0; }
                                else { pixel = -9999; }
                                noDataPresent = true;
                                noDataAt[verts.Count] = !fillNoData;
                            }

                            ///Where the height goes: the center of its pixel.  GDAL's six numbers (the geotransform) give the pixel's upper left
                            ///corner, so half a pixel is added across and down
                            double gcol = adfGeoTransform[0] + adfGeoTransform[1] * (col + 0.5) + adfGeoTransform[2] * (row + 0.5);
                            double grow = adfGeoTransform[3] + adfGeoTransform[4] * (col + 0.5) + adfGeoTransform[5] * (row + 0.5);

                            ///Height in the datum set in Set SRS (no-data stays as it is)
                            if (heights.Converts && !noData) pixel = heights.Convert(gcol, grow, pixel);

                            ///convert to WGS84
                            double[] wgsPT = new double[3] { gcol, grow, pixel };
                            coordTransform.TransformPoint(wgsPT);
                            Point3d pt = new Point3d(wgsPT[0], wgsPT[1], wgsPT[2]*verticalCorrection);

                            //verts.Add(Heron.Convert.WGSToXYZ(pt));
                            pt.Transform(heronToUserSRSTransform);
                            verts.Add(pt);

                        }

                        /*Parallel.For(Urow, Lrow - 1, rowP =>
                            {
                                // equivalent to bits[col][row] if bits is 2-dimension array
                                double pixel = bits[col + rowP * width];
                                if (pixel < -10000)
                                {
                                    pixel = 0;
                                }

                                double gcol = adfGeoTransform[0] + adfGeoTransform[1] * col + adfGeoTransform[2] * rowP;
                                double grow = adfGeoTransform[3] + adfGeoTransform[4] * col + adfGeoTransform[5] * rowP;

                                Point3d pt = new Point3d(gcol, grow, pixel);
                                vertsParallel[] = Heron.Convert.ToXYZ(pt);
                            });
                         * */

                    }

                    if (cutTo != null)
                    {
                        ///Only the faces along the boundary are cut.  The points inside stay where they are (see RectangleCut.cs)
                        mesh = RectangleCut.Cut(verts.ToArray(), width, height, cutTo, noDataAt, true);
                        if (mesh == null)
                        {
                            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "There is no terrain inside boundary " + i + ".");
                            band.Dispose();
                            continue;
                        }
                    }
                    else
                    {
                    //Create meshes
                    //non Parallel
                    mesh.Vertices.UseDoublePrecisionVertices = true;
                    mesh.Vertices.AddVertices(verts);
                    //Parallel
                    //mesh.Vertices.AddVertices(vertsParallel.Values);

                    for (int u = 1; u < cCount[path][0].Value; u++)
                    {
                        for (int v = 1; v < rCount[path][0].Value; v++)
                        {
                            int vertex1 = v - 1 + (u - 1) * (height);
                            int vertex2 = v - 1 + u * (height);
                            int vertex3 = v - 1 + u * (height) + 1;
                            int vertex4 = v - 1 + (u - 1) * (height) + 1;
                            if (fillNoData || !noDataPresent)
                            {
                                mesh.Faces.AddFace(vertex1, vertex2, vertex3, vertex4);
                            }
                            else
                            {
                                if (!(mesh.Vertices.Point3dAt(vertex1).Z < -9998) &&
                                    !(mesh.Vertices.Point3dAt(vertex2).Z < -9998) &&
                                    !(mesh.Vertices.Point3dAt(vertex3).Z < -9998) &&
                                    !(mesh.Vertices.Point3dAt(vertex4).Z < -9998)
                                    )
                                {
                                    mesh.Faces.AddFace(vertex1, vertex2, vertex3, vertex4);
                                }
                            }
                        }
                    }

                    mesh.Flip(true, true, true);
                    mesh.Compact();
                    }

                    ///Texture coordinates from the image frame (given, or the one a raster component makes for this boundary),
                    ///and the image to drape, if any
                    var frame = DrapedImage.Frame(frames.Count == 0 ? null : frames[Math.Min(i, frames.Count - 1)], clippingBoundary, out string frameError);
                    if (frameError != null && (images.Count > 0 || frames.Count > 0)) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, frameError);
                    string imageWarning = _drape.Add(mesh, frame, images.Count == 0 ? null : images[Math.Min(i, images.Count - 1)]);
                    if (imageWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, imageWarning);

                    tMesh.Append(new GH_Mesh(mesh), path);

                    band.Dispose();
                }
                /// End using
                
                /// Clean up
                Gdal.Unlink("/vsimem/topoclipped.tif");
            }
            /// End clipping boundary loop
            
            datasource.Dispose();
            ///What the heights are, after converting them, so it can say if some had no grid
            srcInfo = heights.Describe(out string heightWarning) + Environment.NewLine + srcInfo;
            if (heightWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, heightWarning);
            heights.Dispose();

            DA.SetDataTree(0, tMesh);
            DA.SetData(1, dsbox);
            DA.SetData(2, srcInfo);
        }



        /// <summary>
        /// The pixels of the file that cover a rectangle in the model, plus one more on each side: the first column and row, then how many
        /// columns and rows.  Follows the sides of the rectangle, because they can be turned or curved in the file's coordinate system.
        /// Null if the file has none there.  Import Topo Lite uses this too.
        /// </summary>
        internal static int[] PixelsAround(Polyline rectangle, Transform modelToHeron, OSGeo.OSR.CoordinateTransformation heronToFile, double[] fileToPixel, int width, int height)
        {
            double left = double.MaxValue, top = double.MaxValue, right = double.MinValue, bottom = double.MinValue;
            const int steps = 16;
            for (int side = 0; side < 4; side++)
                for (int k = 0; k < steps; k++)
                {
                    var p = rectangle[side] + (rectangle[side + 1] - rectangle[side]) * ((double)k / steps);
                    p.Transform(modelToHeron);
                    p = Heron.Convert.OSRTransformPoint3dToPoint3d(new Point3d(p.X, p.Y, 0), heronToFile);
                    double col = fileToPixel[0] + fileToPixel[1] * p.X + fileToPixel[2] * p.Y, row = fileToPixel[3] + fileToPixel[4] * p.X + fileToPixel[5] * p.Y;
                    left = Math.Min(left, col); right = Math.Max(right, col); top = Math.Min(top, row); bottom = Math.Max(bottom, row);
                }
            int c0 = (int)Math.Max(0, Math.Floor(left) - 1), c1 = (int)Math.Min(width - 1, Math.Ceiling(right) + 1);
            int r0 = (int)Math.Max(0, Math.Floor(top) - 1), r1 = (int)Math.Min(height - 1, Math.Ceiling(bottom) + 1);
            return c1 <= c0 || r1 <= r0 ? null : new[] { c0, r0, c1 - c0 + 1, r1 - r0 + 1 };
        }

        // ---- Draped image: textured preview and bake (only when an Image is given; otherwise Grasshopper's own preview) ----
        private readonly DrapedImage _drape = new DrapedImage();

        protected override void BeforeSolveInstance()
        {
            _drape.Clear();
            base.BeforeSolveInstance();
        }

        public override void DrawViewportMeshes(IGH_PreviewArgs args)
        {
            if (!_drape.Any) { base.DrawViewportMeshes(args); return; }
            if (Hidden || Locked) return;
            _drape.Draw(args);
        }

        public override void BakeGeometry(Rhino.RhinoDoc doc, Rhino.DocObjects.ObjectAttributes att, List<Guid> obj_ids)
        {
            if (!_drape.Any) { base.BakeGeometry(doc, att, obj_ids); return; }
            if (doc == null || obj_ids == null) return;
            _drape.Bake(doc, att, obj_ids);
        }

        private bool clip = true;
        private bool fillNoData = false;
        public bool Clip
        {
            get { return clip; }
            set
            {
                clip = value;
                if ((clip))
                {
                    Message = "Clipped";
                }
                else
                {
                    Message = "Not Clipped";
                }
            }
        }
        public bool FillNoData
        {
            get { return fillNoData; }
            set { fillNoData = value; }
        }

        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            ToolStripMenuItem item = Menu_AppendItem(menu, "Clip topography to boundary", Menu_ClipClicked, true, Clip);
            item.ToolTipText = "Clip topography with the boundary curve input.  If unchecked, the entire raster topography dataset will be created.";
            ToolStripMenuItem fillItem = Menu_AppendItem(menu, "Fill no-data values with 0", Menu_FillNoDataClicked, true, FillNoData);
            fillItem.ToolTipText = "If there are no-data values in the source data, select Fill no data values with 0 to set those pixels to a 0 height.";
            ToolStripMenuItem srsItem = Menu_AppendItem(menu, "Set Heron SRS to this data's SRS", (s, e) => SetSRS.SetFromData(this, _dataSrs, 0, false), !string.IsNullOrEmpty(_dataSrs));
            srsItem.ToolTipText = "Sets the Heron SRS, and its vertical datum if the data names one, to those of this component's data, so the other Heron components match it.  " +
                "Any Set SRS component on the canvas is updated too.";
        }

        ///The coordinate system of the last file read, as WKT
        private string _dataSrs;

        private void Menu_ClipClicked(object sender, EventArgs e)
        {
            RecordUndoEvent("Clip");
            Clip = !Clip;
            ExpireSolution(true);
        }
        private void Menu_FillNoDataClicked(object sender, EventArgs e)
        {
            RecordUndoEvent("FillNoData");
            FillNoData = !FillNoData;
            ExpireSolution(true);
        }

        public override bool Write(GH_IO.Serialization.GH_IWriter writer)
        {
            writer.SetBoolean("Clip", Clip);
            writer.SetBoolean("FillNoData", FillNoData);
            return base.Write(writer);
        }
        public override bool Read(GH_IO.Serialization.GH_IReader reader)
        {
            Clip = reader.GetBoolean("Clip");
            FillNoData = reader.GetBoolean("FillNoData");
            return base.Read(reader);
        }


        protected override System.Drawing.Bitmap Icon
        {
            get
            {
                return Properties.Resources.icon_import_topo;
            }
        }

        public override Guid ComponentGuid
        {
            get { return new Guid("{ECD33DB6-4148-42EF-94D7-C012E8175847}"); }
        }
    }
}
