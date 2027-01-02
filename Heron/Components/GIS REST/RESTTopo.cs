using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Forms;

using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using GH_IO;
using GH_IO.Serialization;
using Rhino;
using Rhino.Geometry;

using Newtonsoft.Json.Linq;
using System.Threading.Tasks;
using System.Net.Http;

using OSGeo.OSR;
using OSGeo.OGR;
using Grasshopper.Kernel.Special;
using System.Drawing;

namespace Heron
{
    public class RESTTopo : HeronComponent
    {
        /// <summary>
        /// Initializes a new instance of the MyComponent1 class.
        /// </summary>
        public RESTTopo()
          : base("Get REST Topography", "RESTTopo",
              "Get STRM, ALOS, GMRT and USGS topographic data from web services.  " +
                "These services include global coverage from the " +
                "Shuttle Radar Topography Mission (SRTM GL3 90m and SRTM GL1 30m), " +
                "Advanced Land Observing Satellite (ALOS World 3D - 30m) and " +
                "Global Multi-Resolution Topography (GMRT including bathymetry) " +
                "and North American coverage from the U.S. Geological Survey 3D Elevation Program (USGS 3DEP). Sources are opentopography.org, gmrt.org and elevation.nationalmap.gov.  " +
                "Each file is marked with its service's vertical datum, so Import Topo can give its heights in the vertical datum set in Set SRS.  " +
                "USGS 3DEP files are labelled as WGS84 but are really in NAD83, the US datum, which is 1-2 m from WGS84.  " +
                "To line them up exactly with Google 3D Tiles, set Set SRS to a NAD83 system (such as EPSG:26910 in San Francisco).",
               "GIS REST")
        {
            downloads = new BackgroundDownloads(this, ShowProgress, DownloadsFinished);
        }

        /// <summary>
        /// Registers all the input parameters for this component.
        /// </summary>
        protected override void RegisterInputParams(GH_Component.GH_InputParamManager pManager)
        {
            pManager.AddCurveParameter("Boundary", "boundary", "Boundary curve(s) for imagery", GH_ParamAccess.list);
            pManager.AddTextParameter("Folder Path", "folderPath", "Parent folder for the files.  They go in its RESTTopo subfolder.  Default: HeronCache in the system temp folder.", GH_ParamAccess.item, HeronCache.Root);
            pManager.AddTextParameter("Prefix", "prefix", "Prefix for image file name", GH_ParamAccess.item);
            pManager.AddTextParameter("Custom URL", "customURL", "Optional input for a custom REST Topo URL.  Make sure to format the URL with bounding box corner placeholders {0} {1} {2} and {3} " +
                "where 0=western-most longitude, 1=southern-most latitude, 2=eastern-most longitude, 3=northern-most latitude.  " +
                "Create a sample REST Topo dropdown list from the menu for examples with other parameters included.  " +
                "This input will override the URL selected in the menu.", GH_ParamAccess.item);
            pManager.AddBooleanParameter("Run", "get", "Go ahead and download imagery from the service", GH_ParamAccess.item, false);

            pManager[2].Optional = true;
            pManager[3].Optional = true;

            Message = TopoSource;
        }

        /// <summary>
        /// Registers all the output parameters for this component.
        /// </summary>
        protected override void RegisterOutputParams(GH_Component.GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Topo File", "topoFile", "File location of downloaded topographic data in GeoTIFF format. To be used as input for the ImportTopo component.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Topo Query", "topoQuery", "Full text of REST query.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Attribution", "attribution", "Credit for the selected service's data, to show with the model or in drawings.", GH_ParamAccess.item);
        }

