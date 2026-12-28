// Vertical datums: what "height" means in what Heron gives back.
//
// Google 3D Tiles, Cesium terrain and Cesium point clouds hold heights above the WGS84 ellipsoid, a smooth mathematical shape
// of the Earth. People want heights above sea level instead, and there are several definitions of that:
//   - EGM2008 (EPSG:3855): a worldwide model of mean sea level. Heron's default.
//   - NAVD88 (EPSG:5703): the official US heights, used by USGS data (3DEP lidar, the USGS topography services). It was fixed
//     to a survey in 1988, not to global sea level, so it is 0.5 m to over 1 m above EGM2008, depending on where you are.
//   - The WGS84 ellipsoid itself (EPSG:4979): no sea level at all, the heights GPS gives.  For comparing with GPS or drone
//     surveys; elsewhere they are tens of meters from the heights on maps (32 m in San Francisco, -4.6 m in Melbourne).
//   - Any other vertical datum PROJ knows, such as AHD in Australia (EPSG:5711), ODN in Great Britain (5701), NAP in the
//     Netherlands (5709) or DHHN2016 in Germany (7837).  Each is its country's own version of sea level, a few centimeters
//     to a few meters from EGM2008.  Where PROJ has no grid for the datum or the place, heights stay EGM2008, with a warning.
// Set SRS picks one by adding its code after a "+": "EPSG:26910+5703" is UTM zone 10N with NAVD88 heights.
//
// The grids that hold these models are not shipped with Heron. PROJ (the part of GDAL that converts coordinates) downloads
// only the small pieces a place needs from its official server, cdn.proj.org, and keeps them in its own cache, so a place
// needs internet only the first time. See GdalConfiguration.Configure, which turns this on.
//   - EGM2008: us_nga_egm08_25.tif (the whole grid is 80 MB; a project needs a few pieces of it).
//   - NAVD88: NOAA's GEOID18 for the lower 48 states and GEOID12B for Alaska, which PROJ picks by itself.
//   - Other datums: their national geoid grids (such as AUSGeoid2020 or OSGM15), also picked by PROJ.
//
// How a NAVD88 height is found: GEOID18 is measured from the NAD83(2011) ellipsoid, not the WGS84 one, and the two are about
// half a meter apart in places. So PROJ first converts from WGS84 (taken as ITRF2014, which it matches to within centimeters)
// to NAD83(2011), with the official transformation, and then applies GEOID18. Both steps are one PROJ conversion here: from
// EPSG:7912 (ITRF2014, 3D) to EPSG:6318+5703 (NAD83(2011) with NAVD88 heights).  Other datums are found from WGS84 directly
// (EPSG:4979 to EPSG:4326 plus the datum), which is within a few centimeters for datums tied to modern frames such as
// GDA2020 or ETRS89.  Rough "ballpark" conversions, which would just leave the height alone, are not allowed, so a datum or
// place PROJ has no grid for is found and reported instead of silently giving EGM2008 heights under another name.

using System;
using System.Collections.Generic;

namespace Heron
{
    /// <summary>The vertical datums Heron can give heights in, by EPSG code.</summary>
    internal static class VerticalDatums
    {
        public const int Egm2008 = 3855;
        public const int Navd88 = 5703;
        /// <summary>NAVD88 has its own codes for heights in feet (US survey feet and international feet).  The zero is the same, so
        /// these become plain NAVD88; the unit is kept apart (see <see cref="FromSrs"/>).</summary>
        public static int WithoutUnit(int code) => code == 6360 || code == 8228 ? Navd88 : code;
        public const int Ellipsoid = 4979;
        /// <summary>EGM96, the older worldwide sea level model that SRTM, ALOS and NASADEM heights use.</summary>
        public const int Egm96 = 5773;

        /// <summary>The EGM2008 grid, by its name on PROJ's server: PROJ downloads the pieces it needs.</summary>
        public const string Egm2008Grid = "us_nga_egm08_25.tif";

        /// <summary>
        /// Common names of vertical datums, so Set SRS can take "+NAVD88" instead of "+5703".  Case and spaces don't matter.
        /// Names not here are looked up in PROJ's database (see <see cref="FromName"/>).
        /// </summary>
        private static readonly Dictionary<string, int> _byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["EGM2008"] = Egm2008, ["EGM08"] = Egm2008, ["EGM96"] = Egm96,
            ["Ellipsoid"] = Ellipsoid, ["WGS84"] = Ellipsoid, ["GPS"] = Ellipsoid,
            ["NAVD88"] = Navd88, ["NGVD29"] = 7968, ["PRVD02"] = 6641, ["VIVD09"] = 6642, ["GUVD04"] = 6644, ["ASVD02"] = 6643, ["NMVD03"] = 6640,
            ["CGVD2013"] = 6647, ["CGVD28"] = 5713,
            ["AHD"] = 5711, ["AVWS"] = 9458, ["NZVD2016"] = 7839,
            ["ODN"] = 5701, ["NAP"] = 5709, ["DHHN2016"] = 7837, ["DHHN92"] = 5783, ["NGF-IGN69"] = 5720, ["IGN69"] = 5720,
            ["LN02"] = 5728, ["LHN95"] = 5729, ["Alicante"] = 5782, ["RH2000"] = 5613, ["NN2000"] = 5941, ["N2000"] = 3900,
            ["EVRF2019"] = 9389, ["EVRF2007"] = 5621, ["JGD2011"] = 6695,
        };

