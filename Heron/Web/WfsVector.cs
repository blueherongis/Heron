// The features of one WFS (Web Feature Service) layer inside one boundary, for Get WFS Vector.
//
// Steps:
//   1. GDAL opens the layer source, "WFS:https://...?TYPENAME=roads" (https://gdal.org/drivers/vector/wfs.html).
//   2. It is told which rectangle is wanted, in the layer's own coordinate system, so the service only sends what is in there.
//      Large answers come in pages of a thousand features.
//   3. Each feature is converted to the Heron SRS.  Get WFS Vector turns the shapes into Rhino geometry itself (VectorShapes.cs), so that changing its
//      Output Type doesn't download them again.  For the version before 2026-12-31 (in the Deprecated folder), that is still done here.
//
// Nothing here uses Grasshopper's components, and the document is only read for its tolerance, so it can all run in the background.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security;
using System.Text;
using System.Threading;
using Grasshopper.Kernel.Types;
using OSGeo.GDAL;
using OSGeo.OGR;
using OSGeo.OSR;
using Rhino.Geometry;

namespace Heron
{
    /// <summary>What to load: set on the UI thread by the component, then run in the background.</summary>
    public sealed class WfsRequest
    {
        public string Source, Filter;
        public int MaximumFeatures;
        public double[] Extent;          // boundary's rectangle in the Heron SRS: min x, min y, max x, max y
        public string HeronSrs;
        public int VerticalDatum;
        public Transform ToModel;        // from Heron SRS coordinates to the model
        public bool KeepShapes;          // true: give the shapes as they are in WfsFeature.Shape.  false: as Rhino geometry, for the retired component
    }

    /// <summary>One feature: its field values, and its geometry (empty if it has none).</summary>
    public sealed class WfsFeature
    {
        public List<GH_String> Values = new List<GH_String>();
        public List<IGH_GeometricGoo> Geometry = new List<IGH_GeometricGoo>();
        public Geometry Shape;           // in the Heron SRS, or null if it has none.  Only with KeepShapes
    }

    public sealed class WfsResult
    {
        public string Name = "", Query = "", Attribution = "", Error;
        public List<string> Info = new List<string>(), Warnings = new List<string>(), FieldNames = new List<string>();
        public List<WfsFeature> Features = new List<WfsFeature>();
        internal bool Paged;             // the features were asked for in pages
    }

    public static class WfsVector
    {
        // GDAL stops waiting when nothing at all has arrived for a minute, or when it can't connect in half a minute. A long
        // download that is still going isn't cut off. These are set for this job's thread only, so other components aren't affected.
        private const int TimeLimitSeconds = 60;

        private const int PageSize = 1000;

        public static WfsResult Run(WfsRequest req, Action<string> progress, CancellationToken cancel)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = new WfsResult();
            string typeName = OgcServices.Part(req.Source, "TYPENAME") ?? "";
            result.Name = typeName;

            // What the service says about the layer: only for its title, credits and area, so it may fail
            progress("Reading the service...");
            OgcLayer about = null;
            try
            {
                var service = OgcServices.Description(req.Source, cancel);
                about = service.Layers.FirstOrDefault(l => l.Name == typeName);
                result.Name = about?.Title ?? typeName;
                result.Attribution = service.Provider;
            }
            catch (Exception e) when (e is InvalidOperationException || e is TimeoutException)
            {
                result.Info.Add("The service's description couldn't be read, so its credits are unknown.  " + e.Message);
            }

            var before = result.Info.ToList();
            try { Download(req, typeName, true, about, result, progress, cancel); }
            catch (ApplicationException error)
            {
                cancel.ThrowIfCancellationRequested(); // stopped on purpose, so not an error
                if (!result.Paged || TimedOut(error.Message)) throw new Exception("The features couldn't be downloaded.  " + Reason(error.Message), error);

                // Some services can't send certain layers in pages (those without a unique key). Those are asked for in one go instead.
                result.Info = before; result.Warnings.Clear(); result.FieldNames.Clear(); result.Features.Clear();
                try { Download(req, typeName, false, about, result, progress, cancel); }
                catch (ApplicationException again)
                {
                    cancel.ThrowIfCancellationRequested();
                    throw new Exception("The features couldn't be downloaded.  " + Reason(again.Message), again);
                }
            }

            result.Info.Insert(0, "Features: " + N(result.Features.Count));
            result.Info.Add("Completed in " + watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
            return result;
        }

