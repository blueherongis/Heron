// Cesium ion imagery as a TileSource for TileRaster (Raster/TileRaster.cs), used by the Cesium Raster component.
// Imagery in Cesium ion comes in four kinds, each with its own tile addresses:
//   - hosted by Cesium (e.g. Sentinel-2): a TMS tile set described by tilemapresource.xml, in longitude/latitude
//     (EPSG:4326) or Web Mercator (EPSG:3857) tiles, read with the asset's access token
//   - Bing (BING): ion gives a Bing key; Bing's metadata service gives the tile address pattern ("quadkeys")
//   - Google 2D (GOOGLE_2D_MAPS) and Azure Maps (AZURE_MAPS): tiles through ion's proxy, with a key ion gives
// The last three use Web Mercator "slippy map" tiles, like Mapbox and OpenStreetMap.

using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace Heron
{
    public static class IonRaster
    {
        /// <summary>Where an ion imagery asset's tiles are, with its name and credits. Contacts Cesium ion (call it in the background).</summary>
        public static TileSource Source(string token, long assetId, out List<string> info)
        {
            info = new List<string>();
            var ep = CesiumIon.Endpoint(token, assetId, out bool fromMemory);
            if (ep.Type != "IMAGERY") throw new Exception($"Cesium ion asset {assetId} is {ep.Type}, not imagery.");
            info.Add("Cesium ion asset " + assetId + (string.IsNullOrEmpty(ep.ExternalType) ? "" : " (" + ep.ExternalType + ")") +
                     (fromMemory ? ", endpoint reused from memory" : ", endpoint fetched from Cesium ion"));

            var o = ep.Options ?? new JObject();
            string Opt(string name) => (string)o[name] ?? throw new Exception($"Cesium ion gave no '{name}' for asset {assetId}.");
            string Esc(string s) => Uri.EscapeDataString(s);
            TileSource src;
            switch (ep.ExternalType)
            {
                case null:
                case "":
                    src = Hosted(token, assetId, ep);
                    break;

                case "BING":
                {
                    // Bing's metadata service gives the address pattern, e.g. https://ecn.{subdomain}.tiles.virtualearth.net/tiles/a{quadkey}.jpeg
                    string meta = $"{Opt("url").TrimEnd('/')}/REST/v1/Imagery/Metadata/{Esc(Opt("mapStyle"))}?incl=ImageryProviders&uriScheme=https&key={Esc(Opt("key"))}";
                    var json = JObject.Parse(TileRaster.GetText(meta, null, "Bing's imagery details"));
                    var r = json["resourceSets"]?[0]?["resources"]?[0] ?? throw new Exception("Bing gave no imagery details.");
                    string pattern = (string)r["imageUrl"];
                    var subs = r["imageUrlSubdomains"]?.Select(s => (string)s).ToArray() ?? new[] { "t0" };
                    src = new TileSource
                    {
                        MaxZoom = (int?)r["zoomMax"] ?? 19,
                        Extension = pattern.Contains(".png") ? "png" : "jpg",
                        Url = (zz, x, y) => pattern.Replace("{subdomain}", subs[(x + y) % subs.Length]).Replace("{quadkey}", QuadKey(zz, x, y))
                    };
                    // Credits: the imagery providers whose coverage takes in the boundary at this zoom, as Bing's own
                    // maps show them (e.g. "© 2026 Microsoft Corporation", "© Maxar"). Bing's "copyright" field is a notice
                    // about using its API, not a credit for the map, so it is not shown.
                    var providers = (r["imageryProviders"] as JArray ?? new JArray())
                        .Select(p => (Text: (string)p["attribution"], Areas: (p["coverageAreas"] as JArray ?? new JArray()).ToList()))
                        .Where(p => !string.IsNullOrWhiteSpace(p.Text)).ToList();
                    src.AttributionFor = (z, w, s, e, n) => providers
                        .Where(p => p.Areas.Any(a =>
                        {
                            var b = a["bbox"]; // south, west, north, east
                            return (int)a["zoomMin"] <= z && z <= (int)a["zoomMax"] &&
                                   (double)b[0] <= n && (double)b[2] >= s && (double)b[1] <= e && (double)b[3] >= w;
                        }))
                        .Select(p => p.Text.Trim());
                    string logo = (string)json["brandLogoUri"];
                    if (!string.IsNullOrWhiteSpace(logo)) src.Notes.Add("Show the Microsoft Bing logo with the attribution: " + logo);
                    break;
                }

                case "GOOGLE_2D_MAPS":
                {
                    string url = Opt("url").TrimEnd('/'), session = Opt("session"), key = Opt("key");
                    src = new TileSource
                    {
                        MaxZoom = 22,
                        Extension = ((string)o["imageFormat"]) == "png" ? "png" : "jpg",
                        Url = (zz, x, y) => $"{url}/v1/2dtiles/{zz}/{x}/{y}?session={Esc(session)}&key={Esc(key)}"
                    };
                    break;
                }

                case "AZURE_MAPS":
                {
                    string url = Opt("url").TrimEnd('/'), tileset = Opt("tilesetId"), key = Opt("subscription-key");
                    src = new TileSource
                    {
                        MaxZoom = 19,
                        Extension = "png",
                        Url = (zz, x, y) => $"{url}/map/tile?api-version=2.0&tilesetId={Esc(tileset)}&zoom={zz}&x={x}&y={y}&tileSize=256&subscription-key={Esc(key)}"
                    };
                    break;
                }

                default:
                    throw new Exception($"Cesium ion asset {assetId} is {ep.ExternalType} imagery, which isn't supported yet.");
            }

            // The name shown under the component: the asset's name in Cesium ion, if the token may read it.
            src.Name = CesiumIon.AssetName(token, assetId) ?? "Cesium ion asset " + assetId;
            src.CacheName = "ion" + assetId;
            src.Attribution = ep.AttributionText;
            src.Notes.AddRange(CesiumIon.LogoNotes(ep));
            return src;
        }

        /// <summary>Imagery hosted by Cesium: a TMS tile set, described by tilemapresource.xml next to the tiles.</summary>
        private static TileSource Hosted(string token, long assetId, IonEndpoint ep)
        {
            string baseUrl = ep.Url.EndsWith("/") ? ep.Url : ep.Url + "/";
            var xml = XDocument.Parse(TileRaster.GetText(baseUrl + "tilemapresource.xml", ep.AccessToken, "the tile set's details"));
            var ns = xml.Root.Name.Namespace;
            string srs = xml.Root.Element(ns + "SRS")?.Value ?? "EPSG:4326";
            var format = xml.Root.Element(ns + "TileFormat");
            string ext = format?.Attribute("extension")?.Value ?? "jpg";
            var sets = xml.Root.Element(ns + "TileSets")?.Elements(ns + "TileSet").Select(e => e.Attribute("href")?.Value).ToList() ?? new List<string>();
            bool geographic = srs.Contains("4326");
            if (!geographic && !srs.Contains("3857") && !srs.Contains("900913"))
                throw new Exception($"Cesium ion asset {assetId} uses {srs} tiles; only EPSG:4326 and EPSG:3857 are supported.");
            return new TileSource
            {
                Geographic = geographic,
                FromSouth = true,
                MaxZoom = Math.Max(0, sets.Count - 1),
                TileSize = int.TryParse(format?.Attribute("width")?.Value, out int w) ? w : 256,
                Extension = ext,
                // The asset's access token lasts about an hour: read it fresh for each tile, and renew it if refused.
                Bearer = () => CesiumIon.Endpoint(token, assetId, out _).AccessToken,
                Unauthorized = () => CesiumIon.Forget(token, assetId),
                // The tile set names each level's folder (usually "0", "1", ...).
                Url = (zz, x, y) => $"{baseUrl}{(zz < sets.Count ? sets[zz] : zz.ToString())}/{x}/{y}.{ext}"
            };
        }

        /// <summary>Bing's tile name: the zoom levels' quadrants, one digit each (0 top left, 1 top right, 2 bottom left, 3 bottom right).</summary>
        private static string QuadKey(int z, int x, int y)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = z; i > 0; i--)
            {
                int mask = 1 << (i - 1), d = 0;
                if ((x & mask) != 0) d += 1;
                if ((y & mask) != 0) d += 2;
                sb.Append(d);
            }
            return sb.ToString();
        }
    }
}