        /// <summary>The short name Set SRS shows for a datum, such as "NAVD88" for 5703, or its EPSG code if it has none.</summary>
        public static string ShortName(int code)
        {
            if (code == Ellipsoid) return "Ellipsoid";
            foreach (var pair in _byName) if (pair.Value == code) return pair.Key;
            return code.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// The EPSG code for a vertical datum's name, such as 5703 for "NAVD88", or -1 if it isn't known.  Common names are in the
        /// list above; others are looked up in PROJ's database by the vertical system's name, such as "Ostend height".
        /// </summary>
        public static int FromName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return -1;
            string key = name.Replace(" ", "");
            if (_byName.TryGetValue(key, out int code)) return code;
            if (key.EndsWith("height", StringComparison.OrdinalIgnoreCase) && _byName.TryGetValue(key.Substring(0, key.Length - 6), out code)) return code;
            try
            {
                ///Look the name up in PROJ's own database of coordinate systems (proj.db, an SQLite file GDAL can read), as
                ///"Ostend height" or just "Ostend"
                Heron.GdalConfiguration.Configure();
                string db = System.IO.Path.Combine(OSGeo.GDAL.Gdal.GetConfigOption("PROJ_LIB", "") ?? "", "proj.db");
                if (!System.IO.File.Exists(db)) return -1;
                string clean = name.Trim().Replace("'", "''");
                using (var ds = OSGeo.OGR.Ogr.Open(db, 0))
                using (var rows = ds?.ExecuteSQL("SELECT code FROM vertical_crs WHERE auth_name = 'EPSG' AND deprecated = 0 AND " +
                    "(name = '" + clean + "' COLLATE NOCASE OR name = '" + clean + " height' COLLATE NOCASE) LIMIT 1", null, ""))
                {
                    var row = rows?.GetNextFeature();
                    if (row != null && int.TryParse(row.GetFieldAsString(0), out code)) { row.Dispose(); return code; }
                }
            }
            catch (Exception) { }
            return -1;
        }

        /// <summary>True for EGM2008, the ellipsoid, and any vertical coordinate system PROJ knows by its EPSG code.</summary>
        public static bool IsSupported(int code)
        {
            if (code == Egm2008 || code == Navd88 || code == Ellipsoid) return true;
            if (code <= 0) return false;
            try
            {
                using (var srs = new OSGeo.OSR.SpatialReference(""))
                    return srs.ImportFromEPSG(code) == 0 && srs.IsVertical() == 1;
            }
            catch (Exception) { return false; }
        }

        private static readonly Dictionary<int, string> _names = new Dictionary<int, string>();

        /// <summary>A short name, such as "NAVD88" or "AHD height (EPSG:5711)".</summary>
        public static string Name(int code)
        {
            if (code == Egm2008) return "EGM2008";
            if (code == Navd88) return "NAVD88";
            if (code == Ellipsoid) return "WGS84 ellipsoid";
            if (code == Egm96) return "EGM96";
            lock (_names)
            {
                if (_names.TryGetValue(code, out string name)) return name;
                name = "EPSG:" + code;
                try
                {
                    using (var srs = new OSGeo.OSR.SpatialReference(""))
                        if (srs.ImportFromEPSG(code) == 0) name = srs.GetName() + " (EPSG:" + code + ")";
                }
                catch (Exception) { }
                return _names[code] = name;
            }
        }