        /// <summary>
        /// This is the method that actually does the work.
        /// </summary>
        /// <param name="DA">The DA object is used to retrieve from inputs and store in outputs.</param>
        protected override void SolveInstance(IGH_DataAccess DA)
        {
            List<Curve> boundary = new List<Curve>();
            DA.GetDataList<Curve>(0, boundary);

            string folderPath = string.Empty;
            DA.GetData<string>(1, ref folderPath);
            // Files go in the RESTTopo subfolder of the shared Heron cache, or of the folder given (see HeronCache.cs).
            folderPath = HeronCache.Folder(folderPath, "RESTTopo", out string folderWarning);
            if (folderWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, folderWarning);

            string prefix = string.Empty;
            DA.GetData<string>(2, ref prefix);
            if (prefix == "")
            {
                prefix = topoSource;
            }

            string customURL = string.Empty;
            DA.GetData<string>(3, ref customURL);
            if (!string.IsNullOrEmpty(customURL))
            {
                topoURL = customURL;
                custom = true;
                Message = "Custom URL";
            }
            else
            {
                topoURL = JObject.Parse(topoSourceList)["REST Topo"].SelectToken("[?(@.service == '" + topoSource + "')].url").ToString();
            }

            bool run = false;
            DA.GetData<bool>(4, ref run);

            GH_Structure<GH_String> demList = new GH_Structure<GH_String>();
            GH_Structure<GH_String> demQuery = new GH_Structure<GH_String>();

            ///Load in key from secrets
            HeronConfig.LoadKeys();
            ///For troubleshooting
            //AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, HeronConfig.OpenTopographyAPIKey);

            ///GDAL setup
            if (!Heron.GdalConfiguration.Configure(this)) return;

            ///Set transform from input spatial reference to Heron spatial reference
            ///TODO: verify the userSRS is valid
            OSGeo.OSR.SpatialReference heronSRS = new OSGeo.OSR.SpatialReference("");
            heronSRS.SetFromUserInput(HeronSRS.Instance.SRS);
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Heron's Spatial Spatial Reference System (SRS): " + HeronSRS.Instance.SRS);
            ///ArcGIS services give the heights in the Heron SRS.  If it has no number, not every service knows it, so then ask in longitude
            ///and latitude, as for the other services.  Import Topo moves the heights to the Heron SRS
            bool askInHeronSrs = SrsText.HasArcGisNumber(heronSRS);

            if (ModelLocation.IsMissing(this)) return;
            ///Apply EAP to HeronSRS
            Transform userSRSToModelTransform = Heron.Convert.GetHeronSRSToUserSRSTransform(heronSRS);


            for (int i = 0; i < boundary.Count; i++)
            {

                GH_Path path = new GH_Path(i);

                //Get image frame for given boundary and  make sure it's valid
                if (!boundary[i].GetBoundingBox(true).IsValid)
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Boundary is not valid.");
                    return;
                }

                ///Offset boundary to ensure data from opentopography fully contains query boundary
                Curve orientedBoundary = boundary[i].ToNurbsCurve();
                if (orientedBoundary.ClosedCurveOrientation(Plane.WorldXY) == CurveOrientation.Clockwise) { orientedBoundary.Reverse(); }
                double offsetD = 200 * Rhino.RhinoMath.UnitScale(UnitSystem.Meters, Rhino.RhinoDoc.ActiveDoc.ModelUnitSystem);
                Curve offsetB = orientedBoundary.Offset(Plane.WorldXY, offsetD, 1, CurveOffsetCornerStyle.Sharp)[0];

                ///Get dem frame for given boundary
                Point3d min = offsetB.GetBoundingBox(true).Min;
                Point3d max = offsetB.GetBoundingBox(true).Max;

                double west = 0.0, south = 0.0, east = 0.0, north = 0.0;
                ///Query opentopography.org
                if (topoURL.Contains("arcgis") && askInHeronSrs)
                {
                    ///The box around all the corners, because with a turned north any of them can be the one farthest out
                    BoundingBox box = new BoundingBox(min, max);
                    box.Transform(userSRSToModelTransform);
                    west = box.Min.X;
                    south = box.Min.Y;
                    east = box.Max.X;
                    north = box.Max.Y;
                }
                else
                {
                    ///All around the box, as two corners aren't enough where the map grid is turned from true north
                    using var placement = new HeronPlacement();
                    (west, south, east, north) = placement.AreaToWgs(new Rectangle3d(Plane.WorldXY, min, max).ToPolyline());
                }


                string tQ = String.Format(topoURL, west, south, east, north);
                if (askInHeronSrs)
                {
                    tQ = tQ.Replace("bboxSR=4326", "bboxSR=" + SrsText.ForArcGis(heronSRS));
                    tQ = tQ.Replace("imageSR=4326", "imageSR=" + SrsText.ForArcGis(heronSRS));
                }

                if (topoURL.Contains("portal.opentopography.org"))
                {
                    demQuery.Append(new GH_String(tQ + "YourKeyHere"));
                    tQ = tQ + HeronConfig.OpenTopographyAPIKey;
                }
                else
                {
                    demQuery.Append(new GH_String(tQ), path);
                }

                string demFile = Path.Combine(folderPath, prefix + "_" + i + ".tif");

                if (run && !downloads.Done)
                {
                    Message = "Connecting with server...";
                    ///A web page or an error isn't kept as if it were terrain.  A custom service may send any kind of data
                    downloads.Start(tQ, demFile, string.IsNullOrEmpty(customURL) ? WebErrors.ImageProblem : WebErrors.AnyDataProblem);
                }

                if (downloads.Done && downloads.IsSaved(demFile))
                {
                    ///Write the service's vertical datum (such as NAVD88 for the USGS) into the file, so Import Topo can give its
                    ///heights in the datum set in Set SRS (see VerticalDatums.cs)
                    VerticalDatums.WriteToGeoTiff(demFile, VerticalDatums.ForTopoUrl(tQ));
                    demList.Append(new GH_String(demFile), path);
                }
            }
            
