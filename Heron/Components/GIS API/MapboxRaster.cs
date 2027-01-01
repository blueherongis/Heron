// Mapbox Raster component: Mapbox map tiles (satellite, streets, outdoors and other styles in HeronServiceEndpoints.json's
// "Mapbox Maps" list) for each boundary, saved as one image per boundary and placed in the model as a textured rectangle.
// Everything but the Service input and the token is shared with Slippy, Google and Cesium Raster (Raster/TileRasterComponent.cs):
// downloads run in the background, and GDAL warps the tiles into the Heron SRS, cut to the boundary.
// Replaced the Mapbox Raster released in v0.5.3 (Components/Deprecated/MapboxRaster_DEPRECATED20261224.cs) on 2026-12-24.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using Newtonsoft.Json.Linq;

namespace Heron
{
    public class MapboxRaster : TileRasterComponent
    {
        public MapboxRaster()
          : base("Mapbox Raster", "MapboxRaster",
                 "Download Mapbox map tiles (satellite, streets, outdoors and other styles) for each boundary, as one image warped to the " +
                 "Heron SRS and cut to the boundary.  Pick a style from the component menu.  Outputs the image file, its frame and a textured " +
                 "rectangle.  Downloads run in the background.  Requires a Mapbox token.")
        { }

        // The icon on the Heron tab and on the canvas
        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_mapbox_raster;

        public override Guid ComponentGuid => new Guid("6B2E9D47-0C3A-4F18-8E5B-A71D24C9F360");
        public override GH_Exposure Exposure => GH_Exposure.quarternary;
        protected override string CacheService => "MapboxRaster";
        private const string TokenVariable = "HERONMAPBOXTOKEN";

        protected override void RegisterServiceInput(GH_InputParamManager p)
        {
            p.AddTextParameter("Service", "service", "The Mapbox style: a name from the component menu's list (right-click > Pick Mapbox Raster Service).",
                GH_ParamAccess.item, FirstServiceName());
        }

        protected override void RegisterCredentialInput(GH_InputParamManager p)
        {
            p.AddTextParameter("Mapbox Access Token", "mbToken", "Mapbox access token, from account.mapbox.com.  " +
                "Or set the environment variable " + TokenVariable + " to it.", GH_ParamAccess.item, "");
        }

        protected override string Credential(string input, out string error)
        {
            error = "A Mapbox token is required, in the input or the " + TokenVariable + " environment variable.";
            return !string.IsNullOrWhiteSpace(input) ? input.Trim() : HeronHttp.EnvironmentValue(TokenVariable);
        }

        protected override Func<RasterRequest, (TileSource Source, List<string> Info)> MakeSource(IGH_DataAccess DA, string credential,
                                                                                                    out string keyPart, out string error)
        {
            string service = "";
            DA.GetData(2, ref service);
            var entry = FindService((service ?? "").Trim());
            keyPart = "";
            if (entry == null)
            {
                error = "Service \"" + service + "\" isn't in the Mapbox list.  Pick one from the component menu.";
                return null;
            }
            string name = (string)entry["service"], url = (string)entry["url"];
            string cacheName = Safe(name.Replace("(deprecated)", "").Trim());
            keyPart = "mapbox_" + cacheName;
            error = null;

            return req =>
            {
                var src = new TileSource
                {
                    Name = name,
                    CacheName = cacheName,
                    // Mapbox's style tiles and its @2x tiles are 512 pixels square
                    TileSize = 512,
                    MaxZoom = 22,
                    Extension = url.Contains(".jpg") ? "jpg" : "png",
                    Url = (z, x, y) => url.Replace("{z}", z.ToString()).Replace("{x}", x.ToString()).Replace("{y}", y.ToString()) + credential,
                    // The text Mapbox asks for where there can't be links, and the addresses it asks to give with it. The
                    // Attribution component also knows by them that Mapbox's logo is needed.
                    Attribution = (url.Contains("satellite") ? "© Mapbox, © OpenStreetMap, © Maxar" : "© Mapbox, © OpenStreetMap") + Environment.NewLine +
                        "https://www.mapbox.com/about/maps/" + Environment.NewLine + "http://www.openstreetmap.org/copyright",
                };
                src.Notes.Add("Mapbox asks that its logo is shown with its maps.  The Attribution component adds it: see docs.mapbox.com/help/dive-deeper/attribution.");
                return (src, new List<string> { "Service: " + name });
            };
        }

        // ---- The service list (HeronServiceEndpoints.json, read from GitHub with a copy in Heron as a fallback) ----

        private static JToken Services()
        {
            try { return JObject.Parse(Convert.GetEnpoints())["Mapbox Maps"]; } catch { return null; }
        }

        private static string FirstServiceName() => (string)Services()?.FirstOrDefault()?["service"] ?? "Mapbox Satellite";

        /// <summary>A service by name, ignoring case and a " (deprecated)" mark.</summary>
        private static JToken FindService(string name)
        {
            var list = Services();
            if (list == null || string.IsNullOrWhiteSpace(name)) return null;
            string Bare(string s) => s.Replace("(deprecated)", "", StringComparison.OrdinalIgnoreCase).Trim();
            return list.FirstOrDefault(s => string.Equals(Bare((string)s["service"]), Bare(name), StringComparison.OrdinalIgnoreCase));
        }

        // ---- Menu: pick a service from the list ----

        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            var input = Params.Input[2] as Param_String;
            if (input == null) return;
            string current = input.SourceCount == 0 ? input.PersistentData.AllData(true).OfType<GH_String>().FirstOrDefault()?.Value : null;

            var root = new ToolStripMenuItem("Pick Mapbox Raster Service");
            if (input.SourceCount > 0) { root.Enabled = false; root.ToolTipText = "The Service input is wired; disconnect it to pick from the list."; }
            foreach (var s in Services() ?? Enumerable.Empty<JToken>())
            {
                string name = (string)s["service"];
                var item = new ToolStripMenuItem(name) { Checked = string.Equals(name, current, StringComparison.OrdinalIgnoreCase) };
                item.Click += (o, e) =>
                {
                    input.RecordUndoEvent("Pick Mapbox Raster Service");
                    input.PersistentData.Clear();
                    input.PersistentData.Append(new GH_String(name));
                    input.ExpireSolution(true);
                };
                root.DropDownItems.Add(item);
            }
            menu.Items.Add(root);
        }
    }
}
