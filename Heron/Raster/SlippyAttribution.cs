// Credits for the tile services of Slippy Raster (a service from the list or a tile address of your own), found from the service's address.
//   ArcGIS map services (Esri, USGS): the service describes its own sources in its "copyrightText", read once per service
//     and kept for the session. Esri's own services (arcgisonline.com) also ask for "Powered by Esri".
//   OpenStreetMap and the services built on it: the credit each one asks for on its website.
// A service in HeronServiceEndpoints.json can give its credit in an "attribution" field instead, which wins.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Heron
{
    public static class SlippyAttribution
    {
        private const string Osm = "© OpenStreetMap contributors";

        // Credits by a piece of the address (checked in order; the first match wins)
        private static readonly (string Match, string[] Credits)[] Known =
        {
            ("tile.openstreetmap.fr/hot", new[] { Osm, "Tiles style by Humanitarian OpenStreetMap Team hosted by OpenStreetMap France" }),
            ("openstreetmap.fr", new[] { Osm, "Tiles by OpenStreetMap France" }),
            ("tile.openstreetmap.org", new[] { Osm }),
            ("tiles.wmflabs.org", new[] { Osm }),
            ("stamen.com", new[] { "Map tiles by Stamen Design, under CC BY 4.0", "Data by OpenStreetMap contributors, under ODbL" }),
            ("opencyclemap.org", new[] { "Maps © Thunderforest", "Data © OpenStreetMap contributors" }),
            ("thunderforest.com", new[] { "Maps © Thunderforest", "Data © OpenStreetMap contributors" }),
            ("cartocdn.com", new[] { Osm, "© CARTO" }),
            ("cartodb-basemaps", new[] { Osm, "© CARTO" }),
            ("opentopomap.org", new[] { "Map data: © OpenStreetMap contributors, SRTM", "Map style: © OpenTopoMap (CC-BY-SA)" }),
            ("usgs.gov", new[] { "U.S. Geological Survey" }),
        };

        // copyrightText of each ArcGIS service, by its address (null when it couldn't be read)
        private static readonly ConcurrentDictionary<string, string> ArcGisCredits = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The credits for a tile service. url: its tile address with {z} {x} {y}. fromList: the "attribution" given for it
        /// in HeronServiceEndpoints.json, or null. online: whether an ArcGIS service may be asked for its credits now
        /// (only when downloading); otherwise only what is already known is given.
        /// </summary>
        public static List<string> For(string url, string fromList, bool online)
        {
            var credits = new List<string>();
            if (!string.IsNullOrWhiteSpace(fromList))
            {
                credits.AddRange(fromList.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
                return credits;
            }
            if (string.IsNullOrWhiteSpace(url)) return credits;

            // ArcGIS map service: .../MapServer/tile/{z}/{y}/{x}
            var m = Regex.Match(url, @"^(.*?/MapServer)/tile/", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                string service = m.Groups[1].Value;
                if (!ArcGisCredits.TryGetValue(service, out string text) && online)
                {
                    try { text = (string)JObject.Parse(HeronHttp.GetString(service + "?f=json", 10))["copyrightText"]; }
                    catch (Exception) { text = null; } // not readable: fall back on the known credits below
                    ArcGisCredits[service] = text;
                }
                if (!string.IsNullOrWhiteSpace(text)) credits.Add(text.Trim());
                if (url.IndexOf("arcgisonline.com", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (credits.Count == 0) credits.Add("Esri");
                    credits.Add("Powered by Esri");
                }
                if (credits.Count > 0) return credits;
            }

            foreach (var k in Known)
                if (url.IndexOf(k.Match, StringComparison.OrdinalIgnoreCase) >= 0) { credits.AddRange(k.Credits); break; }
            return credits;
        }
    }
}
