// Google Map Tiles API 2D tiles as a TileSource for TileRaster (Raster/TileRaster.cs), used by the Google Raster component.
// Google asks for a "session" first: a token for one map type (satellite, roadmap or terrain) and language, valid for
// about two weeks. Tiles are then fetched with the session and the API key. A "viewport" request gives the copyright
// text to show for the area and the deepest zoom level there.
// See https://developers.google.com/maps/documentation/tile/2d-tiles-overview

using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;

namespace Heron
{
    public static class GoogleMapTiles
    {
        public const string Api = "https://tile.googleapis.com";
        public static readonly string[] MapTypes = { "satellite", "roadmap", "terrain" };

        private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        // Sessions, per API key and map type, kept until shortly before they expire.
        private static readonly Dictionary<string, (string Session, DateTime Expires, string Format)> _sessions =
            new Dictionary<string, (string, DateTime, string)>();
        private static readonly object _lock = new object();

        /// <summary>Where the tiles of this map type are, with the credits for the boundary. Contacts Google (call it in the background).</summary>
        public static TileSource Source(string apiKey, string mapType, double west, double south, double east, double north, out List<string> info)
        {
            info = new List<string>();
            var s = Session(apiKey, mapType, out bool fromMemory);
            info.Add("Google Maps 2D " + mapType + (fromMemory ? ", session reused from memory" : ", session created"));
            string Esc(string v) => Uri.EscapeDataString(v);

            // The copyright for this area, and how deep the tiles go here.
            string vp = $"{Api}/tile/v1/viewport?session={Esc(s.Session)}&key={Esc(apiKey)}&zoom=18" +
                        $"&north={F(north)}&south={F(south)}&east={F(east)}&west={F(west)}";
            var j = JObject.Parse(TileRaster.GetText(vp, null, "Google's viewport details"));
            int maxZoom = 22;
            var rects = (j["maxZoomRects"] as JArray)?.OfType<JObject>()
                .Where(r => (double)r["west"] <= east && (double)r["east"] >= west && (double)r["south"] <= north && (double)r["north"] >= south)
                .Select(r => (int)r["maxZoom"]).ToList();
            if (rects != null && rects.Count > 0) maxZoom = rects.Max();
            string copyright = (string)j["copyright"];

            return new TileSource
            {
                Name = "Google Maps 2D " + char.ToUpperInvariant(mapType[0]) + mapType.Substring(1), // e.g. Google Maps 2D Satellite
                CacheName = mapType,
                MaxZoom = maxZoom,
                Extension = s.Format == "png" ? "png" : "jpg",
                Url = (z, x, y) => $"{Api}/v1/2dtiles/{z}/{x}/{y}?session={Esc(s.Session)}&key={Esc(apiKey)}",
                Attribution = string.Join(Environment.NewLine, new[] { "Google", copyright }.Where(t => !string.IsNullOrWhiteSpace(t))),
                Notes = { "Show the Google Maps logo with the attribution, as Google's policies require." }
            };
        }

        /// <summary>A session for the map type, from memory or newly made.</summary>
        private static (string Session, DateTime Expires, string Format) Session(string apiKey, string mapType, out bool fromMemory)
        {
            string key = apiKey.GetHashCode() + "|" + mapType;
            lock (_lock)
            {
                if (_sessions.TryGetValue(key, out var known) && known.Expires > DateTime.UtcNow.AddHours(1)) { fromMemory = true; return known; }
            }
            fromMemory = false;
            var body = new JObject { ["mapType"] = mapType, ["language"] = "en-US", ["region"] = "US" };
            if (mapType == "terrain") body["layerTypes"] = new JArray("layerRoadmap"); // Google requires roads on terrain maps
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{Api}/v1/createSession?key={Uri.EscapeDataString(apiKey)}"))
            {
                req.Content = new StringContent(body.ToString(), Encoding.UTF8, "application/json");
                using (var resp = _http.SendAsync(req).GetAwaiter().GetResult())
                {
                    string text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    if (!resp.IsSuccessStatusCode)
                    {
                        string message = null;
                        try { message = (string)JObject.Parse(text)["error"]?["message"]; } catch { }
                        throw new Exception($"Google refused the session (HTTP {(int)resp.StatusCode})" + (message == null ? "." : ": " + message) +
                            " Check the API key, and that the Map Tiles API is enabled for it.");
                    }
                    var j = JObject.Parse(text);
                    var expires = long.TryParse((string)j["expiry"], out long sec) ? DateTimeOffset.FromUnixTimeSeconds(sec).UtcDateTime : DateTime.UtcNow.AddDays(1);
                    var s = ((string)j["session"], expires, (string)j["imageFormat"]);
                    lock (_lock) { _sessions[key] = s; }
                    return s;
                }
            }
        }

        private static string F(double d) => d.ToString("R", CultureInfo.InvariantCulture);
    }
}