        /// <summary>Opens the layer and reads its features, in pages or all in one go.</summary>
        private static void Download(WfsRequest req, string typeName, bool pages, OgcLayer about, WfsResult result, Action<string> progress, CancellationToken cancel)
        {
            // GDAL can also open a small XML text that gives the address together with settings for just this source
            string settings = "/vsimem/heron_wfs_" + Guid.NewGuid().ToString("N") + ".xml";
            long pageSize = Math.Min(PageSize, (long)req.MaximumFeatures + 1);
            byte[] xml = Encoding.UTF8.GetBytes("<OGRWFSDataSource><URL>" + SecurityElement.Escape(NameLayerOnce(req.Source.Substring(4))) + "</URL>" +
                (pages ? "<PageSize>" + pageSize + "</PageSize>" : "<PagingAllowed>OFF</PagingAllowed>") + "</OGRWFSDataSource>");
            Gdal.FileFromMemBuffer(settings, xml);
            try
            {
                using (new GdalTimeLimit(TimeLimitSeconds))
                using (var data = Gdal.OpenEx(settings, (uint)(GdalConst.OF_VECTOR | GdalConst.OF_READONLY), new[] { "WFS" }, null, null))
                using (var heronSrs = new SpatialReference(""))
                {
                    heronSrs.SetFromUserInput(req.HeronSrs);
                    var layer = data.GetLayerByName(typeName) ?? data.GetLayer(0);
                    if (layer == null) throw new Exception("The service doesn't have this layer: " + typeName);
                    cancel.ThrowIfCancellationRequested();
                    Read(req, layer, heronSrs, about, pages ? pageSize : 0, result, progress, cancel);
                }
            }
            finally
            {
                Gdal.Unlink(settings);
            }
        }

