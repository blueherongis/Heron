using Grasshopper.GUI;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Attributes;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace Heron
{
    public class SetSRS : GH_Component
    {
        /// <summary>
        /// Initializes a new instance of the SetSRS class.
        /// </summary>
        public SetSRS()
          : base("Set Spatial Reference System", "SRS",
              "Set the spatial reference system to be used by Heron SRS-enabled components.   Heron defaults to 'WGS84'.  " +
              "Click the 'Update' button or recompute the Grasshopper definition to ensure Heron SRS-enabled components are updated.", "Heron",
              "GIS Tools")
        {
        }

        /// <summary>
        /// Registers all the input parameters for this component.
        /// </summary>
        protected override void RegisterInputParams(GH_Component.GH_InputParamManager pManager)
        {
            pManager.AddTextParameter("SRS", "SRS", "A string describing the SRS for use with Heron SRS-enabled components.  " +
                "This can be a well-known SRS such as 'WGS84' " +
                "or an EPSG code such as 'EPSG:4326 or be in WKT format.  " +
                "To choose the vertical datum Heron gives heights in, add a '+' and its name or EPSG code: 'EPSG:26910+NAVD88' (or '+5703') gives NAVD88 heights (the US heights used by USGS data).  " +
                "Other countries' vertical datums work too, such as '+AHD' (Australia), '+ODN' (Great Britain) or '+DHHN2016' (Germany), where PROJ has a grid for them.  " +
                "'+Ellipsoid' (or '+4979') gives heights above the WGS84 ellipsoid, as GPS gives them (no sea level), " +
                "and no '+' (or '+3855') gives EGM2008 heights (worldwide sea level, the default).  Google 3D Tiles, Cesium Topography, Cesium Point Cloud " +
                "and Import 3DEP Point Cloud follow this.", GH_ParamAccess.item);
            pManager.AddBooleanParameter("Update", "Update", "Set to true to recompute Heron SRS-enabled components.  " +
                "Use with a button type boolean toggle only.", GH_ParamAccess.item, false);
            pManager[0].Optional = true;
            Message = HeronSRS.Instance.Text;
        }

        /// <summary>
        /// Registers all the output parameters for this component.
        /// </summary>
        protected override void RegisterOutputParams(GH_Component.GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Well Known Text", "WKT", "Well Know Text (WKT) of the SRS which has been set for Heron components.", GH_ParamAccess.item);
        }

        /// <summary>
        /// This is the method that actually does the work.
        /// </summary>
        /// <param name="DA">The DA object is used to retrieve from inputs and store in outputs.</param>
        protected override void SolveInstance(IGH_DataAccess DA)
        {
            ///GDAL setup
            if (!Heron.GdalConfiguration.Configure(this)) return;
            OSGeo.OGR.Ogr.RegisterAll();


            string heronSRSstring = HeronSRS.Instance.Text;
            DA.GetData(0, ref heronSRSstring);
            ///Say that the SRS was set from another component, as long as the input still holds what it was given
            if (_setFromNote != null)
            {
                if (heronSRSstring == _setFromText) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, _setFromNote);
                else _setFromNote = _setFromText = null;
            }
            ///The text may end with a vertical datum, as in "EPSG:26910+5703": the horizontal part is checked and kept as the SRS,
            ///and the vertical part only says which heights to give back (see VerticalDatums.cs)
            HeronSRS.Split(heronSRSstring, out string horizontal, out int vertical);
            if (!VerticalDatums.IsSupported(vertical))
            {
                string given = heronSRSstring.Substring(heronSRSstring.LastIndexOf('+')).Trim();
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, given + " isn't a vertical datum PROJ knows.  Use the name or EPSG code of a vertical datum, such as +NAVD88 or +5703 (US), +AHD or +5711 (Australia) " +
                    "or +ODN or +5701 (Great Britain), +Ellipsoid or +4979 for heights above the WGS84 ellipsoid, or no '+' for EGM2008 (the default).");
                return;
            }
            ///The same setting written the same way every time, such as "EPSG:26910+5703", to tell whether it changed
            string normalized = vertical == VerticalDatums.Egm2008 ? horizontal : horizontal + "+" + vertical;

            bool update = false;
            DA.GetData(1, ref update);

            if (!String.IsNullOrEmpty(horizontal))
            {
                OSGeo.OSR.SpatialReference heronSRS = new OSGeo.OSR.SpatialReference("");
                heronSRS.SetFromUserInput(horizontal);
                heronSRS.ExportToPrettyWkt(out string wkt, 0);

                try
                {
                    Message = SrsText.Label(heronSRS) + (vertical == VerticalDatums.Egm2008 ? "" : " + " + VerticalDatums.Name(vertical));
                }
                catch
                {
                }

                if (heronSRS.Validate() == 1  || string.IsNullOrEmpty(wkt))
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Invalid SRS.");
                    return;
                }

                else
                {
                    if (string.Equals(HeronSRS.Instance.Text, normalized))
                    {
                        ///This location of update allows for only the button type of boolean toggle
                        ///https://discourse.mcneel.com/t/recompute-button/82094/8
                        if (update)
                        {
                            this.OnPingDocument().ScheduleSolution(500, UpdateHeronComponents);
                        }
                        DA.SetData(0, wkt);                    
                        return;
                    }
                    
                    HeronSRS.Instance.SRS = horizontal;
                    HeronSRS.Instance.VerticalDatum = vertical;
                    // A new SRS with Update on: recompute the components that use the SRS straight away, so they don't
                    // keep results made with the old one.
                    if (update) this.OnPingDocument().ScheduleSolution(500, UpdateHeronComponents);
                    DA.SetData(0, wkt);                    
                }
            }
            else
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Please enter a valid string.");
            }


        }

        /// <summary>
        /// A note saying the SRS was set from another component's right-click menu, shown as a remark while the SRS input still
        /// holds the text it was given (SetFromText).  Saved with the definition.
        /// </summary>
        private string _setFromNote, _setFromText;

        public override bool Write(GH_IO.Serialization.GH_IWriter writer)
        {
            if (_setFromNote != null) { writer.SetString("SetFromNote", _setFromNote); writer.SetString("SetFromText", _setFromText); }
            return base.Write(writer);
        }

        public override bool Read(GH_IO.Serialization.GH_IReader reader)
        {
            if (reader.ItemExists("SetFromNote")) { _setFromNote = reader.GetString("SetFromNote"); _setFromText = reader.GetString("SetFromText"); }
            return base.Read(reader);
        }

        /// <summary>
        /// Sets the Heron SRS from a component's data, for the "Set Heron SRS to this data's SRS" item in its right-click menu.
        /// srsWkt is the data's coordinate system; its vertical datum is used too if it names one (otherwise the current one is
        /// kept).  With verticalOnly, only the vertical datum changes.  Every Set SRS component on the canvas is given the new
        /// text, with any wire into its SRS input disconnected (it would put the old SRS back), and a note saying why.
        /// </summary>
        internal static void SetFromData(GH_Component source, string srsWkt, int vertical, bool verticalOnly)
        {
            string horizontal = HeronSRS.Instance.SRS;
            if (!verticalOnly)
            {
                if (!GdalConfiguration.Configure(source)) return;
                using (var srs = new OSGeo.OSR.SpatialReference(""))
                {
                    if (string.IsNullOrEmpty(srsWkt) || srs.SetFromUserInput(srsWkt) != 0)
                    {
                        System.Windows.Forms.MessageBox.Show("This component's data has no spatial reference system to set the Heron SRS from.", "Heron");
                        return;
                    }
                    int fromFile = VerticalDatums.FromSrs(srs, out _);
                    if (fromFile != 0) vertical = fromFile;
                    ///The horizontal part on its own: without the vertical datum, and EPSG:4979 (3D) becomes EPSG:4326
                    if (srs.IsCompound() == 1) srs.StripVertical();
                    if (srs.GetAuthorityCode(null) == "4979") srs.ImportFromEPSG(4326);
                    string code = srs.GetAuthorityCode(null);
                    if (srs.GetAuthorityName(null) == "EPSG" && !string.IsNullOrEmpty(code)) horizontal = "EPSG:" + code;
                    else { srs.ExportToWkt(out string wkt, null); horizontal = wkt; }
                }
            }
            if (vertical == 0) vertical = HeronSRS.Instance.VerticalDatum;
            string text = vertical == VerticalDatums.Egm2008 ? horizontal : horizontal + "+" + VerticalDatums.ShortName(vertical);

            HeronSRS.Instance.SRS = horizontal;
            HeronSRS.Instance.VerticalDatum = vertical;
            var doc = source.OnPingDocument();
            if (doc == null) return;
            foreach (var setter in doc.Objects.OfType<SetSRS>())
            {
                var input = setter.Params.Input[0];
                input.RecordUndoEvent("Set SRS from " + source.NickName);
                bool wired = input.SourceCount > 0;
                input.RemoveAllSources();
                input.ClearData();
                if (input is Grasshopper.Kernel.Parameters.Param_String strings)
                {
                    strings.PersistentData.Clear();
                    strings.PersistentData.Append(new Grasshopper.Kernel.Types.GH_String(text));
                }
                setter._setFromText = text;
                setter._setFromNote = "The SRS was set to " + text + " from the right-click menu of " + source.Name + "." +
                    (wired ? "  The wire into SRS was disconnected so it doesn't set the SRS back." : "");
                setter.ExpireSolution(false);
            }
            Rhino.RhinoApp.WriteLine("Heron SRS set to " + text + " from " + source.Name + ".");
            ///Recompute everything that uses the SRS, the component itself included
            doc.ScheduleSolution(5, ExpireSrsComponents);
        }

        /// <summary>
        /// Older components that use the Heron SRS, by name or nickname. Newer ones say so themselves by implementing
        /// IUsesHeronSrs (see below), so they don't need to be added here.
        /// </summary>
        internal static readonly List<string> HeronSrsComponents = new List<string>() {
                        "RESTRaster", "RESTVector","RESTTopo", "OSMRest",
                        "Import Vector", "Import Raster", "ImportOSM", "ImportTopo", "ExportVector",
                        "DDtoXY", "XYtoDD",
                        "SlippyRaster", "Slippy Raster Custom", "SlippyRasterCustom", "SlippyTiles",
                        "MapboxRaster", "MapboxVector", "MapboxTopo"};

        /// <summary>
        /// Recomputes every component in the document that uses the Heron SRS: those that implement IUsesHeronSrs,
        /// and the older ones named in HeronSrsComponents. Used by Update here and by Set EAP.
        /// </summary>
        internal static void ExpireSrsComponents(GH_Document doc) => ExpireSrsComponents(doc, null);

        /// <summary>The same, but leaving out the objects with the ids given.</summary>
        internal static void ExpireSrsComponents(GH_Document doc, HashSet<Guid> except)
        {
            if (doc == null) return;
            var named = new HashSet<IGH_DocumentObject>(doc.FindObjects(HeronSrsComponents, 1000));
            foreach (var obj in doc.Objects.Where(o => o is IUsesHeronSrs || named.Contains(o)).Where(o => except == null || !except.Contains(o.InstanceGuid)).ToList())
                obj.ExpireSolution(false);
        }

        private void UpdateHeronComponents(GH_Document doc)
        {
            ///Only recompute HeronSRS components
            ExpireSrsComponents(this.OnPingDocument());
        }


        /*
        /// <summary>
        /// Enable custom attributes to enable creation of the Update button
        /// </summary>
        public override void CreateAttributes()
        {
            m_attributes = new SetSRSAttributes(this);
        }
        */

        /// <summary>
        /// Provides an Icon for the component.
        /// </summary>
        protected override System.Drawing.Bitmap Icon
        {
            get
            {
                return Properties.Resources.icon_set_spatial_reference_system;
            }
        }

        /// <summary>
        /// Gets the unique ID for this component. Do not change this ID after release.
        /// </summary>
        public override Guid ComponentGuid
        {
            get { return new Guid("C4FD2B2C-5D64-4428-B6CB-2EEDE0BC45A8"); }
        }        
    }

    /*
    ///Attempt to create a button to Recompute the definition to force other Heron components to pick up HeronSRS changes
    ///Based on the following posts
    ///https://www.grasshopper3d.com/forum/topics/create-radio-button-on-grasshopper-component
    ///https://discourse.mcneel.com/t/toggle-with-one-click/126957/51
    ///https://www.grasshopper3d.com/forum/topics/custom-attributes-draw-extra-items-on-canvas
    ///https://discourse.mcneel.com/t/recompute-button/82094/8
    ///and on code from Grasshopper.Kernel.Special.GH_ButtonObjectAttributes in Grasshopper.dll using ILSpy
    public class SetSRSAttributes : GH_ComponentAttributes
    {
        public SetSRSAttributes(SetSRS owner) : base(owner) { }

        protected override void Layout()
        {
            base.Layout();

            System.Drawing.Rectangle rec0 = GH_Convert.ToRectangle(Bounds);
            rec0.Height += 22;

            System.Drawing.Rectangle rec1 = rec0;
            rec1.Y = rec1.Bottom - 22;
            rec1.Height = 22;
            rec1.Inflate(-2, -2);

            Bounds = rec0;
            ButtonBounds = rec1;
        }
        private System.Drawing.Rectangle ButtonBounds { get; set; }

        private bool m_buttonDown;
        public bool ButtonDown
        {
            get
            {
                return this.m_buttonDown;
            }
            set
            {
                this.m_buttonDown = value;
            }
        }

        public override void SetupTooltip(PointF point, GH_TooltipDisplayEventArgs e)
        {
            if (ButtonBounds.Contains((int) point.X,(int) point.Y))
            {
                e.Icon = base.Owner.Icon_24x24;
                e.Title = "Update";
                e.Text = "Click here to recompute Heron SRS-enabled components.";
                //e.Description = "Recompute Heron components which use the HeronSRS";
                return;
            }
            base.SetupTooltip(point, e);
        }
        protected override void Render(GH_Canvas canvas, System.Drawing.Graphics graphics, GH_CanvasChannel channel)
        {
            base.Render(canvas, graphics, channel);

            if (channel == GH_CanvasChannel.Objects)
            {               
                GH_PaletteStyle gH_PaletteStyle = GH_CapsuleRenderEngine.GetImpliedStyle(GH_Palette.Normal, this.Selected, base.Owner.Locked, true);
                GH_Capsule gH_Capsule = GH_Capsule.CreateTextCapsule(ButtonBounds, ButtonBounds, GH_Palette.Black, "Update", 2, 0);

                gH_PaletteStyle = GH_Skin.palette_black_standard;
                if (ButtonDown)
                {
                    LinearGradientBrush linearGradientBrush = new LinearGradientBrush(gH_Capsule.Box, GH_GraphicsUtil.OffsetColour(gH_PaletteStyle.Fill, 0), GH_GraphicsUtil.OffsetColour(gH_PaletteStyle.Fill, 100), LinearGradientMode.Vertical);
                    graphics.FillPath(linearGradientBrush, gH_Capsule.OutlineShape);
                    gH_Capsule = GH_Capsule.CreateTextCapsule(ButtonBounds, ButtonBounds, GH_Palette.Transparent, "Updating...", 2, 0);
                    gH_Capsule.Render(graphics, Selected, Owner.Locked, false);
                    linearGradientBrush.Dispose();
                }
                else
                {
                    gH_Capsule.Render(graphics, Selected, Owner.Locked, false);
                }

                gH_Capsule.RenderEngine.RenderOutlines(graphics, canvas.Viewport.Zoom, gH_PaletteStyle);
                gH_Capsule.Dispose();
            }
        }

        public override GH_ObjectResponse RespondToMouseDown(GH_Canvas sender, GH_CanvasMouseEvent e)
        {
            if (e.Button == System.Windows.Forms.MouseButtons.Left)
            {
                System.Drawing.RectangleF rec = ButtonBounds;
                if (rec.Contains(e.CanvasLocation))
                {
                    ButtonDown = true;
                    Owner.ExpireSolution(true);
                    return GH_ObjectResponse.Handled;
                }
            }
            return base.RespondToMouseDown(sender, e);
        }

        public override GH_ObjectResponse RespondToMouseUp(GH_Canvas sender, GH_CanvasMouseEvent e)
        {
            GH_ObjectResponse result;
            if (ButtonDown)
            {
                ///Only recompute HeronSRS components
                ExpireSrsComponents(Owner.OnPingDocument());

                ButtonDown = false;
                Owner.ExpireSolution(true);
                result = GH_ObjectResponse.Release;
            }
            else
            {
                result = base.RespondToMouseUp(sender, e);
            }
            return result;
        }
    }
    */
}
