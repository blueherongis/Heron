// How large an image an ArcGIS REST raster service can give for a boundary (issue #49).
// Get REST Raster asks a service for an image of a set size in pixels. When that is finer than the imagery the service
// has at that spot, or larger than its largest image, the service fails (often with an HTTP 500 error) instead of
// giving a smaller image. This class works out the largest size that will work, so Get REST Raster can download the
// finest image there is and warn that it couldn't give the size asked for.
//
// Get REST Raster first asks for the size the user wants. Only when the service answers with no image does it come here.
// For tiled map services that list "Tilemap" in their capabilities (their description, the URL with "?f=json"), it finds
// the finest zoom level with imagery at the boundary's center. The tilemap answers "is there a tile here?" for one level
// at a time, so a binary search over the levels finds the finest one in about five requests. Each level has a resolution
// (map units per pixel), which gives the most pixels that make sense across the boundary.
// Services without a tilemap (image services, untiled map services) get smaller sizes tried instead (see RESTRasterSRS.cs).
// A size larger than the service's largest image needs nothing here: the service gives its largest instead, and
// Get REST Raster says so.

using Newtonsoft.Json.Linq;
using Rhino.Geometry;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Heron
{
    public static class RestRasterLimits
    {
        /// <summary>What a service says about where it has imagery.</summary>
        public class ServiceInfo
        {
            public bool HasTilemap;           ///true when the service can say where it has tiles
            public int TileWkid;              ///the spatial reference the tiles are in, as an EPSG code
            public double OriginX, OriginY;   ///top left corner of the tiling, in tile map units
            public int TileRows, TileCols;    ///pixels per tile
            public List<(int Level, double Resolution)> Levels = new List<(int, double)>();  ///coarsest first
        }

        /// <summary>The finest image size that will work, and why it is smaller than asked for, if it is.</summary>
        public class Limit
        {
            public double Width, Height;      ///pixels to ask for
            public string Reason;             ///null when the size asked for works
        }

        ///Service descriptions, kept for the session so each service is only asked once
        private static readonly ConcurrentDictionary<string, ServiceInfo> _services = new ConcurrentDictionary<string, ServiceInfo>();

        /// <summary>
        /// The service's base address, without "/export?" or "/exportImage?", for example
        /// https://server.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer
        /// </summary>
        public static string ServiceBase(string url)
        {
            string u = url.Split('?')[0].TrimEnd('/');
            foreach (var op in new[] { "/exportImage", "/export" })
                if (u.EndsWith(op, StringComparison.OrdinalIgnoreCase)) return u.Substring(0, u.Length - op.Length);
            return u;
        }

        /// <summary>The service's description, or null if it can't be read.</summary>
        public static ServiceInfo GetServiceInfo(string url)
        {
            string serviceBase = ServiceBase(url);
            if (_services.TryGetValue(serviceBase, out var cached)) return cached;
            ServiceInfo info = null;
            try
            {
                var json = JObject.Parse(HeronHttp.GetString(serviceBase + "?f=json", 20));
                info = new ServiceInfo();
                var tileInfo = json["tileInfo"];
                string capabilities = (string)json["capabilities"] ?? "";
                if (tileInfo != null && capabilities.IndexOf("Tilemap", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    ///"latestWkid" is the EPSG code (3857); "wkid" can be Esri's own (102100), which GDAL may not know
                    var sr = tileInfo["spatialReference"];
                    info.TileWkid = (int?)sr?["latestWkid"] ?? (int?)sr?["wkid"] ?? 0;
                    info.OriginX = (double)tileInfo["origin"]["x"];
                    info.OriginY = (double)tileInfo["origin"]["y"];
                    info.TileRows = (int)tileInfo["rows"];
                    info.TileCols = (int)tileInfo["cols"];
                    info.Levels = tileInfo["lods"].Select(l => ((int)l["level"], (double)l["resolution"])).OrderBy(l => l.Item1).ToList();
                    info.HasTilemap = info.TileWkid > 0 && info.Levels.Count > 0;
                }
            }
            catch (Exception) { info = null; }
            ///Not kept when it failed, so a later solve can try again
            if (info != null) _services[serviceBase] = info;
            return info;
        }

        /// <summary>
        /// The finest image the service can give for a box in the Heron SRS, from its tilemap: the size asked for, shrunk to
        /// the finest imagery at the box's center.  Reason is null when the tilemap can't say (no tilemap, or no answer).
        /// Only used after the service has said it has no image at the size asked for: some maps (National Geographic,
        /// USA Topo) draw finer than their tiles, so the tilemap alone would shrink images that would have worked.
        /// </summary>
        /// <param name="url">The REST URL from the component.</param>
        /// <param name="box">The boundary's box in the Heron SRS.</param>
        /// <param name="heronSrs">The Heron SRS.</param>
        /// <param name="width">Pixels across asked for.</param>
        /// <param name="height">Pixels down asked for.</param>
        public static Limit FinestSize(string url, BoundingBox box, OSGeo.OSR.SpatialReference heronSrs, double width, double height)
        {
            var limit = new Limit { Width = width, Height = height };
            var info = GetServiceInfo(url);
            if (info == null || !info.HasTilemap || width <= 0 || height <= 0) return limit;
            try { FinestImagery(url, info, box, heronSrs, limit); }
            catch (Exception) { limit.Width = width; limit.Height = height; limit.Reason = null; }
            return limit;
        }

        /// <summary>Shrinks the size in limit when it is finer than the finest imagery at the box's center.</summary>
        private static void FinestImagery(string url, ServiceInfo info, BoundingBox box, OSGeo.OSR.SpatialReference heronSrs, Limit limit)
        {
            ///The box's corners and center in the tiles' spatial reference
            ///Longitude before latitude on both sides, as the box and the tiles use them.  A copy of the Heron SRS, so the component's is left as it was
            using var tileSrs = new OSGeo.OSR.SpatialReference("");
            if (tileSrs.ImportFromEPSG(info.TileWkid) != 0) return;
            tileSrs.SetAxisMappingStrategy(OSGeo.OSR.AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
            using var fromSrs = heronSrs.Clone();
            fromSrs.SetAxisMappingStrategy(OSGeo.OSR.AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
            using var toTiles = new OSGeo.OSR.CoordinateTransformation(fromSrs, tileSrs);
            double[] lo = { box.Min.X, box.Min.Y, 0 };
            double[] hi = { box.Max.X, box.Max.Y, 0 };
            double[] mid = { (box.Min.X + box.Max.X) / 2, (box.Min.Y + box.Max.Y) / 2, 0 };
            toTiles.TransformPoint(lo); toTiles.TransformPoint(hi); toTiles.TransformPoint(mid);
            double boxWidth = Math.Abs(hi[0] - lo[0]);
            if (!(boxWidth > 0)) return;

            ///Is there a tile at the center at this level?  Asks the service's tilemap for one tile
            string serviceBase = ServiceBase(url);
            bool HasTile(int i)
            {
                var (level, res) = info.Levels[i];
                long col = (long)Math.Floor((mid[0] - info.OriginX) / (res * info.TileCols));
                long row = (long)Math.Floor((info.OriginY - mid[1]) / (res * info.TileRows));
                var answer = JObject.Parse(HeronHttp.GetString($"{serviceBase}/tilemap/{level}/{row}/{col}/1/1?f=json", 10));
                var data = answer["data"] as JArray;
                return data != null && data.Count > 0 && (int)data[0] == 1;
            }

            ///Binary search for the finest level with a tile.  The coarser levels cover everything the finer ones do,
            ///so the levels with imagery are a run from the coarsest up to some level
            int last = info.Levels.Count - 1;
            if (HasTile(last)) return;     ///imagery at every level: nothing to limit
            int good = -1, bad = last;
            int low = 0;
            while (low < bad)
            {
                int m = (low + bad) / 2;
                if (HasTile(m)) { good = m; low = m + 1; } else bad = m;
            }
            if (good < 0) return;          ///no imagery found at all: let the service answer as it would

            ///The finest imagery's map units per pixel, against what the size asked for means
            double finest = info.Levels[good].Resolution;
            double asked = boxWidth / limit.Width;
            if (asked >= finest * 0.999) return;   ///already as coarse as the imagery, or coarser

            double scale = asked / finest;
            limit.Width = Math.Floor(limit.Width * scale);
            limit.Height = Math.Floor(limit.Height * scale);

            ///Say the resolution in meters where that is easy: Web Mercator stretches distances by 1 / cos(latitude)
            string perPixel = "";
            if (info.TileWkid == 3857)
            {
                double lat = Math.Atan(Math.Sinh(mid[1] / 6378137.0));
                perPixel = $", about {finest * Math.Cos(lat):0.##} m per pixel";
            }
            else if (tileSrs.IsProjected() == 1 && Math.Abs(tileSrs.GetLinearUnits() - 1.0) < 1e-9)
            {
                perPixel = $", about {finest:0.##} m per pixel";
            }
            limit.Reason = $"the service's finest imagery here is level {info.Levels[good].Level}{perPixel}";
        }
    }
}
