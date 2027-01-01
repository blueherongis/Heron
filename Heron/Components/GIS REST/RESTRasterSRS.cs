using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Render;
using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Windows.Forms;

namespace Heron
{
    public class RESTRasterSRS : HeronRasterPreviewComponent
    {
        //Class Constructor
        public RESTRasterSRS() : base("Get REST Raster", "RESTRaster", "Get raster imagery from ArcGIS REST Services.  " +
            "Use the SetSRS component to set the spatial reference system used by this component.", "GIS REST")
        {

        }


        protected override void RegisterInputParams(GH_Component.GH_InputParamManager pManager)
        {
            pManager.AddCurveParameter("Boundary", "boundary", "Boundary curve(s) for imagery", GH_ParamAccess.list);
            pManager.AddIntegerParameter("Resolution", "resolution", "Maximum resolution for images", GH_ParamAccess.item, 1024);
            pManager.AddTextParameter("Folder Path", "folderPath", "Parent folder for the files.  They go in its RESTRaster subfolder.  Default: HeronCache in the system temp folder.", GH_ParamAccess.item, HeronCache.Root);
            pManager.AddTextParameter("Prefix", "prefix", "Prefix for image file name", GH_ParamAccess.item, "restRaster");
            pManager.AddTextParameter("REST URL", "URL", "ArcGIS REST Service website to query. Use the component \nmenu item \"Create REST Raster Source List\" for some examples.", GH_ParamAccess.item);
            pManager.AddTextParameter("Image Type", "imageType", "Image file type to download from the service.  " +
                "Some REST raster services have a range of available types including jpg, tif, png, png32, svg.", GH_ParamAccess.item, "jpg");
            pManager.AddBooleanParameter("Run", "run", "Go ahead and download imagery from the Service", GH_ParamAccess.item, false);

        }

