// Where a latitude and longitude goes in the model, and back, the same way Import Vector places things.
//
// Maps such as UTM and State Plane are flat, square grids laid over a round earth. Up on the grid is called grid north. The
// direction to the North Pole is true north. They only agree along the middle line of each zone, and can be a couple of degrees
// apart at its edges. When Set SRS is one of those maps, everything in Heron follows grid north, so that distances and directions
// in the model match the map's own coordinates (and survey drawings made in them).
//
// Rhino's own way (Convert.XYZToWGS and WGSToXYZ) always follows true north instead. That is right when Set SRS is latitude and
// longitude, such as WGS84, and is still used here then. With a map grid it would be off by more and more away from the
// EarthAnchorPoint: about 35 m for each km at the edge of a UTM zone.
//
// The north of the EarthAnchorPoint can also be turned away from World Y. Then grid north, or true north with latitude and
// longitude, is along that direction instead.

using System;
using Rhino.Geometry;

namespace Heron
{
    /// <summary>Converts between model points and longitude/latitude, following Set SRS and the EarthAnchorPoint. For the UI thread.</summary>
    internal sealed class HeronPlacement : IDisposable
    {
        private readonly Transform _toWgs, _toModel;    // Rhino's own way, for latitude and longitude systems
        private readonly OSGeo.OSR.SpatialReference _heron, _wgs;
        private readonly OSGeo.OSR.CoordinateTransformation _heronToWgs, _wgsToHeron;

        /// <summary>True if Set SRS is a map grid, such as UTM, State Plane or Web Mercator.</summary>
        public bool IsGrid { get; }

        /// <summary>True if the north of the EarthAnchorPoint is turned away from World Y.</summary>
        public bool IsTurned { get; }

        /// <summary>From Heron SRS coordinates to the model, and back.</summary>
        public Transform HeronToModel { get; }
        public Transform ModelToHeron { get; }

        /// <summary>The coordinate system set in Set SRS.</summary>
        public OSGeo.OSR.SpatialReference Srs => _heron;

        public HeronPlacement()
        {
            GdalConfiguration.Configure();
            _heron = new OSGeo.OSR.SpatialReference("");
            _heron.SetFromUserInput(HeronSRS.Instance.SRS);
            IsGrid = Convert.IsGrid(_heron);
            IsTurned = Convert.NorthTurn() != 0;
            HeronToModel = Convert.GetUserSRSToHeronSRSTransform(_heron);
            ModelToHeron = Convert.GetHeronSRSToUserSRSTransform(_heron);
            if (IsGrid)
            {
                _wgs = new OSGeo.OSR.SpatialReference("");
                _wgs.SetWellKnownGeogCS("WGS84");
                _heronToWgs = new OSGeo.OSR.CoordinateTransformation(_heron, _wgs);
                _wgsToHeron = new OSGeo.OSR.CoordinateTransformation(_wgs, _heron);
            }
            else
            {
                _toWgs = Convert.XYZToWGSTransform();
                _toModel = Convert.WGSToXYZTransform();
            }
        }

        /// <summary>The longitude (X) and latitude (Y) of a model point.</summary>
        public Point3d ToWgs(Point3d model)
        {
            var p = model;
            if (!IsGrid) { p.Transform(_toWgs); return p; }
            p.Transform(ModelToHeron);
            return Convert.OSRTransformPoint3dToPoint3d(p, _heronToWgs);
        }

        /// <summary>The model point of a longitude (X) and latitude (Y).</summary>
        public Point3d ToModel(Point3d lonLat)
        {
            var p = lonLat;
            if (!IsGrid) { p.Transform(_toModel); return p; }
            p = Convert.OSRTransformPoint3dToPoint3d(p, _wgsToHeron);
            p.Transform(HeronToModel);
            return p;
        }

        /// <summary>
        /// The area an outline in the model covers, in degrees. Straight sides in the model can be slightly curved and turned in
        /// degrees, so points along them count too, not only the corners. Otherwise a tile at the edge could be missed.
        /// </summary>
        public (double minLon, double minLat, double maxLon, double maxLat) AreaToWgs(Polyline outline)
        {
            double minLon = double.PositiveInfinity, minLat = double.PositiveInfinity;
            double maxLon = double.NegativeInfinity, maxLat = double.NegativeInfinity;
            void Add(Point3d model)
            {
                var w = ToWgs(model);
                minLon = Math.Min(minLon, w.X); maxLon = Math.Max(maxLon, w.X);
                minLat = Math.Min(minLat, w.Y); maxLat = Math.Max(maxLat, w.Y);
            }
            int steps = IsGrid ? 16 : 1;
            for (int i = 0; i < outline.Count; i++)
            {
                Add(outline[i]);
                if (i + 1 < outline.Count)
                    for (int k = 1; k < steps; k++) Add(outline[i] + (outline[i + 1] - outline[i]) * ((double)k / steps));
            }
            return (minLon, minLat, maxLon, maxLat);
        }

        /// <summary>The numbers of the map tiles that touch a box in the model.</summary>
        public (Interval XRange, Interval YRange) TileRange(BoundingBox box, int zoom)
        {
            // Two corners are enough only if the model's axes go along longitude and latitude
            if (!IsGrid && !IsTurned) return Convert.GetTileRange(box, zoom);
            var a = box.Min; var b = box.Max;
            var area = AreaToWgs(new Polyline(new[] { a, new Point3d(b.X, a.Y, 0), b, new Point3d(a.X, b.Y, 0), a }));
            // Map tiles stop at about 85 degrees north and south
            var first = Convert.DegToNum(Math.Min(area.maxLat, 85.05), Math.Max(area.minLon, -180), zoom);
            var last = Convert.DegToNum(Math.Max(area.minLat, -85.05), Math.Min(area.maxLon, 180), zoom);
            return (new Interval(first[0], Math.Max(first[0], last[0])), new Interval(first[1], Math.Max(first[1], last[1])));
        }

        /// <summary>The outline of a map tile in the model.</summary>
        public Polyline TileOutline(int zoom, int y, int x)
        {
            if (!IsGrid) return Convert.GetTileAsPolygon(zoom, y, x);
            var nw = Convert.NumToDeg(x, y, zoom); var se = Convert.NumToDeg(x + 1, y + 1, zoom); // each is latitude, longitude
            return new Polyline(new[]
            {
                ToModel(new Point3d(nw[1], se[0], 0)), ToModel(new Point3d(se[1], se[0], 0)),
                ToModel(new Point3d(se[1], nw[0], 0)), ToModel(new Point3d(nw[1], nw[0], 0)), ToModel(new Point3d(nw[1], se[0], 0))
            });
        }

        public void Dispose()
        {
            _heronToWgs?.Dispose(); _wgsToHeron?.Dispose();
            _heron?.Dispose(); _wgs?.Dispose();
        }
    }
}
