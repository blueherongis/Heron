// Opens and describes the raster sources people give to Gdal Info, Gdal Translate, Gdal Warp, Import Raster and Import Topo.
//
// Most sources are files, but two kinds are on the web:
//   - A layer of an online map service, such as "WMS:https://...&LAYERS=roads...", which Get OGC Service Layers gives. GDAL opens it
//     as one enormous image and downloads only the parts that are used.
//   - A complete GetMap address, "https://...REQUEST=GetMap&...&WIDTH=600&HEIGHT=600", which asks for one finished picture. It is
//     downloaded as it is.

using System;
using System.Collections.Generic;
using System.Linq;
using OSGeo.GDAL;

namespace Heron
{
    internal static class RasterSource
    {
        /// <summary>
        /// Opens a raster for reading. GDAL's WMS driver would also take a complete GetMap address and turn it into an enormous
        /// image of the whole service, so for such an address every driver except that one is allowed. GDAL then downloads the
        /// picture and opens it as the PNG, JPEG or TIFF it is.
        /// </summary>
        public static Dataset Open(string source)
        {
            string s = (source ?? "").Trim();
            bool picture = s.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                && s.IndexOf("REQUEST=GetMap", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!picture) return Gdal.Open(source, Access.GA_ReadOnly);

            string[] drivers = Enumerable.Range(0, Gdal.GetDriverCount()).Select(i => Gdal.GetDriver(i).ShortName).Where(n => n != "WMS").ToArray();
            return Gdal.OpenEx(s, (uint)GdalConst.OF_RASTER, drivers, null, null);
        }

        /// <summary>True for an online map service that GDAL opens as one enormous image.</summary>
        public static bool IsOnlineService(Dataset raster)
        {
            string driver = raster.GetDriver()?.ShortName;
            return driver == "WMS" || driver == "WMTS" || driver == "WCS";
        }

        /// <summary>
        /// Text describing a raster, as gdalinfo writes it. For files it includes statistics, such as the lowest and highest
        /// value, which GDAL works out by reading every pixel. For an online service that would mean downloading all of it, which
        /// freezes Rhino, so there the statistics are left out.
        /// </summary>
        /// <param name="madeFrom">For a raster stitched together from several sources: those sources.</param>
        public static string Info(Dataset raster, IEnumerable<string> madeFrom = null)
        {
            bool online = IsOnlineService(raster) || (madeFrom != null && madeFrom.Any(s =>
                new[] { "WMS:", "WMTS:", "WCS:" }.Any(p => s != null && s.StartsWith(p, StringComparison.OrdinalIgnoreCase))));
            return Gdal.GDALInfo(raster, new GDALInfoOptions(online ? Array.Empty<string>() : new[] { "-stats" }));
        }
    }
}