        protected override void RegisterOutputParams(GH_Component.GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Image", "Image", "File location of downloaded image", GH_ParamAccess.tree);
            pManager.AddCurveParameter("Image Frame", "imageFrame", "Bounding box of image for mapping to geometry", GH_ParamAccess.tree);
            pManager.AddTextParameter("REST Query", "RESTQuery", "Full text of REST query", GH_ParamAccess.tree);

        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            List<Curve> boundary = new List<Curve>();
            DA.GetDataList<Curve>("Boundary", boundary);

            int Res = -1;
            DA.GetData<int>("Resolution", ref Res);

            string folderPath = string.Empty;
            DA.GetData<string>(2, ref folderPath);
            // Files go in the RESTRaster subfolder of the shared Heron cache, or of the folder given (see HeronCache.cs).
            folderPath = HeronCache.Folder(folderPath, "RESTRaster", out string folderWarning);
            if (folderWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, folderWarning);

            string prefix = string.Empty;
            DA.GetData<string>("Prefix", ref prefix);

            string URL = string.Empty;
            DA.GetData<string>("REST URL", ref URL);
            if (URL.EndsWith(@"/")) { URL = URL + "export?"; }

            string imageType = string.Empty;
            DA.GetData<string>("Image Type", ref imageType);

            bool run = false;
            DA.GetData<bool>("Run", ref run);

            ///GDAL setup
            if (!Heron.GdalConfiguration.Configure(this)) return;

            ///Set transform from input spatial reference to Heron spatial reference
            ///TODO: verify the userSRS is valid
            OSGeo.OSR.SpatialReference heronSRS = new OSGeo.OSR.SpatialReference("");
            heronSRS.SetFromUserInput(HeronSRS.Instance.SRS);
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Heron's Spatial Spatial Reference System (SRS): " + HeronSRS.Instance.SRS);
            Message = SrsText.Label(heronSRS);
            string heronSrsForArcGis = SrsText.ForArcGis(heronSRS);

            if (ModelLocation.IsMissing(this)) return;
            ///Apply EAP to HeronSRS
            Transform userSRSToModelTransform = Heron.Convert.GetUserSRSToHeronSRSTransform(heronSRS);
            Transform heronToUserSRSTransform = Heron.Convert.GetHeronSRSToUserSRSTransform(heronSRS);


            GH_Structure<GH_String> mapList = new GH_Structure<GH_String>();
            GH_Structure<GH_String> mapquery = new GH_Structure<GH_String>();
            GH_Structure<GH_Rectangle> imgFrame = new GH_Structure<GH_Rectangle>();

            ///Reset lists for baking
            rects = new List<Rectangle3d>();
            bitmapPaths = new List<string>();

            FileInfo file = new FileInfo(folderPath);
            file.Directory.Create();

            string size = string.Empty;
            if (Res > 0)
            {
                size = "&size=" + Res + "%2C" + Res;
            }

            for (int i = 0; i < boundary.Count; i++)
            {

                GH_Path path = new GH_Path(i);

                ///Get image frame for given boundary
                BoundingBox imageBox = boundary[i].GetBoundingBox(false);
                imageBox.Transform(heronToUserSRSTransform);

                double proportion = imageBox.Diagonal.X / imageBox.Diagonal.Y;
                double askedWidth = proportion > 1 ? Res : Res * proportion;
                double askedHeight = proportion > 1 ? Res / proportion : Res;
                double width = askedWidth, height = askedHeight;

                string limitReason = null;
                size = "&size=" + width + "%2C" + height;

                ///Make sure to have a rect for output
                Rectangle3d rect = new Rectangle3d();

                ///Query the REST service
                string restquery = URL +
                  ///legacy method for creating bounding box string
                  "bbox=" + imageBox.Min.X + "%2C" + imageBox.Min.Y + "%2C" + imageBox.Max.X + "%2C" + imageBox.Max.Y +
                  "&bboxSR=" + heronSrsForArcGis +
                  size + //"&layers=&layerdefs=" +
                  "&imageSR=" + heronSrsForArcGis + //"&transparent=false&dpi=&time=&layerTimeOptions=" +
                  "&format=" + imageType;
                string restqueryJSON = restquery + "&f=json";
                string restqueryImage = restquery + "&f=image";

                mapquery.Append(new GH_String(restqueryImage), path);

                string imageTypeShort = imageType;

                if (run)
                {
                    ///Get extent of image from arcgis rest service as JSON
                    try
                    {
                        JObject jObj = ServiceAnswer(restqueryJSON);
                        ///No "href": the URL may be an image service's, which uses exportImage.  Not when the answer is a
                        ///"no image at this size", which is handled below
                        if (!jObj.ContainsKey("href") && !NoImageAtThisSize(jObj))
                        {
                            restqueryJSON = restqueryJSON.Replace("export?", "exportImage?");
                            restqueryImage = restqueryImage.Replace("export?", "exportImage?");
                            mapquery.RemovePath(path);
                            mapquery.Append(new GH_String(restqueryImage), path);
                            jObj = ServiceAnswer(restqueryJSON);
                        }

                        ///Issue #49: a service answers with no image (width 0), or an HTTP 500 error, when asked for finer imagery
                        ///than it has at this spot.  Then ask again for the finest image it can give
                        void AskAgain(double newWidth, double newHeight)
                        {
                            string oldSize = "&size=" + width + "%2C" + height;
                            width = newWidth; height = newHeight;
                            string newSize = "&size=" + width + "%2C" + height;
                            restqueryJSON = restqueryJSON.Replace(oldSize, newSize);
                            restqueryImage = restqueryImage.Replace(oldSize, newSize);
                            mapquery.RemovePath(path);
                            mapquery.Append(new GH_String(restqueryImage), path);
                            jObj = ServiceAnswer(restqueryJSON);
                        }

                        ///First from the service's tilemap, which says how fine its imagery is here (see RestRasterLimits.cs)
                        if (Res > 0 && NoImageAtThisSize(jObj))
                        {
                            var limit = RestRasterLimits.FinestSize(URL, imageBox, heronSRS, width, height);
                            if (limit.Reason != null && limit.Width >= 16 && limit.Height >= 16)
                            {
                                AskAgain(limit.Width, limit.Height);
                                limitReason = limit.Reason;
                            }
                        }

                        ///Then, for services without a tilemap, or if that still didn't work: 80% of the size, up to 8 times
                        for (int tries = 0; tries < 8 && Res > 0 && NoImageAtThisSize(jObj); tries++)
                        {
                            if (Math.Floor(width * 0.8) < 16 || Math.Floor(height * 0.8) < 16) break;
                            AskAgain(Math.Floor(width * 0.8), Math.Floor(height * 0.8));
                            limitReason = "the service had no image at the size asked for";
                        }

                        ///Still nothing: the size wasn't the reason, so don't say that a smaller image was downloaded
                        if (Res > 0 && NoImageAtThisSize(jObj))
                            throw jObj["error"] != null ? ErrorIn(jObj) : new WebServiceException("The service has no image for this boundary.", 200);

                        ///A size larger than the service's largest image: it gives its largest instead
                        double gotWidth = (double?)jObj["width"] ?? 0, gotHeight = (double?)jObj["height"] ?? 0;
                        if (limitReason == null && gotWidth > 0 && gotHeight > 0 && (gotWidth < Math.Floor(width) || gotHeight < Math.Floor(height)))
                        {
                            width = gotWidth; height = gotHeight;
                            limitReason = "the service's largest image is smaller than that";
                        }

                        ///Say so when the image is smaller than asked for
                        if (limitReason != null)
                        {
                            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"Boundary {i}: the service couldn't provide the resolution asked for " +
                                $"({Math.Round(askedWidth)} x {Math.Round(askedHeight)} pixels), because {limitReason}.  " +
                                $"Downloaded the finest image it has instead: {Math.Round(width)} x {Math.Round(height)} pixels.");
                        }

                        ///A service that can't use a system without a number should say so, but don't place its image if it just used another one
                        var gotSrs = jObj["extent"]?["spatialReference"];
                        if (!SrsText.HasArcGisNumber(heronSRS) && (jObj["error"] != null || (gotSrs != null && gotSrs["wkt"] == null && gotSrs["wkt2"] == null)))
                        {
                            throw new Exception("This service can't make images in " + SrsText.Label(heronSRS) + ", which has no EPSG number.  " +
                                "Try a system with one in Set SRS, such as UTM." + (jObj["error"] == null ? "" : "  " + jObj["error"]["message"]));
                        }

                        if (jObj["extent"] != null)
                        {
                            Point3d extMin = new Point3d((double)jObj["extent"]["xmin"], (double)jObj["extent"]["ymin"], 0);
                            Point3d extMax = new Point3d((double)jObj["extent"]["xmax"], (double)jObj["extent"]["ymax"], 0);
                            rect = new Rectangle3d(Plane.WorldXY, extMin, extMax);
                            rect.Transform(userSRSToModelTransform);
                        }

                        ///Download image from source
                        ///Catch if JSON query throws an error
                        string imageQueryJSON = "";
                        if (jObj["href"] != null)
                        {
                            imageQueryJSON = jObj["href"].ToString();
                        }

                        ///Clean up file name for png32 png16 png8 geotiff tiff

                        if (imageTypeShort.EndsWith("32")) { imageTypeShort = imageTypeShort.Remove(imageTypeShort.LastIndexOf("32")); }
                        if (imageTypeShort.EndsWith("16")) { imageTypeShort = imageTypeShort.Remove(imageTypeShort.LastIndexOf("16")); }
                        if (imageTypeShort.EndsWith("8")) { imageTypeShort = imageTypeShort.Remove(imageTypeShort.LastIndexOf("8")); }
                        if (imageTypeShort.EndsWith("geotiff", true, null))
                        {
                            imageTypeShort = imageTypeShort.Remove(imageTypeShort.LastIndexOf("geotiff"));
                            imageTypeShort = imageTypeShort + "tif";
                        }
                        if (imageTypeShort.EndsWith("tiff", true, null))
                        {
                            imageTypeShort = imageTypeShort.Remove(imageTypeShort.LastIndexOf("tiff"));
                            imageTypeShort = imageTypeShort + "tif";
                        }

                        ///If the image link from the JSON response doesn't work, fallback to the original image REST query
                        ///Replaces the WebClient process from original RESTRaster component with HttpWebResponse
                        string imageDownloaded = "";
                        string imageFile = Path.Combine(folderPath, prefix + "_" + i + "." + imageTypeShort);
                        ///Only a real image is kept.  GDAL can't tell for drawings such as svg and pdf, so those only must not be a web page or an error
                        Func<string, string> check = new[] { "jpg", "jpeg", "png", "tif", "gif", "bmp" }.Contains(imageTypeShort.ToLowerInvariant()) ? WebErrors.ImageProblem : WebErrors.AnyDataProblem;

                        if (!String.IsNullOrEmpty(imageQueryJSON))
                        {
                            imageDownloaded = Heron.Convert.DownloadHttpImage(imageQueryJSON, imageFile, check);
                            if (!String.IsNullOrEmpty(imageDownloaded))
                            {
                                imageDownloaded = Heron.Convert.DownloadHttpImage(restqueryImage, imageFile, check);
                            }
                        }
                        else
                        {
                            imageDownloaded = Heron.Convert.DownloadHttpImage(restqueryImage, imageFile, check);
                        }

                        if (!String.IsNullOrEmpty(imageDownloaded))
                        {
                            ///The service's answer to the first question often has the better explanation
                            throw jObj["error"] != null ? ErrorIn(jObj) : new WebServiceException(imageDownloaded, 200);
                        }

                    }
                    catch (Exception e)
                    {
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"Boundary {i}: the image couldn't be downloaded.  {e.Message}");
                        ///No path for this boundary, but keep its empty place.  Go on with the next one, unless the service can't be used at all
                        mapList.EnsurePath(path);
                        imgFrame.EnsurePath(path);
                        if (e is WebServiceException w && !w.ServiceIsDown) continue;
                        break;
                    }


                    var bitmapPath = Path.Combine(folderPath, prefix + "_" + i + "." + imageTypeShort);
                    mapList.Append(new GH_String(bitmapPath), path);

                    if (rect.IsValid)
                    {
                        imgFrame.Append(new GH_Rectangle(rect), path);
                        rects.Add(rect);
                        AddPreviewItem(bitmapPath, rect);
                        bitmapPaths.Add(bitmapPath);
                    }
                }
            }