        /// <summary>
        /// A line for a component's Info output saying what the heights are, for the heights set in Set SRS at a place (such as the
        /// EarthAnchorPoint).  warning is set, and the line says so, if the datum set has no grid for the place.
        /// </summary>
        public static string Describe(double lon, double lat, out string warning)
        {
            warning = null;
            int code = HeronSRS.Instance.VerticalDatum;
            ///Every conversion goes through EGM2008, whose grid PROJ downloads in pieces from cdn.proj.org.  If it can't get the
            ///piece for this place (no internet, a firewall or proxy, or missing certificates), say so plainly, because the
            ///heights that depend on it (such as Google 3D Tiles) can't be worked out.
            if (!EgmGridAvailable(lon, lat))
            {
                warning = "Heron couldn't get the EGM2008 grid for this place from PROJ's server (cdn.proj.org), so heights can't be " +
                    "converted. Check the internet connection, or whether a firewall or proxy blocks cdn.proj.org." + ProjSaid;
                return "Vertical datum: unknown (EGM2008 grid not available)";
            }
            if (code == Ellipsoid) return "Vertical datum: above the WGS84 ellipsoid, as GPS gives them (no sea level)";
            if (code == Egm2008) return "Vertical datum: EGM2008 (worldwide sea level)";
            using (var offset = new HeightOffset(code))
            {
                if (offset.TryAt(lon, lat, out double d))
                {
                    string amount = Math.Abs(d).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " m " + (d >= 0 ? "above" : "below") + " EGM2008 here";
                    return code == Navd88 ? "Vertical datum: NAVD88 (US heights, from NOAA's GEOID18), " + amount : "Vertical datum: " + Name(code) + ", " + amount;
                }
            }
            warning = Name(code) + " heights are set in Set SRS, but PROJ has no grid for it at this place" +
                (code == Navd88 ? " (NAVD88 covers the lower 48 states and Alaska)" : "") + ", so heights are EGM2008.";
            return "Vertical datum: EGM2008 (no " + Name(code) + " grid here)";
        }

        /// <summary>The last error PROJ or GDAL gave when a grid wasn't available, to show in warnings.  Null if none.</summary>
        internal static string LastGridError;

        /// <summary>" PROJ said: ..." for the end of a warning, or nothing.</summary>
        internal static string ProjSaid => string.IsNullOrEmpty(LastGridError) ? "" : " (PROJ said: " + LastGridError + ")";

        /// <summary>Whether PROJ can get the EGM2008 grid at a place: the ellipsoid's height above EGM2008 comes out as a number.</summary>
        public static bool EgmGridAvailable(double lon, double lat)
        {
            try { using (var offset = new HeightOffset(Ellipsoid)) return offset.TryAt(lon, lat, out _); }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// The vertical datum a file's coordinate system gives its heights in, by EPSG code, or 0 if it doesn't say.  A compound
        /// system ("EPSG:4326+5773") names it; a 3D geographic one (EPSG:4979) means heights above the ellipsoid.  units is the
        /// length of the heights' unit in meters (0.3048 for feet).
        /// </summary>
        public static int FromSrs(OSGeo.OSR.SpatialReference srs, out double units)
        {
            units = 1;
            if (srs == null) return 0;
            try
            {
                if (srs.IsVertical() == 1)
                {
                    double u = srs.GetTargetLinearUnits("VERT_CS");
                    if (u > 0) units = u;
                    return int.TryParse(srs.GetAuthorityCode("VERT_CS"), out int code) ? WithoutUnit(code) : 0;
                }
                if (srs.IsGeographic() == 1 && srs.GetAxesCount() == 3) return Ellipsoid;
            }
            catch (Exception) { }
            return 0;
        }

        /// <summary>
        /// The vertical datum of the heights a topography service gives, from its URL, or 0 if not known: NAVD88 for the USGS,
        /// EGM96 for SRTM, ALOS and NASADEM, EGM2008 for Copernicus, and the ellipsoid for OpenTopography's "_E" versions.
        /// </summary>
        public static int ForTopoUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return 0;
            if (url.IndexOf("nationalmap.gov", StringComparison.OrdinalIgnoreCase) >= 0) return Navd88;
            var m = System.Text.RegularExpressions.Regex.Match(url, @"demtype=([A-Za-z0-9_]+)");
            if (!m.Success) return 0;
            string dem = m.Groups[1].Value.ToUpperInvariant();
            if (dem.EndsWith("_E")) return Ellipsoid;
            if (dem.StartsWith("COP")) return Egm2008;
            if (dem.StartsWith("SRTM") || dem.StartsWith("AW3D") || dem.StartsWith("NASADEM")) return Egm96;
            return 0;
        }

