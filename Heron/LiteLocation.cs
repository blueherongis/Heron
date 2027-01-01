// Where the Lite components put their data.  Import OSM Lite, Import Vector Lite and Import Topo Lite share this, so the same inputs give the same place.
//
// They work in meters in a map system of their own and use nothing from Set SRS, Set EAP or the Rhino file, so they also run where there is no open
// file, such as in Rhino Compute.  Two optional inputs decide where things go:
//   Earth Anchor Point   This place goes to 0,0.
//   SRS                  The map system.  Without it, it is the UTM zone of the Earth Anchor Point, or else of the data.

using System;
using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel;
using Heron.Osm;
using OSGeo.OSR;
using Rhino.Geometry;

namespace Heron
{
    internal sealed class LiteLocation
    {
        public const string AnchorName = "Earth Anchor Point", SrsName = "SRS";

        /// <summary>The map system, as text that GDAL can read.</summary>
        public string Srs { get; private set; }
        /// <summary>From coordinates in that system to the model: to meters, and with the Earth Anchor Point at 0,0.</summary>
        public Transform Move { get; private set; }
        /// <summary>True if an Earth Anchor Point is at 0,0.</summary>
        public bool IsAnchored { get; private set; }
        /// <summary>A short name for under the component, and a sentence for the Info output.</summary>
        public string Label { get; private set; }
        public string About { get; private set; }

        /// <summary>Reads the Earth Anchor Point.  Gives false, after saying so on the component, if it isn't a longitude and latitude.  Point3d.Unset if there is none.</summary>
        public static bool ReadAnchor(GH_Component component, IGH_DataAccess DA, out Point3d anchor)
        {
            anchor = Point3d.Unset;
            if (!DA.GetData(AnchorName, ref anchor)) return true;
            if (anchor.IsValid && Math.Abs(anchor.X) <= 180 && Math.Abs(anchor.Y) <= 90) return true;
            component.AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Earth Anchor Point needs the longitude as X, from -180 to 180, and the latitude as Y, from -90 to 90." +
                (Math.Abs(anchor.X) <= 90 && Math.Abs(anchor.Y) <= 180 ? "  Are the two switched?" : ""));
            return false;
        }

