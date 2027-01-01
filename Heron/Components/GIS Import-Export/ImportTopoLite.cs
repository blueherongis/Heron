using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using OSGeo.GDAL;
using OSGeo.OSR;
using Rhino.Geometry;
using System;
using System.Collections.Generic;
using System.Linq;


namespace Heron
{
    public class ImportTopoLite : HeronComponent
    {
        public ImportTopoLite() : base("Import Topo Lite", "ITL", "Create a topographic mesh from a raster file (IMG, HGT, ASCII, DEM, TIF, etc) without Set SRS, Set EAP or a Rhino file.  " +
            "With an Earth Anchor Point, that place goes to 0,0 and everything is in meters, in its UTM zone or in the SRS input.  Import OSM Lite and Import Vector Lite with the same inputs " +
            "fit on it.  Without an Earth Anchor Point and an SRS, the terrain keeps the coordinates and units of the file and can be far from Rhino's origin.  " +
            "A file in degrees is then wildly stretched in the z dimension, because its heights are usually in meters.", "GIS Import | Export")
        {

        }

        protected override void RegisterInputParams(GH_Component.GH_InputParamManager pManager)
        {
            pManager.AddCurveParameter("Boundary", "boundary", "Curve(s) around the area to import, in the same coordinates as the result.  Each one gives a mesh of the rectangle around it.  " +
                "Without a boundary, the whole file is imported.", GH_ParamAccess.list);
            pManager.AddTextParameter("Topography Raster File", "topoFile", "Filepath(s) for the raster topography input", GH_ParamAccess.list);
            int anchor = pManager.AddPointParameter(LiteLocation.AnchorName, "eap", "Optional point with the longitude as X and the latitude as Y, in degrees, such as {-122.4058, 37.8024}.  This place goes to 0,0 " +
                "and everything is in meters, in its UTM zone or in the SRS input.  Draw the boundary around 0,0 then.  Without this and without an SRS, the terrain keeps the coordinates of the file.", GH_ParamAccess.item);
            int srs = pManager.AddTextParameter(LiteLocation.SrsName, "SRS", "Optional coordinate system to put the terrain in: a code such as EPSG:26910, or the WKT output of Set SRS.  " +
                "The results are always in meters, also if the coordinate system is in feet.  Heights come out in meters too if the file says what unit they are in.  They keep their vertical datum, also if this text ends with one.", GH_ParamAccess.item);
            foreach (int optional in new[] { 0, anchor, srs }) pManager[optional].Optional = true;
        }

        protected override void RegisterOutputParams(GH_Component.GH_OutputParamManager pManager)
        {
            pManager.AddMeshParameter("Topography Mesh", "topoMesh", "Resultant topographic mesh from the source file", GH_ParamAccess.tree);
            pManager.AddRectangleParameter("Topography Extent", "topoExtent", "Rectangle around the entire source file, in the same coordinates as the mesh", GH_ParamAccess.item);
            pManager.AddTextParameter("Topography Source Info", "topoInfo", "Where the terrain was put and what happened to its heights, if there is an Earth Anchor Point or an SRS, and then what GDAL says about the file", GH_ParamAccess.item);

        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            List<Curve> boundary = new List<Curve>();
            DA.GetDataList<Curve>(0, boundary);

            bool clip = false;
            if (boundary.Count > 0) { clip = true; }

            List<string> IMG_files = new List<string>();
            DA.GetDataList<string>(1, IMG_files);

            if (!Heron.GdalConfiguration.Configure(this)) return;
            OSGeo.GDAL.Gdal.AllRegister();
            Message = "";

            ///Say so if a file is missing
            string problem = IMG_files.Select(SourceFile.Problem).FirstOrDefault(p => p != null);
            if (problem != null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, problem); return; }

            /// Join several files into one grid, to avoid gaps between them.  Files in another coordinate system than the first are
            /// converted to it (see TopoFiles.cs)
            using var topoFiles = new TopoFiles(this, IMG_files);
            Dataset datasource = topoFiles.Grid;
            
            //Dataset datasource = Gdal.Open(combinedVRT, Access.GA_ReadOnly);


            if (datasource == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "The topography datasource was unreadable by this component. It may not a valid file type for this component or otherwise null/empty.");
                return;
            }

            ///Get info about image
            string srcInfo = string.Empty;
            srcInfo = RasterSource.Info(datasource, IMG_files);


