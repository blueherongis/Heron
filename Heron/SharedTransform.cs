using System;

namespace Heron
{
    /// <summary>
    /// Converts many features to one coordinate system, for import components.
    ///
    /// Converting the points of a feature is quick, but first GDAL has to work out how to get from one coordinate system to the
    /// other, and that can take several milliseconds (for example from WGS84 to a system based on NAD83, such as UTM in the US).
    /// Geometry.TransformTo does that again for every feature, so 500 buildings took over 3 seconds.  This class does it once
    /// and uses it again for every feature that comes in the same coordinate system.  The coordinates are the same either way.
    /// Not for sharing between threads.
    /// </summary>
    internal sealed class SharedTransform : IDisposable
    {
        private readonly OSGeo.OSR.SpatialReference _target;
        ///The coordinate system the conversion was last set up for.  Keeping it here also keeps its address (see Convert) in use.
        private OSGeo.OSR.SpatialReference _source;
        private OSGeo.OSR.CoordinateTransformation _transform;

        /// <summary>target is the coordinate system to convert to, usually the one set in Set SRS.</summary>
        public SharedTransform(OSGeo.OSR.SpatialReference target) { _target = target; }

        /// <summary>Converts a geometry in place, from its own coordinate system.</summary>
        public void Convert(OSGeo.OGR.Geometry geometry)
        {
            var source = geometry.GetSpatialReference();
            if (source == null) { geometry.TransformTo(_target); return; }

            ///The features of a layer nearly always share one coordinate system object in GDAL, so comparing its address is
            ///enough, and quick.  If a feature has another one, the conversion is set up again for it.
            if (_transform == null || Address(source) != Address(_source))
            {
                _transform?.Dispose(); _transform = null;
                _source?.Dispose(); _source = source;
                _transform = new OSGeo.OSR.CoordinateTransformation(_source, _target);
            }
            else source.Dispose();

            geometry.Transform(_transform);
        }

        private static IntPtr Address(OSGeo.OSR.SpatialReference srs) => OSGeo.OSR.SpatialReference.getCPtr(srs).Handle;

        public void Dispose()
        {
            _transform?.Dispose(); _transform = null;
            _source?.Dispose(); _source = null;
        }
    }
}