        /// <summary>
        /// Writes a vertical datum into a GeoTIFF that doesn't name one yet, so Import Topo knows its heights (and so do other
        /// programs, such as QGIS).  "EPSG:4326" becomes "EPSG:4326+5703", or EPSG:4979 for the ellipsoid.  Does nothing if the
        /// file already names one or the datum isn't known.
        /// </summary>
        public static void WriteToGeoTiff(string path, int datum)
        {
            if (datum == 0 || !System.IO.File.Exists(path)) return;
            try
            {
                ///OpenTopography sends cloud-optimized GeoTIFFs, which GDAL won't change unless told that losing the
                ///cloud-optimized layout is fine (it is: the file is still a valid GeoTIFF, read whole by Import Topo)
                using (var ds = OSGeo.GDAL.Gdal.OpenEx(path, (uint)(OSGeo.GDAL.GdalConst.OF_RASTER | OSGeo.GDAL.GdalConst.OF_UPDATE),
                    new[] { "GTiff" }, new[] { "IGNORE_COG_LAYOUT_BREAK=YES" }, null))
                {
                    string wkt = ds?.GetProjection();
                    if (string.IsNullOrEmpty(wkt)) return;
                    using (var horizontal = new OSGeo.OSR.SpatialReference(wkt))
                    {
                        if (FromSrs(horizontal, out _) != 0) return;
                        using (var srs = new OSGeo.OSR.SpatialReference(""))
                        {
                            if (datum == Ellipsoid)
                            {
                                ///Only a WGS84 longitude and latitude can simply become WGS84 with ellipsoid heights
                                if (horizontal.GetAuthorityCode(null) != "4326") return;
                                srs.ImportFromEPSG(Ellipsoid);
                            }
                            else
                            {
                                using (var vertical = new OSGeo.OSR.SpatialReference(""))
                                {
                                    if (vertical.ImportFromEPSG(datum) != 0) return;
                                    srs.SetCompoundCS(horizontal.GetName() + " + " + vertical.GetName(), horizontal, vertical);
                                }
                            }
                            ds.SetSpatialRef(srs);
                            ds.FlushCache();
                        }
                    }
                }
            }
            catch (Exception) { }
        }