            ///Get the spatial reference of the input raster file
            OSGeo.OSR.SpatialReference sr = new SpatialReference(Osr.SRS_WKT_WGS84_LAT_LONG);
            if (datasource.GetProjection() == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Coordinate Reference System (CRS) is missing.  Failed to create a mesh.");
                return;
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
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Spatial Reference System (SRS) is unknown or unsupported.  " +
                            "Failed to create a mesh.");
                        return;
                    }
                }

                else
                {
                    //AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Data source SRS: EPSG:" + sr.GetAttrValue("AUTHORITY", 1));
                }
            }


            double[] adfGeoTransform = new double[6];
            datasource.GetGeoTransform(adfGeoTransform);

            ///With an Earth Anchor Point or an SRS, the terrain goes to that place in meters.  Everything after this is for terrain that stays where the file has it
            if (!ReadLocation(DA, datasource, sr, adfGeoTransform, clip, out LiteLocation location)) return;
            if (location != null)
            {
                ImportPlaced(DA, datasource, sr, adfGeoTransform, boundary, location, srcInfo);
                return;
            }

            int width = datasource.RasterXSize;
            int height = datasource.RasterYSize;

            ///Dataset bounding box.  Get before using statement in case using fails.
            double oX = adfGeoTransform[0] + adfGeoTransform[1] * 0 + adfGeoTransform[2] * 0;
            double oY = adfGeoTransform[3] + adfGeoTransform[4] * 0 + adfGeoTransform[5] * 0;
            double eX = adfGeoTransform[0] + adfGeoTransform[1] * width + adfGeoTransform[2] * height;
            double eY = adfGeoTransform[3] + adfGeoTransform[4] * width + adfGeoTransform[5] * height;

            Point3d dsMin = new Point3d(oX, eY, 0);
            Point3d dsMax = new Point3d(eX, oY, 0);

            Rectangle3d dsbox = new Rectangle3d(Plane.WorldXY, dsMin, dsMax);

            ///Get pixel size for vertex adjustment
            double pixelWidth = dsbox.Width / width;
            double pixelHeight = dsbox.Height / height;

            ///Declare trees
            GH_Structure<GH_Point> pointcloud = new GH_Structure<GH_Point>();
            GH_Structure<GH_Integer> rCount = new GH_Structure<GH_Integer>();
            GH_Structure<GH_Integer> cCount = new GH_Structure<GH_Integer>();
            GH_Structure<GH_Mesh> tMesh = new GH_Structure<GH_Mesh>();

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
                Point3d clipperMin = clipperMinPostAdd;

                Point3d clipperMaxPreAdd = clippingBoundary.GetBoundingBox(true).Corner(false, true, true);
                ///add/subtract pixel width if desired to get closer to boundary
                Point3d clipperMaxPostAdd = new Point3d();
                Point3d clipperMax = new Point3d();
                if (clip)
                {
                    clipperMaxPostAdd = new Point3d(clipperMaxPreAdd.X + pixelWidth, clipperMaxPreAdd.Y - pixelHeight, clipperMaxPreAdd.Z);
                    clipperMax = clipperMaxPostAdd;
                }
                else
                {
                    clipperMaxPostAdd = new Point3d(clipperMaxPreAdd.X, clipperMaxPreAdd.Y, clipperMaxPreAdd.Z);
                    clipperMax = clipperMaxPostAdd;
                }

                double lonWest = clipperMin.X;
                double lonEast = clipperMax.X;
                double latNorth = clipperMin.Y;
                double latSouth = clipperMax.Y;

                ///Heights are at pixel centers, half a pixel in, so start one pixel earlier too.  The mesh then still covers the boundary.
                ///Never past the file's edges, where there are no heights to read
                ///(a boundary that misses the file altogether is left alone, and gives the warning above)
                bool overlaps = lonWest < dsMax.X && lonEast > dsMin.X && latSouth < dsMax.Y && latNorth > dsMin.Y;
                if (clip && overlaps)
                {
                    lonWest = Math.Max(lonWest - pixelWidth, dsMin.X);
                    latNorth = Math.Min(latNorth + pixelHeight, dsMax.Y);
                    lonEast = Math.Min(lonEast, dsMax.X);
                    latSouth = Math.Max(latSouth, dsMin.Y);
                }

                string spatialReference = string.Empty;
                sr.ExportToWkt(out spatialReference, null);

                var translateOptions = new List<string>
                {
                    "-of", "GTiff",
                    //"-a_nodata", "0", ///Fill no data values with 0 to avoid causing errors in creating the mesh
                    "-projwin_srs", spatialReference,
                    "-projwin", $"{lonWest}", $"{latNorth}", $"{lonEast}", $"{latSouth}"

                };

                bool fillNoData = false;
                bool noDataPresent = false;
                if (fillNoData)
                {
                    translateOptions.AddRange(new List<string> { "-a_nodata", "0"});
                }

                using (Dataset clippedDataset = Gdal.wrapper_GDALTranslate(clippedTopoFile, datasource, new GDALTranslateOptions(translateOptions.ToArray()), null, null))
                {
                    Band band = clippedDataset.GetRasterBand(1);
                    width = clippedDataset.RasterXSize;
                    height = clippedDataset.RasterYSize;
                    clippedDataset.GetGeoTransform(adfGeoTransform);

                    rCount.Append(new GH_Integer(height), path);
                    cCount.Append(new GH_Integer(width), path);
                    Mesh mesh = new Mesh();
                    List<Point3d> verts = new List<Point3d>();
                    
                    double[] bits = new double[width * height];
                    band.ReadRaster(0, 0, width, height, bits, width, height, 0, 0);

                    for (int col = 0; col < width; col++)
                    {
                        for (int row = 0; row < height; row++)
                        {
                            // equivalent to bits[col][row] if bits is 2-dimension array
                            double pixel = bits[col + row * width];
                            if (pixel < -9998 || Double.IsNaN(pixel) || pixel > 1000000)
                            {
                                if (fillNoData) { pixel = 0; }
                                else { pixel = -9999; }
                                noDataPresent = true;
                            }

                            ///Where the height goes: the center of its pixel.  GDAL's six numbers (the geotransform) give the pixel's upper left
                            ///corner, so half a pixel is added across and down
                            double gcol = adfGeoTransform[0] + adfGeoTransform[1] * (col + 0.5) + adfGeoTransform[2] * (row + 0.5);
                            double grow = adfGeoTransform[3] + adfGeoTransform[4] * (col + 0.5) + adfGeoTransform[5] * (row + 0.5);

                            Point3d pt = new Point3d(gcol, grow, pixel);

                            verts.Add(pt);
                        }

                    }

                    /// Create mesh
                    mesh.Vertices.UseDoublePrecisionVertices = true;
                    mesh.Vertices.AddVertices(verts);

                    for (int u = 1; u < width; u++)
                    {
                        for (int v = 1; v < height; v++)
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
                    tMesh.Append(new GH_Mesh(mesh), path);

                    band.Dispose();
                }
                /// End using

                ///Clean up
                Gdal.Unlink("/vsimem/topoclipped.tif");
            }
            /// End clipping boundary loop

            datasource.Dispose();

            DA.SetDataTree(0, tMesh);
            DA.SetData(1, dsbox);
            DA.SetData(2, srcInfo);
        }

        // ---------- Terrain at a place of its own (Earth Anchor Point or SRS) ----------

        /// <summary>
        /// Reads the Earth Anchor Point and SRS inputs.  location is null if both are empty.  Gives false, after saying why on the component, if they can't be used.
        /// </summary>
        private bool ReadLocation(IGH_DataAccess DA, Dataset file, SpatialReference fileSrs, double[] toFile, bool clip, out LiteLocation location)
        {
            location = null;
            if (!LiteLocation.ReadAnchor(this, DA, out Point3d anchor)) return false;
            string srs = null;
            DA.GetData(LiteLocation.SrsName, ref srs);
            if (!anchor.IsValid && string.IsNullOrWhiteSpace(srs)) return true;

            // The middle of the file gives the UTM zone if there is no anchor point, and a warning if the file is far away from it.  With both an anchor and
            // a boundary it isn't needed: only what is in the boundary comes in, and a file of a whole country can have its middle anywhere
            var middles = new List<Point3d>();
            if (!anchor.IsValid || !clip)
            {
                double[] x = { file.RasterXSize / 2.0 }, y = { file.RasterYSize / 2.0 };
                PixelsToFile(x, y, toFile);
                using (var from = LiteLocation.Horizontal(fileSrs))
                using (var wgs = new SpatialReference(""))
                {
                    wgs.SetFromUserInput("WGS84");
                    using (var transform = new OSGeo.OSR.CoordinateTransformation(from, wgs)) TransformAll(transform, x, y);
                }
                if (Math.Abs(x[0]) <= 180 && Math.Abs(y[0]) <= 90) middles.Add(new Point3d(x[0], y[0], 0));   // not if it is NaN
            }
            if (!anchor.IsValid && middles.Count == 0)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "The terrain can't be placed, because the place of the file isn't known.");
                return false;
            }
            location = LiteLocation.Read(this, DA, anchor, middles, false, "the results are in meters", false);
            return location != null;
        }

        /// <summary>
        /// Makes the meshes.  The pixels of the file are usually turned a little in the new map system, so a boundary is cut out the way Import Topo does
        /// it: read the pixels around it, move their centers to the model, and cut the mesh along the rectangle around the boundary.
        /// </summary>
        private void ImportPlaced(IGH_DataAccess DA, Dataset file, SpatialReference fileSrs, double[] toFile, List<Curve> boundaries, LiteLocation location, string fileInfo)
        {
            int columns = file.RasterXSize, rows = file.RasterYSize;
            var toPixel = new double[6];
            Gdal.InvGeoTransform(toFile, toPixel);
            location.Move.TryGetInverse(out Transform toMap);

            // Heights only get another unit, and only if the file says which one it uses.  They keep their vertical datum
            bool unitKnown = LiteLocation.HeightUnit(fileSrs, out double heightUnit);
            string heights = !unitKnown ? "The heights are as in the file, because it doesn't say what unit they are in."
                : (Math.Abs(heightUnit - 1) < 1e-9 ? "The heights are in meters." : "The heights were multiplied by " + heightUnit.ToString("0.########", System.Globalization.CultureInfo.InvariantCulture) + " to get meters.") +
                  "  They keep the vertical datum of the file.";

            var meshes = new GH_Structure<GH_Mesh>();
            Rectangle3d extent;
            using (var from = LiteLocation.Horizontal(fileSrs))
            using (var to = new SpatialReference(""))
            {
                to.SetFromUserInput(location.Srs);
                using (var toPlace = new OSGeo.OSR.CoordinateTransformation(from, to))
                using (var toSource = new OSGeo.OSR.CoordinateTransformation(to, from))
                {
                    extent = ExtentOf(columns, rows, toFile, toPlace, location.Move);

                    for (int i = 0; i < Math.Max(1, boundaries.Count); i++)
                    {
                        var path = new GH_Path(i);
                        int[] window = { 0, 0, columns, rows };   // first column and row, and how many
                        Polyline cutTo = null;
                        if (boundaries.Count > 0)
                        {
                            var box = boundaries[i]?.GetBoundingBox(true) ?? BoundingBox.Empty;
                            if (!box.IsValid) { AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Boundary " + i + " is not a valid curve."); meshes.EnsurePath(path); continue; }
                            cutTo = new Rectangle3d(Plane.WorldXY, new Point3d(box.Min.X, box.Min.Y, 0), new Point3d(box.Max.X, box.Max.Y, 0)).ToPolyline();
                            window = ImportTopo.PixelsAround(cutTo, toMap, toSource, toPixel, columns, rows);
                            if (window == null)
                            {
                                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Boundary " + i + " is outside the topo dataset." + (location.IsAnchored ? "  Draw it around 0,0, where the Earth Anchor Point is." : ""));
                                meshes.EnsurePath(path);
                                continue;
                            }
                            if (extent.IsValid && !(extent.BoundingBox.Contains(new Point3d(box.Min.X, box.Min.Y, 0)) && extent.BoundingBox.Contains(new Point3d(box.Max.X, box.Max.Y, 0))))
                                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "One or more boundaries may be outside the bounds of the topo dataset.");
                        }

                        var points = ReadPoints(file, window, toFile, toPlace, location.Move, heightUnit, out bool[] noHeight);
                        // Without a boundary nothing is cut, so the rectangle is larger than the terrain
                        if (cutTo == null)
                        {
                            var all = new BoundingBox(points.Where((p, k) => !noHeight[k]));
                            if (all.IsValid) all.Inflate(1);
                            cutTo = all.IsValid ? new Rectangle3d(Plane.WorldXY, new Point3d(all.Min.X, all.Min.Y, 0), new Point3d(all.Max.X, all.Max.Y, 0)).ToPolyline() : null;
                        }
                        var mesh = cutTo == null ? null : RectangleCut.Cut(points, window[2], window[3], cutTo, noHeight, true);
                        if (mesh == null)
                        {
                            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, boundaries.Count > 0 ? "There is no terrain inside boundary " + i + "." : "There are no heights in this file.");
                            meshes.EnsurePath(path);
                            continue;
                        }
                        meshes.Append(new GH_Mesh(mesh), path);
                    }
                }
            }

            DA.SetDataTree(0, meshes);
            if (extent.IsValid) DA.SetData(1, extent);
            DA.SetData(2, location.About + Environment.NewLine + heights + Environment.NewLine + fileInfo);
        }

        /// <summary>The heights of some of the pixels as points in the model, column by column as RectangleCut wants them.</summary>
        /// <param name="noHeight">True for a pixel without a height, or at a place that the new map system can't show.</param>
        private static Point3d[] ReadPoints(Dataset file, int[] window, double[] toFile, OSGeo.OSR.CoordinateTransformation toPlace, Transform move, double heightUnit, out bool[] noHeight)
        {
            int columns = window[2], rows = window[3];
            var z = new double[columns * rows];
            using (var band = file.GetRasterBand(1)) band.ReadRaster(window[0], window[1], columns, rows, z, columns, rows, 0, 0);

            // A height belongs to the center of its pixel, so half a pixel is added.  All points are converted at once, which is much faster than one by one
            double[] x = new double[z.Length], y = new double[z.Length];
            for (int c = 0, k = 0; c < columns; c++)
                for (int r = 0; r < rows; r++, k++) { x[k] = window[0] + c + 0.5; y[k] = window[1] + r + 0.5; }
            PixelsToFile(x, y, toFile);
            TransformAll(toPlace, x, y);

            var points = new Point3d[z.Length];
            noHeight = new bool[z.Length];
            for (int c = 0, k = 0; c < columns; c++)
                for (int r = 0; r < rows; r++, k++)
                {
                    double height = z[c + r * columns];   // the file has them row by row
                    noHeight[k] = height < -9998 || double.IsNaN(height) || height > 1000000 || double.IsNaN(x[k]);
                    points[k] = noHeight[k] ? Point3d.Origin : new Point3d(x[k], y[k], height * heightUnit);
                    points[k].Transform(move);
                }
            return points;
        }

        /// <summary>The rectangle around the whole file in the model.  It follows the sides of the file, because they can be turned or curved there.</summary>
        private static Rectangle3d ExtentOf(int columns, int rows, double[] toFile, OSGeo.OSR.CoordinateTransformation toPlace, Transform move)
        {
            const int Steps = 16;
            var x = new List<double>(); var y = new List<double>();
            for (int i = 0; i <= Steps; i++)
            {
                double c = columns * (double)i / Steps, r = rows * (double)i / Steps;
                x.AddRange(new[] { c, c, 0, columns }); y.AddRange(new[] { 0, rows, r, r });
            }
            double[] xs = x.ToArray(), ys = y.ToArray();
            PixelsToFile(xs, ys, toFile);
            TransformAll(toPlace, xs, ys);
            var box = BoundingBox.Empty;
            for (int i = 0; i < xs.Length; i++)
            {
                if (double.IsNaN(xs[i])) continue;
                var p = new Point3d(xs[i], ys[i], 0);
                p.Transform(move);
                box.Union(p);
            }
            return box.IsValid ? new Rectangle3d(Plane.WorldXY, box.Min, box.Max) : Rectangle3d.Unset;
        }

        /// <summary>From columns and rows to coordinates of the file, with GDAL's six numbers (the geotransform).</summary>
        private static void PixelsToFile(double[] x, double[] y, double[] g)
        {
            for (int i = 0; i < x.Length; i++)
            {
                double c = x[i], r = y[i];
                x[i] = g[0] + g[1] * c + g[2] * r;
                y[i] = g[3] + g[4] * c + g[5] * r;
            }
        }

        /// <summary>Converts coordinates from one map system to another.  Those that can't be converted become NaN.</summary>
        private static void TransformAll(OSGeo.OSR.CoordinateTransformation transform, double[] x, double[] y)
        {
            try { transform.TransformPoints(x.Length, x, y, new double[x.Length]); }
            catch (ApplicationException) { /* points it can't convert have infinite numbers, which are checked below */ }
            for (int i = 0; i < x.Length; i++) if (double.IsInfinity(x[i]) || double.IsNaN(x[i]) || double.IsInfinity(y[i]) || double.IsNaN(y[i])) x[i] = y[i] = double.NaN;
        }



        protected override System.Drawing.Bitmap Icon
        {
            get
            {
                return Properties.Resources.icon_import_topo_lite;
            }
        }

        public override Guid ComponentGuid
        {
            get { return new Guid("2B986E2F-F1D0-460E-9C2D-07A9813BF7F6"); }
        }
    }
}
