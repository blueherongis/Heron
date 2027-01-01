// The features of an ArcGIS REST service in one boundary, for Get REST Vector.
//
// Steps:
//   1. RestFeatures.cs downloads the features and checks that each one came exactly once.
//   2. GDAL reads the answer from memory.
//   3. Each shape is converted to the Heron SRS.  The component turns the shapes into Rhino geometry in a job of its own (VectorShapes.cs), so that
//      changing its Output Type doesn't download them again.
//
// Nothing here uses the component, the document or the Heron SRS of this moment.  What is needed of them is in RestRequest, so this can all run in the background.

using System;
using System.Collections.Generic;
using System.Threading;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;

namespace Heron
{
    /// <summary>What to load: set on the UI thread by the component, then used in the background.</summary>
    internal sealed class RestRequest
    {
        public int Number;              // of the boundary, for messages
        public string Url;              // address of the layer, ending in a slash
        public string Where, Answer;    // the two parts of the query, see RestFeatures.Download
        public string Query;            // the full address that asks for the features
        public string HeronSrs, SrsLabel;
        public string AskedIn;          // the number of the coordinate system the service was asked for
    }

    /// <summary>A line for the Info output.  With a level it is also a message on the component.</summary>
    internal sealed class RestNote
    {
        public string Text;
        public GH_RuntimeMessageLevel? Level;
    }

    internal sealed class RestFeature
    {
        public List<GH_String> Values;
        public OSGeo.OGR.Geometry Shape;   // in the Heron SRS, or null if the feature has none
    }

    internal sealed class RestLayer
    {
        public readonly List<RestNote> Notes = new List<RestNote>();
        public readonly List<string> FieldNames = new List<string>();
        public readonly List<RestFeature> Features = new List<RestFeature>();
    }

    /// <summary>What came in.  If it went wrong, there are no layers, and a note says why.</summary>
    internal sealed class RestResult
    {
        public readonly List<RestNote> Notes = new List<RestNote>();
        public readonly List<RestLayer> Layers = new List<RestLayer>();

        public RestResult Add(string text, GH_RuntimeMessageLevel? level = null) { Notes.Add(new RestNote { Text = text, Level = level }); return this; }
    }

    internal static class RestVector
    {
        private static readonly SemaphoreSlim Turns = new SemaphoreSlim(3);

        /// <summary>The result for an error that nothing else has explained.</summary>
        public static RestResult Failed(RestRequest request, Exception error) =>
            new RestResult().Add("Boundary " + request.Number + ": the features couldn't be downloaded.  " + WebErrors.HideKeys(error.Message), GH_RuntimeMessageLevel.Error);

        public static RestResult Run(RestRequest request, Action<string> progress, CancellationToken cancel)
        {
            int i = request.Number;
            var result = new RestResult();
            const GH_RuntimeMessageLevel Error = GH_RuntimeMessageLevel.Error, Warning = GH_RuntimeMessageLevel.Warning;

            // Heron downloads the features itself, so that it can check that each one came exactly once (issue #100)
            // Three boundaries at a time.  Each asks two questions at once, and a service can refuse someone who asks too much at the same time
            progress("Waiting for the other boundaries...");
            Turns.Wait(cancel);
            RestFeatures download;
            try { download = RestFeatures.Download(request.Url, request.Where, request.Answer, request.Query, cancel, progress); }
            catch (System.Net.Http.HttpRequestException e) { return Failed(request, e); }
            catch (Exception e) when (!cancel.IsCancellationRequested && (e is UriFormatException || e is InvalidOperationException || e is NotSupportedException))
            {
                return result.Add("Boundary " + i + ": the features couldn't be downloaded.  This isn't a complete web address: " + WebErrors.HideKeys(request.Url), Error);
            }
            finally { Turns.Release(); }

            if (download.Missing > 0)
                result.Add($"Boundary {i}: {download.Missing} of the {download.InArea} features didn't come, even after asking again.  " +
                    "Try again later, or use a smaller boundary.", Warning);
            else if (download.SentAtOnce > 0)
                result.Add($"The service sends {download.SentAtOnce} features at once, so the {download.InArea} features were downloaded in parts, in order of their ID.");
            if (download.NoIds)
                result.Add($"Boundary {i} has more features than the service sends at once, and this layer has no IDs to check them with.  " +
                    "Some features may be missing or there twice.  Use smaller boundaries to be sure.", Warning);

            // GDAL reads the features from memory.  Only for a layer without IDs does it ask the service for the next pages itself.  Without a
            // limit it would wait forever for a service that has gone quiet.  The limit is only for this thread, so for this job and not for another
            // component that downloads at the same time.  "using" keeps it until the end of this method
            progress("Reading the features...");
            const int quietSeconds = 100;
            using var limit = new GdalTimeLimit(quietSeconds);
            using var memory = new GdalMemoryFile(download.NoIds ? "" : download.Json, ".json");

            OSGeo.OGR.DataSource source = null;
            string gdalSays = "";
            try { source = OSGeo.OGR.Ogr.Open("ESRIJSON:" + (download.NoIds ? request.Query : memory.Path), 0); }
            catch (ApplicationException e) { gdalSays = e.Message; }
            if (source == null)
                return result.Add("Boundary " + i + ": the service's answer couldn't be read as features.  " +
                    "Check that the address is that of one layer, and ends in its number.  " + WebErrors.HideKeys(gdalSays), Error);

            using (source)
            using (var heronSrs = new OSGeo.OSR.SpatialReference(""))
            using (var toHeron = new SharedTransform(heronSrs))
            {
                heronSrs.SetFromUserInput(request.HeronSrs);

                // A REST service gives one layer, but GDAL can have more
                for (int number = 0; number < source.GetLayerCount(); number++)
                {
                    var layer = new RestLayer();
                    result.Layers.Add(layer);
                    var ogrLayer = source.GetLayerByIndex(number);
                    if (ogrLayer == null)
                    {
                        layer.Notes.Add(new RestNote { Text = $"Boundary {i}: layer {number} of the service's answer couldn't be read.", Level = Error });
                        continue;
                    }
                    layer.Notes.Add(new RestNote { Text = "Coordinates: " + request.SrsLabel + ", from Set SRS" +
                        (request.AskedIn == "4326" && request.SrsLabel != "EPSG:4326" ? ".  The service was asked for EPSG:4326, because it may not know that system." : "") });

                    // TODO: Look into GetAlternativeNameRef() for field aliases (more readable) available in GDAL 3.2
                    var definition = ogrLayer.GetLayerDefn();
                    for (int f = 0; f < definition.GetFieldCount(); f++) layer.FieldNames.Add(definition.GetFieldDefn(f).GetNameRef());

                    OSGeo.OGR.Feature feature;
                    while ((feature = ogrLayer.GetNextFeature()) != null)
                    {
                        using (feature)
                        {
                            cancel.ThrowIfCancellationRequested();
                            var item = new RestFeature { Values = VectorShapes.ReadValues(feature) };
                            var own = feature.GetGeometryRef();
                            if (own != null && !own.IsEmpty())
                            {
                                item.Shape = own.GetLinearGeometry(0, null);   // a copy to keep, with arcs as short straight lines
                                if (item.Shape.GetSpatialReference() == null) item.Shape.AssignSpatialReference(heronSrs);
                                toHeron.Convert(item.Shape);
                            }
                            layer.Features.Add(item);
                        }
                    }
                }
            }
            return result;
        }
    }
}