        /// <summary><see cref="Describe(double, double, out string)"/> at the EarthAnchorPoint.</summary>
        public static string Describe(out string warning)
        {
            var e = Rhino.RhinoDoc.ActiveDoc?.EarthAnchorPoint;
            if (e == null) { warning = null; return "Vertical datum: " + Name(HeronSRS.Instance.VerticalDatum); }
            return Describe(e.EarthBasepointLongitude, e.EarthBasepointLatitude, out warning);
        }
    }

    /// <summary>
    /// How much higher a place's height is in another datum than in EGM2008 (that datum's height minus the EGM2008 height), to
    /// turn one into the other.  For NAVD88 about +0.9 m in San Francisco; for the ellipsoid it is the geoid height (sea level
    /// above the ellipsoid), -32 m in San Francisco; for AHD about -0.1 m in Melbourne.  The difference changes slowly, so it is worked out by PROJ at the corners of
    /// a grid of 1/60 of a degree (about 1.8 km) and in between it is blended (bilinear interpolation): far quicker than asking
    /// PROJ for every point, and within a few millimeters.  Zero where PROJ has no grid for the datum, which <see cref="OutsideGrids"/> says.
    /// One for each thread: GDAL objects must not be shared between threads.
    /// </summary>
    internal sealed class HeightOffset : IDisposable
    {
        private readonly int _datum;

        /// <summary>datum is the EPSG code of a vertical datum (not EGM2008), or <see cref="VerticalDatums.Ellipsoid"/>.</summary>
        public HeightOffset(int datum) { _datum = VerticalDatums.WithoutUnit(datum); }

        private const double Cell = 1.0 / 60;
        private OSGeo.OSR.CoordinateTransformation _toNavd, _toNad83, _toEgm;
        private OSGeo.OSR.SpatialReference _itrf, _navd, _nad83, _wgs, _egm, _other;
        private OSGeo.OSR.CoordinateTransformation _toOther;            // to any other datum
        private double _otherUnits = 1;                                 // meters in its height unit: 0.3048 for one in feet
        private OSGeo.OSR.CoordinateTransformationOptions _options;
        private readonly Dictionary<long, double> _corners = new Dictionary<long, double>();

        /// <summary>True once a place outside the NAVD88 grids was asked for.</summary>
        public bool OutsideGrids { get; private set; }

        /// <summary>NAVD88 height minus EGM2008 height at a place, in meters.</summary>
        public double At(double lon, double lat) => TryAt(lon, lat, out double value) ? value : 0;

        /// <summary>The same as <see cref="At"/>, but false where PROJ has no grid for the datum.</summary>
        public bool TryAt(double lon, double lat, out double value)
        {
            double fx = lon / Cell, fy = lat / Cell;
            int i = (int)Math.Floor(fx), j = (int)Math.Floor(fy);
            double u = fx - i, v = fy - j;
            double a = Corner(i, j), b = Corner(i + 1, j), c = Corner(i, j + 1), d = Corner(i + 1, j + 1);
            ///Where a corner is outside the grids (NaN), the whole cell is left unchanged
            if (double.IsNaN(a) || double.IsNaN(b) || double.IsNaN(c) || double.IsNaN(d)) { OutsideGrids = true; value = 0; return false; }
            value = (a * (1 - u) + b * u) * (1 - v) + (c * (1 - u) + d * u) * v;
            return true;
        }

        /// <summary>The difference at one grid corner, worked out once and kept.  NaN where PROJ has no grid for the datum.</summary>
        private double Corner(int i, int j)
        {
            ///The two corner numbers in one, as the key of the table
            long key = ((long)i << 32) ^ (uint)j;
            if (_corners.TryGetValue(key, out double value)) return value;
            if (_toEgm == null) Open();
            double lon = i * Cell, lat = j * Cell;
            try
            {
                ///All three start from a height of 0 on the WGS84 ellipsoid at this place
                var navd = new[] { lon, lat, 0.0 };
                var nad83 = new[] { lon, lat, 0.0 };
                if (_datum == VerticalDatums.Navd88) { _toNavd.TransformPoint(navd); _toNad83.TransformPoint(nad83); }
                else if (_datum != VerticalDatums.Ellipsoid)
                {
                    ///Any other datum: straight from WGS84.  If PROJ has no grid here it fails (ballpark isn't allowed), and the
                    ///catch below marks the corner as outside the grids.
                    if (_toOther == null) throw new InvalidOperationException("No conversion to " + VerticalDatums.Name(_datum));
                    _toOther.TransformPoint(navd);
                    ///Some datums give heights in feet, and everything here is in meters
                    navd[2] *= _otherUnits;
                }
                var egm = new[] { lon, lat, 0.0 };
                _toEgm.TransformPoint(egm);
                if (double.IsInfinity(egm[2])) value = double.NaN;
                ///The ellipsoid height here is 0, so the ellipsoid height minus the EGM2008 height is just minus the EGM2008 height
                else if (_datum == VerticalDatums.Ellipsoid) value = -egm[2];
                else if (_datum != VerticalDatums.Navd88)
                    value = double.IsInfinity(navd[2]) || double.IsNaN(navd[2]) ? double.NaN : navd[2] - egm[2];
                else
                {
                    ///Outside the grids PROJ still converts, but only to NAD83 without any geoid: then the height is the same as
                    ///the NAD83 height alone, and there is no NAVD88 height here
                    bool noGeoid = Math.Abs(navd[2] - nad83[2]) < 1e-6;
                    value = noGeoid || double.IsInfinity(navd[2]) ? double.NaN : navd[2] - egm[2];
                }
            }
            catch (Exception ex) { value = double.NaN; VerticalDatums.LastGridError = ex.Message; }
            ///Keep what PROJ said about a failure (such as a download that didn't work), for the warnings
            if (double.IsNaN(value))
                try { string m = OSGeo.GDAL.Gdal.GetLastErrorMsg(); if (!string.IsNullOrWhiteSpace(m)) VerticalDatums.LastGridError = m.Trim(); } catch { }
            _corners[key] = value;
            return value;
        }

        private void Open()
        {
            _itrf = Srs("EPSG:7912");                // ITRF2014, longitude, latitude and ellipsoid height
            _navd = Srs("EPSG:6318+5703");           // NAD83(2011) with NAVD88 heights
            _nad83 = Srs("EPSG:6319");               // NAD83(2011), with ellipsoid heights
            _wgs = Srs("EPSG:4979");                 // WGS84, with ellipsoid heights
            _egm = Srs("+proj=longlat +datum=WGS84 +no_defs +geoidgrids=" + VerticalDatums.Egm2008Grid);
            _toNavd = new OSGeo.OSR.CoordinateTransformation(_itrf, _navd);
            _toNad83 = new OSGeo.OSR.CoordinateTransformation(_itrf, _nad83);
            _toEgm = new OSGeo.OSR.CoordinateTransformation(_wgs, _egm);
            if (_datum != VerticalDatums.Navd88 && _datum != VerticalDatums.Ellipsoid)
            {
                try
                {
                    _other = Srs("EPSG:4326+" + _datum);
                    double units = _other.GetTargetLinearUnits("VERT_CS");
                    if (units > 0) _otherUnits = units;
                    _options = new OSGeo.OSR.CoordinateTransformationOptions();
                    _options.SetBallparkAllowed(false);
                    _toOther = new OSGeo.OSR.CoordinateTransformation(_wgs, _other, _options);
                }
                ///No way at all from WGS84 to this datum: every place counts as outside its grids
                catch (Exception) { _toOther = null; }
            }
        }

        /// <summary>A coordinate system with longitude first and latitude second, whatever the EPSG definition says.</summary>
        private static OSGeo.OSR.SpatialReference Srs(string text)
        {
            var srs = new OSGeo.OSR.SpatialReference("");
            srs.SetFromUserInput(text);
            srs.SetAxisMappingStrategy(OSGeo.OSR.AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
            return srs;
        }

        public void Dispose()
        {
            foreach (var d in new IDisposable[] { _toNavd, _toNad83, _toEgm, _toOther, _options, _itrf, _navd, _nad83, _wgs, _egm, _other })
                try { d?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Moves points from today's WGS84 (as Google 3D Tiles and Cesium give them, which is in effect the worldwide frame ITRF2014)
    /// into the horizontal datum of the SRS set in Set SRS, where that datum is fixed to a continent: NAD83 in the US and
    /// Canada, ETRS89 in Europe, GDA94 or GDA2020 in Australia, and so on.  Those datums move with their continent, so over the
    /// years they have drifted from WGS84: in San Francisco NAD83(2011) is about 1.3 m east and 0.4 m south of it.  GDAL
    /// treats WGS84 and these datums as the same and doesn't move anything, so data surveyed in the local datum (such as USGS
    /// lidar) sits that far from Google 3D Tiles.  With this, the tiles follow the datum set in Set SRS instead.
    /// The shift is the difference between PROJ's proper conversion from ITRF2014 and GDAL's usual one from WGS84, so a
    /// datum GDAL already shifts properly (such as NAD27 or OSGB36) isn't shifted twice.  Nothing moves when Set SRS is
    /// WGS84, or where PROJ has no proper conversion.  Like <see cref="HeightOffset"/>, it is worked out at the corners of a
    /// 1/60 degree grid and blended in between.  One for each thread.
    /// </summary>
    internal sealed class FrameShift : IDisposable
    {
        private const double Cell = 1.0 / 60;
        private readonly string _heronWkt;
        private OSGeo.OSR.SpatialReference _itrf, _wgs, _target;
        private OSGeo.OSR.CoordinateTransformation _fromItrf, _fromWgs;
        private OSGeo.OSR.CoordinateTransformationOptions _options;
        private readonly Dictionary<long, (double lon, double lat, double h)> _corners = new Dictionary<long, (double, double, double)>();

        /// <summary>
        /// A shift for the Heron SRS (its WKT), or null if there is nothing to shift: no SRS, or one based on WGS84 itself.
        /// </summary>
        public static FrameShift For(OSGeo.OSR.SpatialReference heronSrs)
        {
            try
            {
                if (heronSrs == null) return null;
                using (var geog = heronSrs.CloneGeogCS())
                {
                    string datum = (geog.GetAttrValue("DATUM", 0) ?? "").ToUpperInvariant();
                    ///WGS84 itself, or its ensemble: Google's tiles are already in it
                    if (datum.Contains("WGS_1984") || datum.Contains("WGS 84") || datum.Contains("WORLD GEODETIC SYSTEM 1984")) return null;
                    ///Plain NAD83 (as in most US coordinate systems, such as UTM or state plane on NAD83) names no particular
                    ///version, and PROJ has no proper conversion to it from ITRF2014.  US data today is in its latest version,
                    ///NAD83(2011), so that stands in for it.
                    if (datum == "NORTH_AMERICAN_DATUM_1983")
                        using (var nad83 = new OSGeo.OSR.SpatialReference(""))
                        {
                            nad83.ImportFromEPSG(6318);
                            nad83.ExportToWkt(out string nad83Wkt, null);
                            return new FrameShift(nad83Wkt);
                        }
                    geog.ExportToWkt(out string wkt, null);
                    return new FrameShift(wkt);
                }
            }
            catch (Exception) { return null; }
        }

        private FrameShift(string geographicWkt) { _heronWkt = geographicWkt; }

        /// <summary>Longitude, latitude and ellipsoid height to add to a WGS84 point, at a place.  Zeros if PROJ can't say.</summary>
        public (double lon, double lat, double h) At(double lon, double lat)
        {
            double fx = lon / Cell, fy = lat / Cell;
            int i = (int)Math.Floor(fx), j = (int)Math.Floor(fy);
            double u = fx - i, v = fy - j;
            var a = Corner(i, j); var b = Corner(i + 1, j); var c = Corner(i, j + 1); var d = Corner(i + 1, j + 1);
            double Blend(double pa, double pb, double pc, double pd) => (pa * (1 - u) + pb * u) * (1 - v) + (pc * (1 - u) + pd * u) * v;
            return (Blend(a.lon, b.lon, c.lon, d.lon), Blend(a.lat, b.lat, c.lat, d.lat), Blend(a.h, b.h, c.h, d.h));
        }

        private (double lon, double lat, double h) Corner(int i, int j)
        {
            long key = ((long)i << 32) ^ (uint)j;
            if (_corners.TryGetValue(key, out var value)) return value;
            value = (0, 0, 0);
            try
            {
                if (_fromWgs == null) Open();
                double lon = i * Cell, lat = j * Cell;
                if (_fromItrf != null)
                {
                    var proper = new[] { lon, lat, 0.0 };
                    var usual = new[] { lon, lat, 0.0 };
                    _fromItrf.TransformPoint(proper);
                    _fromWgs.TransformPoint(usual);
                    var shift = (proper[0] - usual[0], proper[1] - usual[1], proper[2] - usual[2]);
                    ///Anything over 10 m isn't a drift between frames: leave it alone
                    bool sane = !double.IsNaN(shift.Item1) && !double.IsInfinity(shift.Item1) && Math.Abs(shift.Item1) < 1e-4 &&
                        Math.Abs(shift.Item2) < 1e-4 && Math.Abs(shift.Item3) < 10;
                    if (sane) value = shift;
                }
            }
            catch (Exception) { }
            _corners[key] = value;
            return value;
        }

        private void Open()
        {
            _itrf = Srs("EPSG:7912");               // ITRF2014, longitude, latitude and ellipsoid height
            _wgs = Srs("EPSG:4979");                // WGS84, longitude, latitude and ellipsoid height
            _target = new OSGeo.OSR.SpatialReference(_heronWkt);
            try { _target.PromoteTo3D(null); } catch { }
            _target.SetAxisMappingStrategy(OSGeo.OSR.AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
            _fromWgs = new OSGeo.OSR.CoordinateTransformation(_wgs, _target);
            _options = new OSGeo.OSR.CoordinateTransformationOptions();
            _options.SetBallparkAllowed(false);
            try { _fromItrf = new OSGeo.OSR.CoordinateTransformation(_itrf, _target, _options); }
            ///No proper conversion from ITRF2014 to this datum: nothing is shifted
            catch (Exception) { _fromItrf = null; }
        }

        private static OSGeo.OSR.SpatialReference Srs(string text)
        {
            var srs = new OSGeo.OSR.SpatialReference("");
            srs.SetFromUserInput(text);
            srs.SetAxisMappingStrategy(OSGeo.OSR.AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
            return srs;
        }

        public void Dispose()
        {
            foreach (var d in new IDisposable[] { _fromItrf, _fromWgs, _options, _itrf, _wgs, _target })
                try { d?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Turns the heights in a file or from a service into the heights set in Set SRS, for import components.  The file's
    /// coordinate system says which vertical datum its heights are in (see <see cref="VerticalDatums.FromSrs"/>); a file that
    /// doesn't say is left as it is.  Heights go first to EGM2008 (minus the file datum's difference from EGM2008), then to the
    /// datum set (plus its difference).  Where PROJ has no grid for the file's datum, heights are left as in the file; where it
    /// has none for the datum set, they are EGM2008.  Not for sharing between threads.
    /// </summary>
    internal sealed class HeightConverter : IDisposable
    {
        /// <summary>The file's vertical datum (0 if it doesn't say) and the one set in Set SRS.</summary>
        public readonly int Source, Target;
        private readonly double _units;
        private readonly HeightOffset _source, _target;
        private readonly OSGeo.OSR.SpatialReference _horizontal, _wgs;
        private readonly OSGeo.OSR.CoordinateTransformation _toWgs;
        private readonly double[] _p = new double[3];

        /// <summary>False when heights are left as they are: the file doesn't say its datum, or it is already the one set.</summary>
        public bool Converts => _toWgs != null;
        /// <summary>True if some heights were left as in the file, because PROJ has no grid there for the file's datum.</summary>
        public bool SourceOutside => _source != null && _source.OutsideGrids;
        /// <summary>True if some heights are EGM2008, because PROJ has no grid there for the datum set.</summary>
        public bool TargetOutside => _target != null && _target.OutsideGrids;

        /// <summary>srs is the file's coordinate system, in which <see cref="Convert"/> gets its points.</summary>
        public HeightConverter(OSGeo.OSR.SpatialReference srs, int target) : this(srs, VerticalDatums.FromSrs(srs, out double units), units, target) { }

        /// <summary>For a source whose datum is known some other way than its coordinate system (such as Mapbox's sea level).</summary>
        public HeightConverter(OSGeo.OSR.SpatialReference srs, int source, double units, int target)
        {
            Source = source; Target = target; _units = units > 0 ? units : 1;
            if (source == 0 || source == target || srs == null) return;
            try
            {
                ///Longitude and latitude of each point, to look up the grids: from the file's coordinate system without its heights
                _horizontal = srs.Clone();
                if (_horizontal.IsCompound() == 1) _horizontal.StripVertical();
                _horizontal.SetAxisMappingStrategy(OSGeo.OSR.AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
                _wgs = new OSGeo.OSR.SpatialReference("");
                _wgs.SetWellKnownGeogCS("WGS84");
                _wgs.SetAxisMappingStrategy(OSGeo.OSR.AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
                _toWgs = new OSGeo.OSR.CoordinateTransformation(_horizontal, _wgs);
                if (source != VerticalDatums.Egm2008) _source = new HeightOffset(source);
                if (target != VerticalDatums.Egm2008) _target = new HeightOffset(target);
            }
            catch (Exception) { _toWgs = null; }
        }

        /// <summary>The height set in Set SRS for a point given in the file's coordinate system and height unit.</summary>
        public double Convert(double x, double y, double z)
        {
            if (_toWgs == null || double.IsNaN(z)) return z;
            _p[0] = x; _p[1] = y; _p[2] = 0;
            try { _toWgs.TransformPoint(_p); } catch (Exception) { return z; }
            double h = z * _units;
            ///To EGM2008; outside the file datum's grids the height is left alone
            if (_source != null)
            {
                if (!_source.TryAt(_p[0], _p[1], out double s)) return z;
                h -= s;
            }
            ///Then to the datum set; outside its grids the height stays EGM2008
            if (_target != null && _target.TryAt(_p[0], _p[1], out double t)) h += t;
            return h / _units;
        }

        /// <summary>Converts many points' heights at once, in place (much quicker than one by one, for point clouds).</summary>
        public void Convert(double[] x, double[] y, double[] z, int count)
        {
            if (_toWgs == null || count == 0) return;
            ///Longitudes and latitudes of all the points in one go
            var lon = new double[count]; var lat = new double[count]; var h = new double[count];
            Array.Copy(x, lon, count); Array.Copy(y, lat, count);
            try { _toWgs.TransformPoints(count, lon, lat, h); } catch (Exception) { return; }
            for (int i = 0; i < count; i++)
            {
                if (double.IsNaN(z[i])) continue;
                double m = z[i] * _units;
                if (_source != null)
                {
                    if (!_source.TryAt(lon[i], lat[i], out double s)) continue;
                    m -= s;
                }
                if (_target != null && _target.TryAt(lon[i], lat[i], out double t)) m += t;
                z[i] = m / _units;
            }
        }

        /// <summary>Converts the heights of every point of a vector geometry (in the file's coordinate system), in place.</summary>
        public void Convert(OSGeo.OGR.Geometry geometry)
        {
            if (_toWgs == null || geometry == null || geometry.GetCoordinateDimension() < 3) return;
            int parts = geometry.GetGeometryCount();
            if (parts > 0)
            {
                ///Polygons, multi-lines and collections: their rings and parts
                for (int i = 0; i < parts; i++) Convert(geometry.GetGeometryRef(i));
                return;
            }
            var p = new double[3];
            for (int i = 0; i < geometry.GetPointCount(); i++)
            {
                geometry.GetPoint(i, p);
                geometry.SetPoint(i, p[0], p[1], Convert(p[0], p[1], p[2]));
            }
        }

        /// <summary>A line for the Info output saying what the heights are.  warning is set if some weren't converted.</summary>
        public string Describe(out string warning)
        {
            warning = null;
            string target = VerticalDatums.Name(Target);
            if (Source == 0) return "Vertical datum: as in the file, which doesn't say which vertical datum they are in (not converted to " + target + ")";
            string source = VerticalDatums.Name(Source);
            if (Source == Target) return "Vertical datum: " + target + ", as in the file and as set in Set SRS";
            if (!Converts)
            {
                warning = "The heights couldn't be converted from " + source + " to " + target + ", so they are left as in the file.";
                return "Vertical datum: " + source + ", as in the file";
            }
            if (SourceOutside)
                warning = "Some heights are outside PROJ's grids for " + source + ", so they are left as in the file instead of " + target + "." + GridHint;
            else if (TargetOutside)
            {
                warning = target + " heights are set in Set SRS, but PROJ has no grid for it here, so heights are EGM2008 instead." + GridHint;
                return "Vertical datum: EGM2008 (no " + target + " grid here), converted from the file's " + source;
            }
            return "Vertical datum: " + target + " (as set in Set SRS), converted from the file's " + source;
        }

        /// <summary>Added to the warnings above: a grid that should cover the place may just not have downloaded.</summary>
        private static string GridHint => " If the place should be covered, PROJ may not be able to download grids from cdn.proj.org: " +
            "check the internet connection, or whether a firewall or proxy blocks it." + VerticalDatums.ProjSaid;

        public void Dispose()
        {
            foreach (var d in new IDisposable[] { _source, _target, _toWgs, _horizontal, _wgs })
                try { d?.Dispose(); } catch { }
        }
    }
}
