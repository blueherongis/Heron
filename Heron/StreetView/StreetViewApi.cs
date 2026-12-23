using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Heron
{
    /// <summary>A Street View panorama's details, from Google's metadata request.</summary>
    internal sealed class StreetViewPano
    {
        public string PanoId = "";
        public double Lat, Lng;
        /// <summary>The size of the whole panorama at full resolution, and of one tile, in pixels.</summary>
        public int ImageWidth, ImageHeight, TileWidth = 512, TileHeight = 512;
        /// <summary>The compass direction, in degrees clockwise from north, that the middle of the panorama faces.</summary>
        public double Heading;
        /// <summary>90 when the camera was level.  Tilt and roll describe how the camera leaned.</summary>
        public double Tilt = 90, Roll;
        public string Date = "", Copyright = "", ReportProblemLink = "", ImageryType = "";
        /// <summary>The panoramas next to this one: their IDs and the compass direction to each.</summary>
        public List<(string PanoId, double Heading, string Text)> Links = new List<(string, double, string)>();
    }

    /// <summary>A downloaded panorama: the image file and what went into it.</summary>
    internal sealed class StreetViewImage
    {
        public StreetViewPano Pano;
        public string ImagePath = "";
        public int Zoom, Width, Height, Tiles, MissingTiles;
    }

    /// <summary>
    /// Google Street View panoramas from the Map Tiles API: https://developers.google.com/maps/documentation/tile/streetview
    /// </summary>
    ///The steps are:
    ///  1. Session:   a token for Street View requests, asked for once and used for about two weeks.
    ///  2. Metadata:  the panorama nearest a latitude and longitude, with its ID, size, heading, date and copyright.
    ///  3. Tiles:     the panorama in square pieces.  At zoom 0 the whole 360 degrees is one small tile; each zoom level up doubles
    ///                the width, until zoom 5 is the full size.  The pieces are pasted side by side into one image.
    ///Google's policies only allow the images to be kept as long as Google's cache headers say, so the files are written to a
    ///temporary folder and removed when they expire.  The panorama ID may be kept.
    internal static class StreetViewApi
    {
        private const string Host = "https://tile.googleapis.com";
        public const int MaxZoom = 5;

        ///One session per API key, shared by every component.  "lock" makes threads take turns using it.
        private static readonly object _sessionLock = new object();
        private static readonly Dictionary<string, (string Token, DateTime Expires)> _sessions = new Dictionary<string, (string, DateTime)>();

        /// <summary>The folder where panorama images are kept until they expire.</summary>
        public static string Folder => Path.Combine(HeronCache.Root, "StreetView"); // see HeronCache.cs

        /// <summary>Step 1: a session token for Street View, made once per key and reused until it is about to expire.</summary>
        public static async Task<string> SessionAsync(string key, CancellationToken cancel)
        {
            lock (_sessionLock)
                if (_sessions.TryGetValue(key, out var s) && s.Expires > DateTime.UtcNow.AddHours(1)) return s.Token;

            var body = new JObject { ["mapType"] = "streetview", ["language"] = "en-US", ["region"] = "US" };
            var answer = await HeronHttp.SendAsync(Host + "/v1/createSession?key=" + Uri.EscapeDataString(key), body.ToString(), cancel).ConfigureAwait(false);
            var json = Parse(answer, "Starting a Street View session");
            string token = (string)json["session"];
            if (string.IsNullOrEmpty(token)) throw new InvalidOperationException("Google did not return a Street View session.");
            ///expiry is a number of seconds since 1 January 1970, sent as text
            var expires = long.TryParse((string)json["expiry"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : DateTime.UtcNow.AddDays(1);
            lock (_sessionLock) _sessions[key] = (token, expires);
            return token;
        }

        /// <summary>Step 2: the panorama nearest a location, within radius meters.  Null if there is none.</summary>
        public static async Task<StreetViewPano> FindAsync(string key, double lat, double lng, double radius, CancellationToken cancel)
        {
            string session = await SessionAsync(key, cancel).ConfigureAwait(false);
            string url = Host + "/v1/streetview/metadata?session=" + Uri.EscapeDataString(session) + "&key=" + Uri.EscapeDataString(key) +
                "&lat=" + lat.ToString("R", CultureInfo.InvariantCulture) + "&lng=" + lng.ToString("R", CultureInfo.InvariantCulture) +
                "&radius=" + Math.Max(1, (int)Math.Round(radius)).ToString(CultureInfo.InvariantCulture);
            var answer = await HeronHttp.SendAsync(url, null, cancel).ConfigureAwait(false);
            ///404 means there is no panorama within the radius
            if (answer.Status == 404) return null;
            return ToPano(Parse(answer, "Finding a Street View panorama"));
        }

        /// <summary>Step 2, by ID: a panorama whose ID is known, such as a neighbor of another one.</summary>
        public static async Task<StreetViewPano> FromIdAsync(string key, string panoId, CancellationToken cancel)
        {
            string session = await SessionAsync(key, cancel).ConfigureAwait(false);
            string url = Host + "/v1/streetview/metadata?session=" + Uri.EscapeDataString(session) + "&key=" + Uri.EscapeDataString(key) +
                "&panoId=" + Uri.EscapeDataString(panoId);
            var answer = await HeronHttp.SendAsync(url, null, cancel).ConfigureAwait(false);
            if (answer.Status == 404 || answer.Status == 400) throw new InvalidOperationException("Google has no panorama with the ID " + panoId + ".  IDs can change over time.");
            return ToPano(Parse(answer, "Reading the Street View panorama"));
        }

        /// <summary>Step 3: downloads the panorama at a zoom level and pastes its tiles into one image, turned so its middle faces north.</summary>
        public static async Task<StreetViewImage> DownloadAsync(string key, StreetViewPano pano, int zoom, CancellationToken cancel)
        {
            ///A zoom above the panorama's own top level would ask for tiles that do not exist
            zoom = Math.Max(0, Math.Min(TopZoom(pano), zoom));
            string session = await SessionAsync(key, cancel).ConfigureAwait(false);

            var size = SizeAt(pano, zoom);
            int columns = (size.Width + pano.TileWidth - 1) / pano.TileWidth;
            int rows = (size.Height + pano.TileHeight - 1) / pano.TileHeight;

            ///Download every tile at once, a few at a time.  A SemaphoreSlim lets at most 8 requests run together.
            var tiles = new byte[columns, rows][];
            var gate = new SemaphoreSlim(8);
            TimeSpan? maxAge = null;
            var downloads = new List<Task>();
            for (int x = 0; x < columns; x++)
            {
                for (int y = 0; y < rows; y++)
                {
                    int tx = x, ty = y;
                    downloads.Add(Task.Run(async () =>
                    {
                        await gate.WaitAsync(cancel).ConfigureAwait(false);
                        try
                        {
                            string url = Host + "/v1/streetview/tiles/" + zoom + "/" + tx + "/" + ty + "?session=" + Uri.EscapeDataString(session) +
                                "&key=" + Uri.EscapeDataString(key) + "&panoId=" + Uri.EscapeDataString(pano.PanoId);
                            var answer = await HeronHttp.SendAsync(url, null, cancel).ConfigureAwait(false);
                            if (!answer.Ok) return; // a missing tile is left gray
                            tiles[tx, ty] = answer.Body;
                            lock (tiles) if (answer.MaxAge.HasValue && (!maxAge.HasValue || answer.MaxAge < maxAge)) maxAge = answer.MaxAge;
                        }
                        finally { gate.Release(); }
                    }, cancel));
                }
            }
            await Task.WhenAll(downloads).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();

            var result = new StreetViewImage { Pano = pano, Zoom = zoom, Width = size.Width, Height = size.Height, Tiles = columns * rows };
            result.MissingTiles = tiles.Cast<byte[]>().Count(t => t == null);
            if (result.MissingTiles == result.Tiles) throw new InvalidOperationException("Google returned none of the panorama's tiles.");

            ///Keep the image only as long as Google allows, and at least a minute so Rhino can read it
            var expires = DateTime.UtcNow + (maxAge.HasValue && maxAge.Value > TimeSpan.FromMinutes(1) ? maxAge.Value : TimeSpan.FromMinutes(1));
            RemoveExpired();
            Directory.CreateDirectory(Folder);
            result.ImagePath = Path.Combine(Folder, Safe(pano.PanoId) + "_z" + zoom + "_" + expires.Ticks + ".jpg");
            Stitch(tiles, pano, size, result.ImagePath);
            return result;
        }

        /// <summary>
        /// The most detailed zoom level this panorama has.  Google's own panoramas are 13,312 pixels wide and go to zoom 5, but photos
        /// that people add can be smaller and stop sooner: an 8,192 pixel panorama stops at zoom 4.
        /// </summary>
        ///It is the number of times the width must be halved to fit in one tile
        public static int TopZoom(StreetViewPano pano)
        {
            int zoom = 0;
            while (zoom < MaxZoom && (pano.ImageWidth + (1 << zoom) - 1) >> zoom > pano.TileWidth) zoom++;
            return zoom;
        }

        /// <summary>The size of the panorama at a zoom level: full size at its top zoom, and half as wide for each level below.</summary>
        ///For example, a 13,312 pixel panorama is 416 pixels wide at zoom 0, 832 at zoom 1, and so on.  ">>" halves a number once per step.
        public static Size SizeAt(StreetViewPano pano, int zoom)
        {
            int shift = Math.Max(0, TopZoom(pano) - zoom);
            int divide = 1 << shift;
            return new Size(Math.Max(1, (pano.ImageWidth + divide - 1) / divide), Math.Max(1, (pano.ImageHeight + divide - 1) / divide));
        }

        /// <summary>
        /// Pastes the tiles into one image of the panorama's size, moved sideways so the middle of the image faces north instead of
        /// the panorama's heading.  The image wraps around, so what moves off one side comes back on the other.
        /// </summary>
        private static void Stitch(byte[,][] tiles, StreetViewPano pano, Size size, string path)
        {
            ///Facing the heading is the middle of Google's image.  North is that many degrees to the left, so everything moves right.
            int shift = (int)Math.Round(((pano.Heading % 360) + 360) % 360 / 360.0 * size.Width) % size.Width;
            using (var image = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(image))
                {
                    g.Clear(Color.Gray);
                    for (int x = 0; x < tiles.GetLength(0); x++)
                    {
                        for (int y = 0; y < tiles.GetLength(1); y++)
                        {
                            if (tiles[x, y] == null) continue;
                            using (var stream = new MemoryStream(tiles[x, y]))
                            using (var tile = new Bitmap(stream))
                            {
                                ///Tiles on the right and bottom edges are only partly filled with the panorama, so only that part is used
                                int width = Math.Min(tile.Width, size.Width - x * pano.TileWidth), height = Math.Min(tile.Height, size.Height - y * pano.TileHeight);
                                if (width <= 0 || height <= 0) continue;
                                var part = new Rectangle(0, 0, width, height);
                                int left = (x * pano.TileWidth + shift) % size.Width, top = y * pano.TileHeight;
                                ///Draw the tile where it goes, and again one image width to the left, for the part that wraps around
                                g.DrawImage(tile, new Rectangle(left, top, width, height), part, GraphicsUnit.Pixel);
                                if (left + width > size.Width) g.DrawImage(tile, new Rectangle(left - size.Width, top, width, height), part, GraphicsUnit.Pixel);
                            }
                        }
                    }
                }
                image.Save(path, ImageFormat.Jpeg);
            }
        }

        /// <summary>Deletes panorama images whose time is up.  Each file's name ends with when it expires.</summary>
        public static void RemoveExpired()
        {
            if (!Directory.Exists(Folder)) return;
            foreach (string file in Directory.GetFiles(Folder, "*.jpg"))
            {
                string last = Path.GetFileNameWithoutExtension(file).Split('_').Last();
                if (long.TryParse(last, out long ticks) && ticks > DateTime.UtcNow.Ticks) continue;
                try { File.Delete(file); } catch (IOException) { } // still open in Rhino: try again next time
            }
        }

        private static StreetViewPano ToPano(JObject j)
        {
            var pano = new StreetViewPano
            {
                PanoId = (string)j["panoId"] ?? "",
                Lat = (double?)j["lat"] ?? 0,
                Lng = (double?)j["lng"] ?? 0,
                ImageWidth = (int?)j["imageWidth"] ?? 0,
                ImageHeight = (int?)j["imageHeight"] ?? 0,
                TileWidth = (int?)j["tileWidth"] ?? 512,
                TileHeight = (int?)j["tileHeight"] ?? 512,
                Heading = (double?)j["heading"] ?? 0,
                Tilt = (double?)j["tilt"] ?? 90,
                Roll = (double?)j["roll"] ?? 0,
                Date = (string)j["date"] ?? "",
                Copyright = (string)j["copyright"] ?? "",
                ReportProblemLink = (string)j["reportProblemLink"] ?? "",
                ImageryType = (string)j["imageryType"] ?? ""
            };
            if (j["links"] is JArray links)
                foreach (var link in links)
                    pano.Links.Add(((string)link["panoId"] ?? "", (double?)link["heading"] ?? 0, (string)link["text"] ?? ""));
            if (pano.PanoId == "" || pano.ImageWidth <= 0 || pano.ImageHeight <= 0)
                throw new InvalidOperationException("Google's description of the panorama is missing its ID or size.");
            return pano;
        }

        /// <summary>Reads Google's JSON answer, or throws with Google's own explanation if the request failed.</summary>
        private static JObject Parse(HeronHttp.Answer answer, string what)
        {
            JObject json = null;
            try { json = JObject.Parse(answer.Text); } catch (Newtonsoft.Json.JsonException) { }
            if (answer.Ok && json != null) return json;
            ///Google's errors look like {"error": {"code": 403, "message": "...", "status": "PERMISSION_DENIED"}}
            string message = (string)json?["error"]?["message"];
            throw new InvalidOperationException(what + " failed (HTTP " + answer.Status + ")" + (string.IsNullOrEmpty(message) ? "." : ": " + message));
        }

        ///Panorama IDs can hold - and _, which are fine in file names; anything else is replaced
        private static string Safe(string text) => new string(text.Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : 'x').ToArray());
    }
}
