using Grasshopper.GUI;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;
using Newtonsoft.Json.Linq;
using Rhino.Geometry;
using Heron.Osm;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace Heron
{
    public class RESTOSM : HeronComponent, IUsesHeronSrs
    {
        /// <summary>
        /// Initializes a new instance of the MyComponent1 class.
        /// </summary>
        public RESTOSM()
          : base("Get REST OSM", "OSMRest",
              "Get an OSM vector file within a boundary from web services such as the Overpass API.  " +
              "Use it for the buildings, roads, parks and water of a site model, then Import OSM to bring them in.  " +
                "Use a search term to filter results and increase speed. ",
               "GIS REST")
        {
            downloads = new BackgroundDownloads(this, ShowProgress, DownloadsFinished);
        }

        /// <summary>
        /// Registers all the input parameters for this component.
        /// </summary>
        protected override void RegisterInputParams(GH_Component.GH_InputParamManager pManager)
        {
            pManager.AddCurveParameter("Boundary", "boundary", "Boundary curve(s) for data", GH_ParamAccess.item);
            pManager.AddTextParameter("Folder Path", "folderPath", "Parent folder for the files.  They go in its RESTOSM subfolder.  Default: HeronCache in the system temp folder.", GH_ParamAccess.item, HeronCache.Root);
            UseService(null); ///the first in the list
            pManager.AddTextParameter("Prefix", "prefix", "Prefix for OSM vector file name", GH_ParamAccess.item, OSMSource);
            pManager.AddTextParameter("Search Term", "searchTerm", "A field (tag) to search for, such as highway, or a field and a value, such as leisure=park.  The term building also brings the detailed parts of buildings.  For anything more, use the input Overpass Query Language API.", GH_ParamAccess.item);
            pManager.AddTextParameter("Overpass Query Language API", "overpassQL", "Query string for the Overpass API.  " +
                "Write ({{bbox}}) where the boundary goes, as on the overpass turbo website.  Queries copied from there work too.  " +
                "The right-click menu has examples.  See https://wiki.openstreetmap.org/wiki/Overpass_API/Language_Guide", GH_ParamAccess.item);
            pManager.AddBooleanParameter("Run", "get", "Go ahead and download OSM vector files from the service", GH_ParamAccess.item, false);

            pManager[0].Optional = true;
            pManager[2].Optional = true;
            pManager[3].Optional = true;
            pManager[4].Optional = true;

        }

        /// <summary>
        /// Registers all the output parameters for this component.
        /// </summary>
        protected override void RegisterOutputParams(GH_Component.GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("OSM File", "osmFile", "Path of the downloaded OpenStreetMap file.  Connect it to the OSM Data Location input of Import OSM.", GH_ParamAccess.item);
            pManager.AddTextParameter("OSM Query", "osmQuery", "Full text of REST query.", GH_ParamAccess.item);
        }

        /// <summary>
        /// This is the method that actually does the work.
        /// </summary>
        /// <param name="DA">The DA object is used to retrieve from inputs and store in outputs.</param>
        protected override void SolveInstance(IGH_DataAccess DA)
        {
            Curve boundary = null;
            DA.GetData<Curve>(0, ref boundary);

            string folderPath = string.Empty;
            DA.GetData<string>(1, ref folderPath);
            // Files go in the RESTOSM subfolder of the shared Heron cache, or of the folder given (see HeronCache.cs).
            folderPath = HeronCache.Folder(folderPath, "RESTOSM", out string folderWarning);
            if (folderWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, folderWarning);

            string prefix = string.Empty;
            DA.GetData<string>(2, ref prefix);
            if (prefix == "")
            {
                prefix = osmSource;
            }

            string searchTerm = string.Empty;
            DA.GetData<string>(3, ref searchTerm);

            string overpassQL = string.Empty;
            DA.GetData<string>(4, ref overpassQL);

            bool run = false;
            DA.GetData<bool>("Run", ref run);

            ///The area to search, in degrees
            GeoBox? box = null;
            if (boundary != null)
            {
                /// Check boundary to make sure it's valid
                if (!boundary.GetBoundingBox(true).IsValid)
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Boundary is not valid.");
                    return;
                }
                box = SearchBox(boundary);
                if (box == null) return;
            }

            ///What to send
            if (String.IsNullOrWhiteSpace(overpassQL))
            {
                if (box == null)
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Connect a Boundary, or a query that says where to look.");
                    return;
                }
                overpassQL = SearchQuery(searchTerm);
                if (IsBuilding(searchTerm))
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "The search for building also asks for the detailed parts of buildings, building:part.");
            }
            OverpassQuery ready = OverpassQuery.Prepare(overpassQL, box);
            foreach (string remark in ready.Remarks) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, remark);
            foreach (string warning in ready.Warnings) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, warning);
            if (ready.Problem != null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, ready.Problem);
                return;
            }
            ///The query goes out as a filled-in form, because a web address can't have characters such as & or + in it as they are.
            ///The output has it as an address all the same, to look at or to open in a browser.
            string form = "data=" + Uri.EscapeDataString(ready.Text);
            string query = osmURL + "?data=" + ForAddress(ready.Text);
            DA.SetData(1, query);

            string osmFile = Path.Combine(folderPath, prefix + ".osm");
            if (!files.Add(osmFile))
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "More than one search writes to " + Path.GetFileName(osmFile) + ", so only one of them is kept.  Give each its own prefix.");

            if (run && !downloads.Done)
            {
                Message = "Connecting with server...";
                notes.TryRemove(osmFile, out _);
                downloads.Start(osmURL, osmFile, file =>
                {
                    string problem = OverpassAnswer.Problem(file, out string note);
                    if (problem == null && note != null) notes[osmFile] = note;
                    return problem;
                },
                new HeronHttp.Extras
                {
                    Form = form,
                    Explain = OverpassAnswer.Refused,
                    StatusPage = osmURL.EndsWith("/interpreter") ? osmURL.Substring(0, osmURL.Length - "interpreter".Length) + "status" : null,
                    ReadStatusPage = OverpassAnswer.WaitFromStatus,
                    Waiting = seconds => downloads.Show(() =>
                    {
                        Message = "Server is busy, one more try in " + seconds + " s";
                        Grasshopper.Instances.RedrawCanvas();
                    })
                });
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "User-Agent: " + HeronHttp.UserAgent);
            }

            ///Populate outputs
            if (downloads.Done && downloads.IsSaved(osmFile))
            {
                DA.SetData(0, osmFile);
                if (notes.TryGetValue(osmFile, out string found)) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, found);
            }
        }

        /// <summary>
        /// The box in degrees that holds the whole boundary, or null if Heron can't place it (with a message).  Straight lines in the model are a
        /// little bent in degrees, so this looks at points all along the edges and not only at two corners, which missed a strip at the sides.
        /// </summary>
        private GeoBox? SearchBox(Curve boundary)
        {
            ///GDAL setup
            if (!Heron.GdalConfiguration.Configure(this)) return null;

            ///Set transform from input spatial reference to Heron spatial reference
            OSGeo.OSR.SpatialReference heronSRS = new OSGeo.OSR.SpatialReference("");
            heronSRS.SetFromUserInput(HeronSRS.Instance.SRS);
            OSGeo.OSR.SpatialReference osmSRS = new OSGeo.OSR.SpatialReference("");
            osmSRS.SetFromUserInput("WGS84");
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Heron's Spatial Spatial Reference System (SRS): " + HeronSRS.Instance.SRS);

            if (ModelLocation.IsMissing(this)) return null;
            ///Apply EAP to HeronSRS
            Transform heronToUserSRSTransform = Heron.Convert.GetHeronSRSToUserSRSTransform(heronSRS);

            ///Set transforms between source and HeronSRS
            OSGeo.OSR.CoordinateTransformation revTransform = new OSGeo.OSR.CoordinateTransformation(heronSRS, osmSRS);

            BoundingBox model = boundary.GetBoundingBox(true);
            BoundingBox degrees = BoundingBox.Empty;
            const int Steps = 16;
            for (int i = 0; i <= Steps; i++)
            {
                double x = model.Min.X + (model.Max.X - model.Min.X) * i / Steps, y = model.Min.Y + (model.Max.Y - model.Min.Y) * i / Steps;
                foreach (Point3d place in new[] { new Point3d(x, model.Min.Y, model.Min.Z), new Point3d(x, model.Max.Y, model.Min.Z), new Point3d(model.Min.X, y, model.Min.Z), new Point3d(model.Max.X, y, model.Min.Z) })
                {
                    Point3d point = place;
                    point.Transform(heronToUserSRSTransform);
                    degrees.Union(Heron.Convert.OSRTransformPoint3dToPoint3d(point, revTransform));
                }
            }
            return new GeoBox(degrees.Min.Y, degrees.Min.X, degrees.Max.Y, degrees.Max.X);
        }

        /// <summary>True for the key building alone, also in quotes.  A search with a value, such as building=church, stays exactly as it was typed.</summary>
        private static bool IsBuilding(string searchTerm) => searchTerm != null && searchTerm.Trim().Trim('"', '\'').Trim() == "building";

        /// <summary>
        /// The query for a search without one of your own: every point, line and group in the boundary, or only those with the search term,
        /// together with the points they are made of.
        /// </summary>
        private string SearchQuery(string searchTerm)
        {
            ///OpenStreetMap keeps the parts of a building, such as the upper floors of a tower, under a key of their own.  Whoever asks for buildings
            ///wants them too.  The last search is for the groups that say which parts belong together.  This is the same as the example query for buildings.
            if (IsBuilding(searchTerm))
                return "[out:xml][timeout:" + timeout + "];(nwr[\"building\"]({{bbox}});nwr[\"building:part\"]({{bbox}}););(._;rel(bw)[\"type\"=\"building\"];);(._;>;);out;";
            string filter = String.IsNullOrWhiteSpace(searchTerm) ? "" : "[" + searchTerm.Trim() + "]";
            return "[out:xml][timeout:" + timeout + "][bbox:{{bbox}}];(node" + filter + ";way" + filter + ";relation" + filter + ";);(._;>;);out;";
        }

        /// <summary>The query as part of a web address that still is easy to read: only what would break the address is written as a code.</summary>
        private static string ForAddress(string text) =>
            text.Replace("%", "%25").Replace("&", "%26").Replace("+", "%2B").Replace("#", "%23").Replace("\r", "").Replace("\n", "%0A");

        ///Notes about files that arrived whole but have nothing to draw.  Written while a download is checked, so not on the UI thread
        private readonly ConcurrentDictionary<string, string> notes = new ConcurrentDictionary<string, string>();
        ///The files of this solution, to notice two searches that write to the same one
        private readonly HashSet<string> files = new HashSet<string>();

        private readonly BackgroundDownloads downloads;
        private string lastSize = String.Empty;

        protected override void BeforeSolveInstance()
        {
            base.BeforeSolveInstance();
            downloads.BeforeSolution();
            files.Clear();
        }

        protected override void AfterSolveInstance()
        {
            downloads.AfterSolution();
            base.AfterSolveInstance();
        }

        private void ShowProgress(long received, long? total)
        {
            string s = ConvertSize.ToSize(received, ConvertSize.SizeUnits.MB);
            if (lastSize != s)
            {
                Message = "Downloading file (" + s + " MB)";
                Grasshopper.Instances.RedrawCanvas();
                lastSize = s;
            }
        }

        private void DownloadsFinished()
        {
            Message = OSMSource;
            lastSize = String.Empty;
        }

        ////////////////////////////
        //Menu Items

        private bool IsServiceSelected(string serviceString)
        {
            return serviceString.Equals(osmSource);
        }


        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            ToolStripMenuItem root = new ToolStripMenuItem("Pick OSM vector service");

            foreach (var service in Services)
            {
                string sName = service["service"].ToString();

                ToolStripMenuItem serviceName = new ToolStripMenuItem(sName);
                serviceName.Tag = sName;
                serviceName.Checked = IsServiceSelected(sName);
                serviceName.ToolTipText = service["description"].ToString();
                serviceName.Click += ServiceItemOnClick;

                root.DropDownItems.Add(serviceName);
            }

            menu.Items.Add(root);

            ToolStripMenuItem tOut = new ToolStripMenuItem("Set Timeout (in seconds)");
            GH_DocumentObject.Menu_AppendTextItem(tOut.DropDown, timeout.ToString(), 
                new GH_MenuTextBox.KeyDownEventHandler(this.Menu_TimeoutValueKeyDown), 
                new GH_MenuTextBox.TextChangedEventHandler(this.Menu_TimeoutValueTextChanged), true, 200, true);

            menu.Items.Add(tOut);

            ToolStripMenuItem examples = new ToolStripMenuItem("Example queries");
            foreach (var (name, query) in OverpassExamples.All)
            {
                ToolStripMenuItem example = new ToolStripMenuItem(name);
                example.ToolTipText = "Places a panel with this query and explains each line.  It is connected if the overpassQL input is still free.";
                example.Click += (s, e) => PlaceExample(name, query);
                examples.DropDownItems.Add(example);
            }
            menu.Items.Add(examples);

            base.AppendAdditionalComponentMenuItems(menu);

        }

        /// <summary>Puts a panel with a query to the left of the component, and connects it if nothing is connected yet.</summary>
        private void PlaceExample(string name, string query)
        {
            GH_Document document = OnPingDocument();
            if (document == null) return;
            IGH_Param input = Params.Input[4];

            var panel = new GH_Panel { NickName = name, UserText = query };
            panel.CreateAttributes();
            panel.Properties.Multiline = true; // the whole text is one query, not one for each line
            float width = 420, height = 40 + 14 * query.Split('\n').Length;
            panel.Attributes.Bounds = new RectangleF(0, 0, width, height);
            panel.Attributes.Pivot = new PointF(Attributes.Bounds.Left - width - 60, input.Attributes.Bounds.Top - height / 2);

            document.AddObject(panel, false);
            var undo = document.UndoUtil.CreateAddObjectEvent("Example query", panel);
            if (input.SourceCount == 0)
            {
                ///One undo for both the panel and its wire
                foreach (var step in document.UndoUtil.CreateWireEvent("Example query", input).Actions) undo.AddAction(step);
                input.AddSource(panel);
            }
            document.UndoServer.PushUndoRecord(undo);
            ExpireSolution(true);
        }

        ///Menu interaction for a text field from Grasshopper.Kernel.Parameters.Param_Interval in Grasshopper.dll
        private void Menu_TimeoutValueTextChanged(GH_MenuTextBox sender, string text)
        {
            if (text.Length == 0)
            {
                sender.TextBoxItem.ForeColor = SystemColors.WindowText;
                return;
            }
            
            if (Int32.TryParse(text, out int t)) 
            {
                sender.TextBoxItem.ForeColor = SystemColors.WindowText;
                return;
            }
            sender.TextBoxItem.ForeColor = Color.Red;
        }

        private void Menu_TimeoutValueKeyDown(GH_MenuTextBox sender, KeyEventArgs e)
        {
            Keys keyCode = e.KeyCode;
            if (keyCode == Keys.Return)
            {
                e.Handled = true;
                string text = sender.Text;
                if (text.Length > 0)
                {
                    if (Int32.TryParse(text, out int t))
                    {
                        timeout = t;
                    }
                }
                base.OnObjectChanged(GH_ObjectEventType.PersistentData);
                if (Control.ModifierKeys == Keys.Shift || Control.ModifierKeys == Keys.Control)
                {
                    sender.CloseEntireMenuStructure();
                }
                this.ExpireSolution(true);
                return;
            }
            if (keyCode != Keys.Escape)
            {
                return;
            }
            sender.CloseEntireMenuStructure();
        }

        private void ServiceItemOnClick(object sender, EventArgs e)
        {
            ToolStripMenuItem item = sender as ToolStripMenuItem;
            if (item == null)
                return;

            string code = (string)item.Tag;
            if (IsServiceSelected(code))
                return;

            RecordUndoEvent("OSM service");
            UseService(code);

            ExpireSolution(true);
        }


        ///////////////////////////

        ///////////////////////////
        //Sticky Parameters

        ///The Overpass servers Heron offers, from HeronServiceEndpoints.json on GitHub, or from the copy inside Heron if that has none.
        ///The first one is the default.
        private static JArray Services
        {
            get
            {
                if (JObject.Parse(Convert.GetEnpoints())["OSM Overpass"] is JArray online && online.Count > 0) return online;
                using (var copy = new StreamReader(new MemoryStream(Properties.Resources.HeronServiceEndpoints)))
                    return (JArray)JObject.Parse(copy.ReadToEnd())["OSM Overpass"];
            }
        }

        private string osmSource;
        private string osmURL;
        private int timeout = 60; ///timeout in seconds

        /// <summary>Uses a service from the list, or the first one if there is none with this name.  So the label always names the server that is really used.</summary>
        private void UseService(string name)
        {
            JArray services = Services;
            JToken service = services.FirstOrDefault(s => (string)s["service"] == name) ?? services[0];
            osmSource = service["service"].ToString();
            osmURL = service["url"].ToString();
            Message = osmSource;
        }

        public string OSMSource
        {
            get { return osmSource; }
        }

        public string OSMURL
        {
            get { return osmURL; }
            set { osmURL = value; }
        }

        public int Timeout
        {
            get { return timeout; }
            set
            {
                timeout = value;
            }
        }

        public override bool Write(GH_IO.Serialization.GH_IWriter writer)
        {
            writer.SetString("OSMService", OSMSource);
            writer.SetInt32("Timeout", Timeout);
            return base.Write(writer);
        }

        public override bool Read(GH_IO.Serialization.GH_IReader reader)
        {
            string saved = null;
            if (reader.TryGetString("OSMService", ref saved)) UseService(saved);
            int seconds = timeout;
            if (reader.TryGetInt32("Timeout", ref seconds)) Timeout = seconds;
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
                //You can add image files to your project resources and access them like this:
                // return Resources.IconForThisComponent;
                return Properties.Resources.icon_get_rest_osm;
            }
        }

        /// <summary>
        /// Gets the unique ID for this component. Do not change this ID after release.
        /// </summary>
        public override Guid ComponentGuid
        {
            get { return new Guid("D4A7F1C3-5E28-4B96-8F0D-63B1C92E7A45"); }
        }
    }
}