            ///Populate outputs
            DA.SetDataTree(0, demList);
            DA.SetDataTree(1, demQuery);
            DA.SetData(2, Attribution(topoURL));
        }

        /// <summary>
        /// The credit a service asks for, from its address: the providers' own wording where they give one (Copernicus,
        /// JAXA, GMRT), and the source with the distributor otherwise.  A custom URL gets a reminder to check its terms.
        /// </summary>
        internal static string Attribution(string url)
        {
            if (string.IsNullOrEmpty(url)) return "";
            string u = url.ToUpperInvariant();
            if (u.Contains("NATIONALMAP.GOV")) return "U.S. Geological Survey, 3D Elevation Program (3DEP)";
            if (u.Contains("GMRT.ORG")) return "Global Multi-Resolution Topography (GMRT) Synthesis, Ryan et al. 2009, gmrt.org";
            var m = System.Text.RegularExpressions.Regex.Match(url, @"demtype=([A-Za-z0-9_]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (u.Contains("OPENTOPOGRAPHY.ORG") && m.Success)
            {
                string dem = m.Groups[1].Value.ToUpperInvariant();
                const string ot = "; distributed by OpenTopography (opentopography.org)";
                if (dem.StartsWith("COP"))
                    return "Copernicus DEM: © DLR e.V. 2010-2014 and © Airbus Defence and Space GmbH 2014-2018, provided under COPERNICUS " +
                        "by the European Union and ESA; all rights reserved" + ot;
                if (dem.StartsWith("AW3D")) return "ALOS World 3D-30m (AW3D30), © JAXA" + ot;
                if (dem.StartsWith("SRTM15PLUS")) return "SRTM15+ V2.1, Tozer et al. 2019, Scripps Institution of Oceanography" + ot;
                if (dem.StartsWith("NASADEM")) return "NASADEM, NASA JPL" + ot;
                if (dem.StartsWith("SRTM")) return "Shuttle Radar Topography Mission (SRTM), NASA JPL" + ot;
                return "OpenTopography (opentopography.org)";
            }
            return "Custom service: check its terms for the credit it asks for.";
        }

        private readonly BackgroundDownloads downloads;
        private string lastProgress = String.Empty;
        public bool custom = false; 

        protected override void BeforeSolveInstance()
        {
            base.BeforeSolveInstance();
            downloads.BeforeSolution();
        }

        protected override void AfterSolveInstance()
        {
            downloads.AfterSolution();
            base.AfterSolveInstance();
        }

        private void ShowProgress(long received, long? total)
        {
            ///Steps of 10%, if the server says how large the file is
            string s = "Downloading file...";
            if (total > 0) { s = s + (received * 10 / total.Value * 10) + "%"; }
            if (lastProgress != s)
            {
                Message = s;
                Grasshopper.Instances.RedrawCanvas();
                lastProgress = s;
            }
        }

        private void DownloadsFinished()
        {
            Message = topoSource;
            lastProgress = String.Empty;
        }

        ////////////////////////////
        //Menu Items

        private bool IsServiceSelected(string serviceString)
        {
            return serviceString.Equals(topoSource);
        }

        private JObject topoJson = JObject.Parse(Heron.Convert.GetEnpoints());

        public override void AppendAdditionalMenuItems(ToolStripDropDown menu)
        {
            ToolStripMenuItem root = GH_DocumentObject.Menu_AppendItem(menu, "Create a REST Topo Source List", CreateTopoList);
            root.ToolTipText = "Click this to create a pre-populated list of some REST Topo sources.";
            base.AppendAdditionalMenuItems(menu);
        }

        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            if (topoSourceList == "")
            {
                topoSourceList = Convert.GetEnpoints();
            }

            foreach (var service in topoJson["REST Topo"])
            {
                string sName = service["service"].ToString();

                ToolStripMenuItem serviceName = new ToolStripMenuItem(sName);
                serviceName.Tag = sName;
                serviceName.Checked = IsServiceSelected(sName);
                serviceName.ToolTipText = service["description"].ToString();
                serviceName.Click += ServiceItemOnClick;

                menu.Items.Add(serviceName);
            }

            ///The vertical datum of the service's heights (NAVD88 for the USGS, EGM96 for SRTM...), if known
            int datum = VerticalDatums.ForTopoUrl(topoURL);
            Menu_AppendSeparator(menu);
            ToolStripMenuItem datumItem = Menu_AppendItem(menu, "Set Heron vertical datum to this data's" + (datum > 0 ? " (" + VerticalDatums.ShortName(datum) + ")" : ""),
                (s, e) => SetSRS.SetFromData(this, null, datum, true), datum > 0);
            datumItem.ToolTipText = "Sets the vertical datum in the Heron SRS to the one this service's heights are in, keeping the horizontal SRS, so the other Heron components match it.  " +
                "Any Set SRS component on the canvas is updated too.";

            base.AppendAdditionalComponentMenuItems(menu);

        }

