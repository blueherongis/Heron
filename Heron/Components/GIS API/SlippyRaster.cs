// Slippy Raster component: web map tiles from a free tile service (Esri, USGS, OpenStreetMap, Carto and others in
// HeronServiceEndpoints.json, or any tile address with {z} {x} {y}) for each boundary, saved as one image per boundary
// and placed in the model as a textured rectangle.
// Everything but the Service input is shared with Google Raster and Cesium Raster (Raster/TileRasterComponent.cs):
// downloads run in the background, and GDAL warps the tiles into the Heron SRS, cut to the boundary.
// The services need no key. Heron names itself to them (HeronHttp.UserAgent), which OpenStreetMap requires.
// Replaces the Slippy Raster and Slippy Raster Custom released in v0.5.3 (Components/Deprecated/SlippyRaster*_DEPRECATED20261223.cs).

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
    public class SlippyRaster : TileRasterComponent
    {
        public SlippyRaster()
          : base("Slippy Raster", "SlippyRaster",
                 "Download web map tiles for each boundary from a tile service, such as Esri World Imagery, USGS Topo or OpenStreetMap, " +
                 "as one image warped to the Heron SRS and cut to the boundary.  " +
                 "Use it for a satellite or aerial image, or a street map, of a site.  Pick a service from the component menu, or give any tile " +
                 "address with {z}, {x} and {y}.  Outputs the image file, its frame and a textured rectangle.  Downloads run in the background.")
        { }

        // The icon on the Heron tab and on the canvas
        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_slippy_raster;

        public override Guid ComponentGuid => new Guid("0a81b837-53bf-41e6-b51b-6d3d96f20436");
        protected override string CacheService => "SlippyRaster";
        protected override bool UsesCredential => false;

        protected override void RegisterServiceInput(GH_InputParamManager p)
        {
            p.AddTextParameter("Service", "service", "The tile service: a name from the component menu's list (right-click > Pick Slippy Raster Service), " +
                "or a tile address with {z}, {x} and {y}, for example https://tile.openstreetmap.org/{z}/{x}/{y}.png.  " +
                "Check the service's terms of use; the Attribution output gives the credits Heron knows for it.",
                GH_ParamAccess.item, FirstServiceName());
        }

        protected override Func<RasterRequest, (TileSource Source, List<string> Info)> MakeSource(IGH_DataAccess DA, string credential,
                                                                                                    out string keyPart, out string error)
        {
            string service = "";
            DA.GetData(2, ref service);
            service = (service ?? "").Trim();
            keyPart = "";

            // A tile address of the user's own, or a name looked up in the service list.
            string name, url, listedCredit = null;
            int maxZoom = 0;
            if (service.Contains("{z}", StringComparison.OrdinalIgnoreCase))
            {
                url = service;
                Uri.TryCreate(service.Replace("{", "").Replace("}", ""), UriKind.Absolute, out var uri);
                name = uri?.Host ?? "Custom";
            }
            else
            {
                var entry = FindService(service);
                if (entry == null)
                {
                    error = "Service \"" + service + "\" isn't in the service list.  Pick one from the component menu, or give a tile address with {z}, {x} and {y}.";
                    return null;
                }
                name = (string)entry["service"];
                url = (string)entry["url"];
                listedCredit = (string)entry["attribution"];
                maxZoom = (int?)entry["maxZoom"] ?? 0;
            }
            if (!url.Contains("{x}", StringComparison.OrdinalIgnoreCase) || !url.Contains("{y}", StringComparison.OrdinalIgnoreCase))
            {
                error = "The tile address must include {z}, {x} and {y}.";
                return null;
            }
            url = Normalize(url);
            // The cache folder for the tiles: the service's name, or for an address of your own, its host and a short hash of it.
            string cacheName = service.Contains("{z}", StringComparison.OrdinalIgnoreCase) ? Safe(name) + "_" + ShortHash(url) : Safe(name);
            keyPart = "slippy_" + cacheName;
            if (maxZoom <= 0) maxZoom = url.Contains("openstreetmap.org", StringComparison.OrdinalIgnoreCase) ? 19 : 23;
            error = null;

            return req =>
            {
                var src = new TileSource
                {
                    Name = name,
                    CacheName = cacheName,
                    MaxZoom = maxZoom,
                    Extension = Extension(url),
                    Url = (z, x, y) => Fill(url, z, x, y),
                    // Credits: from the list, or found from the address (an ArcGIS service is asked for its sources). See SlippyAttribution.cs.
                    Attribution = string.Join(Environment.NewLine, SlippyAttribution.For(url, listedCredit, true)),
                };
                return (src, new List<string> { "Service: " + name });
            };
        }

        // ---- The service list (HeronServiceEndpoints.json, read from GitHub with a copy in Heron as a fallback) ----

        private static JToken Services()
        {
            try { return JObject.Parse(Convert.GetEnpoints())["Slippy Maps"]; } catch { return null; }
        }

        private static string FirstServiceName() => (string)Services()?.FirstOrDefault()?["service"] ?? "ESRI ArcGIS World Imagery";

        /// <summary>
        /// A service by name, ignoring case. The online list marks retired services with " (deprecated)" after the name,
        /// so a name saved before that still finds it.
        /// </summary>
        private static JToken FindService(string name)
        {
            var list = Services();
            if (list == null || string.IsNullOrWhiteSpace(name)) return null;
            string Bare(string s) => s.Replace("(deprecated)", "", StringComparison.OrdinalIgnoreCase).Trim();
            return list.FirstOrDefault(s => string.Equals((string)s["service"], name, StringComparison.OrdinalIgnoreCase))
                ?? list.FirstOrDefault(s => string.Equals(Bare((string)s["service"]), Bare(name), StringComparison.OrdinalIgnoreCase));
        }

        // ---- Tile addresses ----

        /// <summary>
        /// OpenStreetMap asks programs to use tile.openstreetmap.org over https, not the old a., b. and c. servers,
        /// so older addresses (as in the service list) are changed to that.
        /// </summary>
        private static string Normalize(string url)
        {
            return System.Text.RegularExpressions.Regex.Replace(url, @"^https?://([abc]\.)?tile\.openstreetmap\.org/", "https://tile.openstreetmap.org/",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        /// <summary>The address of one tile. {s} (a server letter, in some services' addresses) is spread over a, b and c.</summary>
        private static string Fill(string url, int z, int x, int y)
        {
            return url.Replace("{z}", z.ToString(), StringComparison.OrdinalIgnoreCase)
                      .Replace("{x}", x.ToString(), StringComparison.OrdinalIgnoreCase)
                      .Replace("{y}", y.ToString(), StringComparison.OrdinalIgnoreCase)
                      .Replace("{s}", "abc"[(x + y) % 3].ToString(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The tiles' file type from the address (png or jpg), for the cached file names. GDAL reads either way.</summary>
        private static string Extension(string url)
        {
            string path = url.Split('?')[0].ToLowerInvariant();
            if (path.EndsWith(".png")) return "png";
            if (path.EndsWith(".webp")) return "webp";
            return "jpg";
        }

        // ---- Menu: pick a service from the list ----

        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            var input = Params.Input[2] as Param_String;
            if (input == null) return;
            // The current name, if the input holds one (not when it is wired from another component).
            string current = input.SourceCount == 0 ? input.PersistentData.AllData(true).OfType<GH_String>().FirstOrDefault()?.Value : null;

            var root = new ToolStripMenuItem("Pick Slippy Raster Service");
            if (input.SourceCount > 0) { root.Enabled = false; root.ToolTipText = "The Service input is wired; disconnect it to pick from the list."; }
            foreach (var s in Services() ?? Enumerable.Empty<JToken>())
            {
                string name = (string)s["service"];
                var item = new ToolStripMenuItem(name) { Checked = string.Equals(name, current, StringComparison.OrdinalIgnoreCase) };
                item.Click += (o, e) => PickService(input, name);
                root.DropDownItems.Add(item);
            }
            menu.Items.Add(root);
        }

        /// <summary>Puts the picked name in the Service input (undoable) and runs again.</summary>
        private void PickService(Param_String input, string name)
        {
            input.RecordUndoEvent("Pick Slippy Raster Service");
            input.PersistentData.Clear();
            input.PersistentData.Append(new GH_String(name));
            input.ExpireSolution(true);
        }
    }
}