            DA.SetDataTree(0, mapList);
            DA.SetDataTree(1, imgFrame);
            DA.SetDataTree(2, mapquery);

        }




        /// <summary>
        /// The service's answer to a query, as JSON text.  An HTTP 500 error comes back as the JSON error ArcGIS uses, so
        /// it can be handled like one: some services answer a size that is too fine with a 500 error (issue #49).
        /// </summary>
        private static JObject ServiceAnswer(string url)
        {
            try { return WebErrors.GetJson(url); }
            ///ArcGIS errors come back as JSON too.  Only a service that can't be reached, or sends something else, ends the request here
            catch (WebServiceException e) when (e.StatusCode != null)
            {
                return new JObject { ["error"] = new JObject { ["code"] = (int)e.StatusCode, ["message"] = e.Message } };
            }
        }

        /// <summary>The error in a service's answer.  ServiceAnswer has already put it in plain words.</summary>
        private static WebServiceException ErrorIn(JObject answer) => new WebServiceException((string)answer["error"]["message"], (int)answer["error"]["code"]);

        /// <summary>
        /// True when the service's answer means it has no image at the size asked for: an export answer with no image
        /// (width 0), or an HTTP 500 error from the service.
        /// </summary>
        private static bool NoImageAtThisSize(JObject answer)
        {
            if (answer == null) return false;
            if (answer["width"] != null && (double)answer["width"] == 0) return true;
            return (int?)answer["error"]?["code"] == 500;
        }

        private JObject rasterJson = JObject.Parse(Heron.Convert.GetEnpoints());

        /// <summary>
        /// Adds to the context menu an option to create a pre-populated list of common REST Raster sources
        /// </summary>
        /// <param name="menu"></param>
        /// https://discourse.mcneel.com/t/generated-valuelist-not-working/79406/6?u=hypar
        public override void AppendAdditionalMenuItems(ToolStripDropDown menu)
        {
            var rasterSourcesJson = rasterJson["REST Raster"].Select(x => x["source"]).Distinct();
            List<string> rasterSources = rasterSourcesJson.Values<string>().ToList();
            foreach (var src in rasterSourcesJson)
            {
                ToolStripMenuItem root = GH_DocumentObject.Menu_AppendItem(menu, "Create " + src.ToString() + " Source List", CreateRasterList);
                root.ToolTipText = "Click this to create a pre-populated list of some " + src.ToString() + " sources.";
                base.AppendAdditionalMenuItems(menu);
            }

            ToolStripMenuItem bakePreview = new ToolStripMenuItem("Bake Preview");
            bakePreview.ToolTipText = "Bake this component's preview image(s) to the current layer in Rhino.  A new material is created with each bake.";
            bakePreview.Click += BakePreview;
            menu.Items.Add(bakePreview);

            base.AppendAdditionalComponentMenuItems(menu);
        }

        /// <summary>
        /// Creates a value list pre-populated with possible accent colors and adds it to the Grasshopper Document, located near the component pivot.
        /// </summary>
        /// <param name="sender">The sender.</param>
        /// <param name="e">The <see cref="System.EventArgs"/> instance containing the event data.</param>
        private void CreateRasterList(object sender, System.EventArgs e)
        {
            string source = sender.ToString();
            source = source.Replace("Create ", "");
            source = source.Replace(" Source List", "");

            GH_DocumentIO docIO = new GH_DocumentIO();
            docIO.Document = new GH_Document();

            ///Initialize object
            GH_ValueList vl = new GH_ValueList();

            ///Clear default contents
            vl.ListItems.Clear();

            foreach (var service in rasterJson["REST Raster"])
            {
                if (service["source"].ToString() == source)
                {
                    GH_ValueListItem vi = new GH_ValueListItem(service["service"].ToString(), String.Format("\"{0}\"", service["url"].ToString()));
                    vl.ListItems.Add(vi);
                }
            }

            ///Set component nickname
            vl.NickName = source;

            ///Get active GH doc
            GH_Document doc = OnPingDocument();
            if (docIO.Document == null) return;

            ///Place the object
            docIO.Document.AddObject(vl, false, 1);

            ///Get the pivot of the "URL" param
            PointF currPivot = Params.Input[4].Attributes.Pivot;

            ///Set the pivot of the new object
            vl.Attributes.Pivot = new PointF(currPivot.X - 400, currPivot.Y - 11);

            docIO.Document.SelectAll();
            docIO.Document.ExpireSolution();
            docIO.Document.MutateAllIds();
            IEnumerable<IGH_DocumentObject> objs = docIO.Document.Objects;
            doc.DeselectAll();
            doc.UndoUtil.RecordAddObjectEvent("Create REST Raster Source List", objs);
            doc.MergeDocument(docIO.Document);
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

            for (int r = 0; r<rects.Count; r++)
            {
                ///Add a unique material to the document based on the preview bitmap
                string matName = "Heron_"+ Path.GetFileNameWithoutExtension(bitmapPaths[r]) + "_Preview";
                int increment = rhinoDoc.Materials.Where(s => s.Name.Contains(matName)).Count();
                matName = matName + "-" + increment;
                string previewPath = Path.Combine(Path.GetDirectoryName(bitmapPaths[r]),
                    Path.GetFileNameWithoutExtension(bitmapPaths[r]) + "_Preview-" + increment +
                    Path.GetExtension(bitmapPaths[r]));
                File.Copy(bitmapPaths[r], previewPath,true);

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
                return Properties.Resources.icon_get_rest_raster;
            }
        }

        public override Guid ComponentGuid
        {
            get { return new Guid("{4E3E3725-B8C0-4B2E-A488-DD19B213624E}"); }
        }
    }
}