        /// <summary>Reads the SRS input and works out the location.  Gives null, after saying why on the component, if that isn't possible.</summary>
        /// <param name="anchor">From ReadAnchor.  Point3d.Unset if there is none.</param>
        /// <param name="middles">The middle of each file as a longitude and latitude.  The first one decides the UTM zone if there is no anchor, so all files use the same one and fit together.</param>
        /// <param name="severalFiles">Only for the wording of a message.</param>
        /// <param name="whyMeters">Why an SRS in degrees can't be used, such as "buildings need meters".</param>
        /// <param name="remark">True to also show About on the component.</param>
        public static LiteLocation Read(GH_Component component, IGH_DataAccess DA, Point3d anchor, List<Point3d> middles, bool severalFiles, string whyMeters, bool remark)
        {
            var location = new LiteLocation();
            var center = anchor.IsValid ? anchor : middles[0];
            int zone = Utm.Zone(center.X, center.Y);
            location.Srs = "EPSG:" + Utm.Epsg(zone, center.Y);
            string name = "UTM zone " + zone + (center.Y < 0 ? "S" : "N") + " (" + location.Srs + ")";
            double toMeters = 1;
            component.Message = location.Label = "UTM " + zone + (center.Y < 0 ? "S" : "N");

            string text = null;
            bool own = DA.GetData(SrsName, ref text) && !string.IsNullOrWhiteSpace(text);
            if (own)
            {
                // Set SRS text can end with a vertical datum, such as +NAVD88.  Heights aren't changed here, so only the first half counts
                HeronSRS.Split(text, out string horizontal, out _);
                using (var given = new OSGeo.OSR.SpatialReference(""))
                {
                    bool isRead = false;
                    try { isRead = given.SetFromUserInput(horizontal) == 0; } catch (ApplicationException) { /* told below */ }
                    if (!isRead) { component.AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "SRS is not a coordinate system that can be read.  Use a code such as EPSG:26910, or the WKT output of Set SRS."); return null; }
                    if (given.IsProjected() == 1)
                    {
                        location.Srs = horizontal;
                        toMeters = given.GetLinearUnits();
                        component.Message = location.Label = SrsText.Label(given);
                        location.About = "Coordinates are in meters, in " + location.Label + " from the SRS input." +
                            (Math.Abs(toMeters - 1) > 1e-9 ? "  That system uses " + given.GetLinearUnitsName() + ", so its coordinates were multiplied by " + toMeters.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture) + ".  The boundary has to be in meters too." : "");
                    }
                    else
                    {
                        own = false;
                        component.AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "The SRS " + SrsText.Label(given) + " is not used, because it is in degrees and " + whyMeters + ".  " + name + " was used instead.");
                    }
                }
            }
            if (!own) location.About = "Coordinates are in meters, in " + name + ", the zone of the " + (anchor.IsValid ? "Earth Anchor Point." : severalFiles ? "first file." : "file.");
            if (remark) component.AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, location.About);

            // Only X and Y, because heights have a unit of their own, whatever the map system uses
            location.Move = Transform.Scale(Plane.WorldXY, toMeters, toMeters, 1);
            location.IsAnchored = anchor.IsValid;
            if (anchor.IsValid)
            {
                var origin = ToPoints(new[] { anchor.X }, new[] { anchor.Y }, location.Srs, Transform.Identity)[0];
                if (!origin.IsValid) { component.AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Earth Anchor Point is outside the area that " + location.Label + " can be used for."); return null; }
                location.Move *= Transform.Translation(-origin.X, -origin.Y, 0);
            }

            // UTM stretches lengths by about 1% at 10 degrees from the middle of its zone, and more beyond that
            if (!own && middles.Any(p => Math.Abs(Utm.FromMiddle(p.X, zone)) > 10))
                component.AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Some of the data is far away from " + name + ", so its size and shape are off there." + (anchor.IsValid ? "  Check the Earth Anchor Point: the longitude is X and the latitude is Y." : ""));
            return location;
        }

        /// <summary>A copy of a coordinate system without its heights.</summary>
        public static SpatialReference Horizontal(SpatialReference srs)
        {
            var flat = srs.Clone();
            if (flat.IsCompound() == 1) flat.StripVertical();
            else if (flat.GetAxesCount() == 3) flat.DemoteTo2D(null);
            return flat;
        }

        /// <summary>The length of the unit of a file's heights, in meters.  Gives false, and 1, if the file doesn't say.</summary>
        public static bool HeightUnit(SpatialReference srs, out double unit)
        {
            int datum = VerticalDatums.FromSrs(srs, out unit);
            return datum != 0 || srs.IsVertical() == 1;
        }

        /// <summary>
        /// Converts longitudes and latitudes to a coordinate system, and then moves them with a transform.  A point that can't be converted
        /// becomes Point3d.Unset, which the import treats as missing.
        /// </summary>
        public static Point3d[] ToPoints(double[] lon, double[] lat, string srs, Transform move)
        {
            var points = new Point3d[lon.Length];
            if (points.Length == 0) return points;
            using (var from = new OSGeo.OSR.SpatialReference(""))
            using (var to = new OSGeo.OSR.SpatialReference(""))
            {
                from.SetFromUserInput("WGS84");
                to.SetFromUserInput(srs);
                using (var transformation = new OSGeo.OSR.CoordinateTransformation(from, to))
                {
                    // All at once is much faster than one by one.  GDAL writes the results over the numbers it is given
                    double[] x = (double[])lon.Clone(), y = (double[])lat.Clone(), z = new double[lon.Length];
                    try { transformation.TransformPoints(x.Length, x, y, z); }
                    catch (ApplicationException) { /* points it can't convert have infinite numbers, which are checked below */ }
                    for (int i = 0; i < points.Length; i++)
                    {
                        points[i] = new Point3d(x[i], y[i], z[i]);
                        if (double.IsInfinity(x[i]) || double.IsNaN(x[i]) || double.IsInfinity(y[i]) || double.IsNaN(y[i])) points[i] = Point3d.Unset;
                        else points[i].Transform(move);
                    }
                }
            }
            return points;
        }
    }
}