        /// <summary>
        /// The address with the layer as TYPENAMES instead of TYPENAME, for version 2 of WFS. That version uses the new name, so GDAL adds
        /// TYPENAMES to each request, but it leaves a TYPENAME that is already in the address. ArcGIS then sees the layer twice and sends
        /// every feature twice. GDAL also understands TYPENAMES in the address, and replaces it instead of adding a second one.
        /// </summary>
        internal static string NameLayerOnce(string url)
        {
            // Versions 1.0 and 1.1 only know TYPENAME
            if ((OgcServices.Part(url, "VERSION") ?? "").StartsWith("1")) return url;
            return System.Text.RegularExpressions.Regex.Replace(url, @"(?<=[?&])TYPENAME(?==)", "TYPENAMES", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        private static void Read(WfsRequest req, Layer layer, SpatialReference heronSrs, OgcLayer about, long pageSize, WfsResult result, Action<string> progress, CancellationToken cancel)
        {
            // GDAL asks for one feature here to see what the layer is like. If that gets no answer it says nothing and asks once more,
            // so this can take two minutes. It would then go on asking, so a wait that long ends the download.
            var wait = System.Diagnostics.Stopwatch.StartNew();
            var layerSrs = layer.GetSpatialRef();
            NoAnswer(wait);
            if (layerSrs == null)
            {
                result.Warnings.Add("The service doesn't say which coordinate system the layer is in, so its coordinates are used as if they were in the Heron SRS.");
                layerSrs = heronSrs.Clone();
            }

            // The boundary's rectangle in the layer's coordinate system. Its sides can be curved there, so each is converted at many points.
            var e = req.Extent;
            var box = Bounds(e, heronSrs, layerSrs);
            layer.SetSpatialFilterRect(box[0], box[1], box[2], box[3]);
            if (!string.IsNullOrWhiteSpace(req.Filter)) layer.SetAttributeFilter(req.Filter);
            result.Query = req.Source + "\nBBOX: " + string.Join(", ", box.Select(F)) + " (" + (Name(layerSrs) ?? "unknown SRS") + ")" +
                (string.IsNullOrWhiteSpace(req.Filter) ? "" : "\nFilter: " + req.Filter);

            var definition = layer.GetLayerDefn();
            NoAnswer(wait);
            for (int i = 0; i < definition.GetFieldCount(); i++) result.FieldNames.Add(definition.GetFieldDefn(i).GetNameRef());

            // How many there are. This is a small question that most services answer without sending the features.
            progress("Counting the features...");
            long all = layer.GetFeatureCount(1);
            result.Paged = pageSize > 0 && all > pageSize;
            cancel.ThrowIfCancellationRequested();

            int noGeometry = 0;
            bool more = false;
            using (var heights = new HeightConverter(layerSrs, req.VerticalDatum))
            using (var toHeron = new SharedTransform(heronSrs))
            {
                progress("Downloading...");
                Feature feature;
                while ((feature = layer.GetNextFeature()) != null)
                {
                    using (feature)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (result.Features.Count == req.MaximumFeatures) { more = true; break; }

                        var item = new WfsFeature();
                        // A field without a value is a null.  The retired component keeps the word "null", so that saved definitions don't change
                        if (req.KeepShapes) item.Values = VectorShapes.ReadValues(feature);
                        else for (int i = 0; i < result.FieldNames.Count; i++)
                            item.Values.Add(new GH_String(feature.IsFieldSetAndNotNull(i) ? feature.GetFieldAsString(i) : "null"));

                        // A feature can have values but no geometry. It still gets its place, so that values and geometry line up.
                        var own = feature.GetGeometryRef();
                        if (own == null || own.IsEmpty()) noGeometry++;
                        else
                        {
                            var geometry = own.GetLinearGeometry(0, null); // arcs become short straight lines
                            if (geometry.GetSpatialReference() == null) geometry.AssignSpatialReference(layerSrs);
                            heights.Convert(geometry);
                            toHeron.Convert(geometry);
                            if (req.KeepShapes) item.Shape = geometry;
                            else using (geometry) item.Geometry = Convert.OgrGeomToGHGoo(geometry, req.ToModel);
                        }
                        result.Features.Add(item);
                        if (result.Features.Count % 250 == 0) progress(N(result.Features.Count) + " of " + N(Math.Min(all, req.MaximumFeatures)) + "...");
                    }
                }
            }

            if (more)
                result.Warnings.Add("The boundary has " + (all > req.MaximumFeatures ? N(all) + " features" : "more features than Maximum Features") + ", so only the first " +
                    N(req.MaximumFeatures) + " were downloaded.  Use a smaller boundary or a higher Maximum Features.");
            else if (result.Features.Count > 0 && all > result.Features.Count)
            {
                // A service can have a limit of its own and stop there without saying so. Limits are at least a hundred, so with fewer
                // features, or only a few missing, the service just counts some nearby features that aren't in the boundary.
                bool limit = result.Features.Count >= 100 && all - result.Features.Count > all / 100;
                if (limit)
                    result.Warnings.Add("The service only gave " + N(result.Features.Count) + " of the " + N(all) +
                        " features in the boundary, which may be its limit.  Use a smaller boundary.");
                else result.Info.Add("The service counted " + N(all) + " features.  The others are probably just outside the boundary.");
            }
            if (result.Features.Count == 0)
                result.Warnings.Add(Outside(e, heronSrs, about)
                    ? "The boundary is outside the area this layer covers."
                    : "The layer has no features in the boundary" + (string.IsNullOrWhiteSpace(req.Filter) ? "." : " that match the Filter."));
            if (noGeometry > 0)
                result.Info.Add(noGeometry + (noGeometry == 1 ? " feature has" : " features have") + " no geometry, so " + (noGeometry == 1 ? "its branch" : "their branches") + " in Feature Geometry " + (noGeometry == 1 ? "is" : "are") + " empty.");
        }

        private static void NoAnswer(System.Diagnostics.Stopwatch wait)
        {
            if (wait.Elapsed.TotalSeconds >= TimeLimitSeconds) throw new TimeoutException("The features couldn't be downloaded.  The service didn't answer in time.");
        }

        /// <summary>A rectangle converted to another coordinate system: the rectangle around the result.</summary>
        private static double[] Bounds(double[] e, SpatialReference from, SpatialReference to)
        {
            using (var transform = new OSGeo.OSR.CoordinateTransformation(from, to))
            {
                var box = new double[4];
                transform.TransformBounds(box, e[0], e[1], e[2], e[3], 21);
                if (box.Any(v => double.IsInfinity(v) || double.IsNaN(v)))
                    throw new Exception("The boundary can't be converted to the layer's coordinate system.");
                return box;
            }
        }

        /// <summary>True if the service gives the layer's area and the boundary doesn't touch it.</summary>
        private static bool Outside(double[] e, SpatialReference heronSrs, OgcLayer about)
        {
            if (about?.LonLatExtent == null) return false;
            using (var wgs = new SpatialReference(""))
            {
                wgs.SetWellKnownGeogCS("WGS84");
                var b = Bounds(e, heronSrs, wgs);
                var a = about.LonLatExtent;
                return b[2] < a[0] || b[0] > a[2] || b[3] < a[1] || b[1] > a[3];
            }
        }

        private static string Name(SpatialReference srs)
        {
            string code = srs.GetAuthorityCode(null);
            return code == null ? srs.GetName() : srs.GetAuthorityName(null) + ":" + code;
        }

        private static bool TimedOut(string message) =>
            message.Contains("too slow") || message.Contains("timed out", StringComparison.OrdinalIgnoreCase);

        /// <summary>GDAL's message, or only the server's own words if they are in it: they come as XML.</summary>
        private static string Reason(string message)
        {
            if (TimedOut(message)) return "The service didn't answer in time.";
            int start = message.IndexOf('<');
            if (start < 0) return message.Trim();
            string words = "";
            try { words = string.Join("  ", System.Xml.Linq.XElement.Parse(message.Substring(start).Trim()).DescendantNodesAndSelf().OfType<System.Xml.Linq.XText>().Select(t => t.Value.Trim()).Where(t => t != "")); }
            catch (System.Xml.XmlException) { } // such as a web page, which is no help here
            return words != "" ? "The server said: " + words : message.Substring(0, start).Trim();
        }

        private static string N(long count) => count.ToString("N0", CultureInfo.InvariantCulture);

        private static string F(double d) => d.ToString("0.######", CultureInfo.InvariantCulture);
    }
}