        private void ServiceItemOnClick(object sender, EventArgs e)
        {
            ToolStripMenuItem item = sender as ToolStripMenuItem;
            if (item == null)
                return;

            string code = (string)item.Tag;
            if (IsServiceSelected(code))
                return;

            RecordUndoEvent("TopoSource");

            topoSource = code;
            topoURL = JObject.Parse(topoSourceList)["REST Topo"].SelectToken("[?(@.service == '" + topoSource + "')].url").ToString();

            if (!custom)
            {
                Message = topoSource;
            }

            ExpireSolution(true);
        }

        /// <summary>
        /// Creates a value list pre-populated with possible accent colors and adds it to the Grasshopper Document, located near the component pivot.
        /// </summary>
        /// <param name="sender">The sender.</param>
        /// <param name="e">The <see cref="System.EventArgs"/> instance containing the event data.</param>
        private void CreateTopoList(object sender, System.EventArgs e)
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

            foreach (var service in topoJson["REST Topo"])
            {
                //if (service["source"].ToString() == source)
                //{
                    GH_ValueListItem vi = new GH_ValueListItem(service["service"].ToString(), String.Format("\"{0}\"", service["url"].ToString()));
                    vl.ListItems.Add(vi);
                //}
            }

            ///Set component nickname
            vl.NickName = source;

            ///Get active GH doc
            GH_Document doc = OnPingDocument();
            if (docIO.Document == null) return;

            ///Place the object
            docIO.Document.AddObject(vl, false, 1);

            ///Get the pivot of the "URL" param
            PointF currPivot = Params.Input[3].Attributes.Pivot;

            ///Set the pivot of the new object
            vl.Attributes.Pivot = new PointF(currPivot.X - 500, currPivot.Y - 11);

            docIO.Document.SelectAll();
            docIO.Document.ExpireSolution();
            docIO.Document.MutateAllIds();
            IEnumerable<IGH_DocumentObject> objs = docIO.Document.Objects;
            doc.DeselectAll();
            doc.UndoUtil.RecordAddObjectEvent("Create REST Raster Source List", objs);
            doc.MergeDocument(docIO.Document);
        }


        ///////////////////////////

        ///////////////////////////
        //Stick Parameters

        private string topoSourceList = Convert.GetEnpoints();
        private string topoSource = JObject.Parse(Convert.GetEnpoints())["REST Topo"][0]["service"].ToString();
        private string topoURL;
        
        public string TopoSourceList
        {
            get { return topoSourceList; }
            set { topoSourceList = value; }
        }

        public string TopoSource
        {
            get { return topoSource; }
            set
            {
                topoSource = value;
                Message = topoSource;
            }
        }

        public string TopoURL
        {
            get { return topoURL; }
            set { topoURL = value; }
        }

        public override bool Write(GH_IO.Serialization.GH_IWriter writer)
        {
            writer.SetString("TopoSource", TopoSource);
            return base.Write(writer);
        }

        public override bool Read(GH_IO.Serialization.GH_IReader reader)
        {
            TopoSource = reader.GetString("TopoSource");
            return base.Read(reader);
        }


        ///////////////////////////

        /// <summary>
        /// Provides an Icon for the component.
        /// </summary>
        protected override System.Drawing.Bitmap Icon
        {
            get
            {
                return Properties.Resources.icon_get_rest_topography;
            }
        }

        /// <summary>
        /// Gets the unique ID for this component. Do not change this ID after release.
        /// </summary>
        public override Guid ComponentGuid
        {
            get { return new Guid("7E70931E-7CC5-4B4C-B2A3-B9B0E55541FD"); }
        }
    }
}