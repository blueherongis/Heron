// UTM divides the world into 60 zones of 6 degrees, from west to east.  Each zone is a map of its own, in meters and nearly true to scale.

using System;

namespace Heron.Osm
{
    internal static class Utm
    {
        /// <summary>The zone of a place, from 1 to 60.</summary>
        public static int Zone(double lon, double lat)
        {
            // A few zones are wider or narrower, so that southwest Norway and Svalbard are not cut in two
            if (lat >= 56 && lat < 64 && lon >= 3 && lon < 12) return 32;
            if (lat >= 72 && lat <= 84 && lon >= 0 && lon < 42) return lon < 9 ? 31 : lon < 21 ? 33 : lon < 33 ? 35 : 37;
            return Math.Min(60, (int)Math.Floor((lon + 180) / 6) + 1);
        }

        /// <summary>The EPSG code of a zone, for WGS84.  North and south of the equator have different ones.</summary>
        public static int Epsg(int zone, double lat) => (lat < 0 ? 32700 : 32600) + zone;

        /// <summary>How many degrees east of the middle of a zone a place is.  Negative to the west, and never more than half the world.</summary>
        public static double FromMiddle(double lon, int zone) => Math.IEEERemainder(lon - (zone * 6 - 183), 360);
    }
}
