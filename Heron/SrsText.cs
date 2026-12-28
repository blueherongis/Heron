// How a coordinate system is written: its short name for messages, and the way ArcGIS services want it.
//
// Most systems have a number from the EPSG list, such as EPSG:32610 for UTM zone 10. Some have a number from Esri's list instead,
// such as ESRI:102003. Others have no number at all: one you made for your own site, or one from a .prj file. All of them work in
// Heron. The number is only a short way to name a system, so nothing should stop when there isn't one.

using OSGeo.OSR;

namespace Heron
{
    internal static class SrsText
    {
        /// <summary>A short name: EPSG:32610, ESRI:102003, or the system's own name if it has no number.</summary>
        public static string Label(SpatialReference srs)
        {
            string code = srs.GetAuthorityCode(null), list = srs.GetAuthorityName(null);
            if (!string.IsNullOrEmpty(code)) return (string.IsNullOrEmpty(list) ? "EPSG" : list) + ":" + code;
            string name = srs.GetName();
            // GDAL's own words for a system without a name
            if (string.IsNullOrWhiteSpace(name) || name == "unknown" || name == "unnamed") return "Custom SRS";
            return name;
        }

        /// <summary>True if ArcGIS services know the system by a number. They use the EPSG and Esri numbers.</summary>
        public static bool HasArcGisNumber(SpatialReference srs)
        {
            string list = srs.GetAuthorityName(null);
            return (list == "EPSG" || list == "ESRI") && int.TryParse(srs.GetAuthorityCode(null), out _);
        }

        /// <summary>
        /// The system for the address of an ArcGIS service, such as for its inSR, outSR, bboxSR and imageSR: its number, or if it has
        /// none its full description, the way Esri writes it. Safe to put in a web address as it is.
        /// </summary>
        public static string ForArcGis(SpatialReference srs)
        {
            if (HasArcGisNumber(srs)) return srs.GetAuthorityCode(null);
            srs.ExportToWkt(out string wkt, new[] { "FORMAT=WKT1_ESRI" });
            return System.Uri.EscapeDataString("{\"wkt\":" + Newtonsoft.Json.JsonConvert.ToString(wkt) + "}");
        }
    }
}
