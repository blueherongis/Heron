// One image from a WMS (Web Map Service), for Get WMS Raster.
//
// Steps:
//   1. Ask GDAL to turn the layer source, "WMS:https://...&LAYERS=roads&CRS=...&BBOX=...", into its own XML description of the
//      service (https://gdal.org/drivers/raster/wms.html). By default that describes one enormous image of the whole layer.
//   2. Change the description to cover just the boundary, at the number of pixels asked for. The service then draws the map
//      for exactly that size, so text and lines come out at a readable size. The style and time are set here too.
//   3. GDAL downloads it and warps it into the Heron SRS, cut to the boundary, and it is saved as a PNG, which keeps the
//      transparent parts.
//
// Nothing here uses Grasshopper or the Rhino document, so it can all run in the background.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml.Linq;
using OSGeo.GDAL;
using OSGeo.OSR;

namespace Heron
{
    /// <summary>What to load: set on the UI thread by the component, then run in the background.</summary>
    public sealed class WmsRequest
    {
        public string Source, Style, Time;
        public int Resolution;               // pixels on the longest side
        public string Folder, OutputName;
        public double[] TargetExtent;        // boundary in Heron SRS units: min x, min y, max x, max y
        public string TargetSrs;             // the Heron SRS
        public double HeightOverWidth = 1;   // the frame's height / width in the model, so pixels come out square on the ground
    }

    public static class WmsRaster
    {
        /// <summary>Seconds to wait for each picture from the service.</summary>
        private const int TimeLimitSeconds = 120;

        /// <summary>
        /// The largest picture to ask for at once, unless the service allows less. A bigger image is put together from several,
        /// and a service can repeat or cut off labels at the seams.
        /// </summary>
        private const int LargestPicture = 2048;

        public static RasterResult Run(WmsRequest req, Action<string> progress, CancellationToken cancel)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = new RasterResult();

            progress("Reading the service...");
            var service = Service(req.Source, result, cancel);
            string layerNames = OgcServices.Part(req.Source, "LAYERS") ?? "";
            var layer = service?.Layers.FirstOrDefault(l => l.Name == layerNames);
            result.Name = layer?.Title ?? layerNames;
            result.Attribution = layer == null ? "" : layer.Attribution != "" ? layer.Attribution : service.Provider;

            // Size of the image
            int width = req.HeightOverWidth <= 1 ? req.Resolution : (int)Math.Round(req.Resolution / req.HeightOverWidth);
            int height = req.HeightOverWidth <= 1 ? (int)Math.Round(req.Resolution * req.HeightOverWidth) : req.Resolution;
            width = Math.Max(1, width); height = Math.Max(1, height);

            result.Query = Description(req, service, width, height, result);
            cancel.ThrowIfCancellationRequested();

            progress("Downloading...");
            Directory.CreateDirectory(req.Folder);
            string path = Path.Combine(req.Folder, req.OutputName);
            var e = req.TargetExtent;
            string[] options =
            {
                "-of", "MEM", "-t_srs", req.TargetSrs, "-r", "bilinear", "-dstalpha",
                "-te", F(e[0]), F(e[1]), F(e[2]), F(e[3]), "-ts", width.ToString(), height.ToString()
            };
            // GDAL calls this as it works. Giving back 0 tells it to stop.
            Gdal.GDALProgressFuncDelegate step = (done, message, data) => cancel.IsCancellationRequested ? 0 : 1;
            try
            {
                using (var map = Gdal.Open(result.Query, Access.GA_ReadOnly))
                using (var image = Gdal.Warp("", new[] { map }, new GDALWarpAppOptions(options), step, null))
                {
                    if (image == null) throw new ApplicationException(Gdal.GetLastErrorMsg());
                    cancel.ThrowIfCancellationRequested();
                    CheckContent(image, result);

                    progress("Saving...");
                    if (File.Exists(path)) File.Delete(path);
                    using (var png = Gdal.GetDriverByName("PNG").CreateCopy(path, image, 0, null, null, null)) { }
                    if (File.Exists(path + ".aux.xml")) File.Delete(path + ".aux.xml");
                }
            }
            catch (ApplicationException error)
            {
                cancel.ThrowIfCancellationRequested(); // stopped on purpose, so not an error
                throw new Exception("The map couldn't be downloaded.  " + Reason(error.Message), error);
            }

            result.ImagePath = path;
            result.Info.Insert(0, "Image: " + width + " x " + height + " pixels");
            result.Info.Add("Completed in " + watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
            return result;
        }

        /// <summary>
        /// The useful part of GDAL's message, which starts with where in the image it happened. A server that refuses can answer
        /// with a whole web page; then only its error number is given.
        /// </summary>
        private static string Reason(string message)
        {
            const string start = "GDALWMS: ", status = "HTTP status code: ";
            int from = message.LastIndexOf(start, StringComparison.Ordinal);
            if (from >= 0) message = message.Substring(from + start.Length);

            int at = message.IndexOf(status, StringComparison.Ordinal);
            if (at >= 0)
            {
                // Such as "HTTP status code: 500, error: database is down."
                string[] answer = message.Substring(at + status.Length).Split('\n')[0].Split(new[] { ", error: " }, 2, StringSplitOptions.None);
                if (answer[0].Trim() == "0") // no answer at all
                    return answer.Length > 1 && answer[1].Contains("timed out") ? "The service didn't answer within " + TimeLimitSeconds + " seconds."
                         : "The service couldn't be reached: " + answer.Last().Trim();
                message = "The server answered with error " + answer[0].Trim() + (answer.Length < 2 || answer[1].Contains('<') ? "." : ": " + answer[1].Trim());
            }
            return message.Length > 300 ? message.Substring(0, 300) + "..." : message.Trim();
        }

        /// <summary>
        /// What the service says about itself, for the credits and the largest picture it makes. Null if it can't be read or takes
        /// too long: the map may still work without it.
        /// </summary>
        private static OgcService Service(string source, RasterResult result, CancellationToken cancel)
        {
            try { return OgcServices.WmsDescription(source, cancel); }
            catch (Exception e) when (e is InvalidOperationException || e is TimeoutException)
            {
                result.Info.Add("The service's description couldn't be read, so its credits and limits are unknown.  " + e.Message);
                return null;
            }
        }

        /// <summary>GDAL's XML description of the service, for just the boundary and the pixels asked for.</summary>
        private static string Description(WmsRequest req, OgcService service, int width, int height, RasterResult result)
        {
            XElement xml;
            int pixelsX, pixelsY;
            string temporary = Path.Combine(Path.GetTempPath(), "heron_wms_" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                using (var whole = Gdal.Open(req.Source, Access.GA_ReadOnly))
                {
                    // Where the boundary is in the layer's own coordinate system
                    double[] window = Window(req, whole, width, height, out pixelsX, out pixelsY, out bool outside);
                    if (outside) result.Warnings.Add("The boundary is outside the area this layer covers, so the image may be empty.");

                    using (var copy = whole.GetDriver().CreateCopy(temporary, whole, 0, null, null, null)) { }
                    xml = XElement.Load(temporary);

                    var area = xml.Element("DataWindow");
                    area.RemoveNodes();
                    area.Add(new XElement("UpperLeftX", F(window[0])), new XElement("UpperLeftY", F(window[3])),
                             new XElement("LowerRightX", F(window[2])), new XElement("LowerRightY", F(window[1])),
                             new XElement("SizeX", pixelsX), new XElement("SizeY", pixelsY));
                }
            }
            catch (ApplicationException e)
            {
                throw new Exception("GDAL can't open this Layer Source.  Use one from Get OGC Service Layers.  (" + e.Message.Trim() + ")", e);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }

            Set(xml, "OverviewCount", 0);
            Set(xml, "BlockSizeX", PictureSize(pixelsX, service?.MaxWidth));
            Set(xml, "BlockSizeY", PictureSize(pixelsY, service?.MaxHeight));
            Set(xml, "Timeout", TimeLimitSeconds);
            Set(xml, "UserAgent", HeronHttp.UserAgent);

            var server = xml.Element("Service");
            if (!string.IsNullOrWhiteSpace(req.Style)) Set(server, "Styles", req.Style.Trim());
            if (!string.IsNullOrWhiteSpace(req.Time))
            {
                string url = (string)server.Element("ServerUrl");
                string separator = !url.Contains('?') ? "?" : url.EndsWith("?") || url.EndsWith("&") ? "" : "&";
                Set(server, "ServerUrl", url + separator + "TIME=" + Uri.EscapeDataString(req.Time.Trim()) + "&");
            }
            return xml.ToString();
        }

        /// <summary>One side of each picture to ask for: the whole image if the service allows it, or else an equal part of it.</summary>
        private static int PictureSize(int pixels, int? limit)
        {
            int most = Math.Min(LargestPicture, limit > 0 ? limit.Value : LargestPicture);
            int parts = (pixels + most - 1) / most;
            return (pixels + parts - 1) / parts;
        }

        /// <summary>
        /// The boundary's area in the layer's coordinate system (min x, min y, max x, max y), a few pixels larger all around so
        /// that warping has something to work with at the edges, and how many pixels to ask for there.
        /// </summary>
        private static double[] Window(WmsRequest req, Dataset whole, int width, int height, out int pixelsX, out int pixelsY, out bool outside)
        {
            var e = req.TargetExtent;
            using (var heronSrs = new SpatialReference(""))
            using (var layerSrs = new SpatialReference(whole.GetProjection()))
            {
                heronSrs.SetFromUserInput(req.TargetSrs);
                using (var toLayer = new OSGeo.OSR.CoordinateTransformation(heronSrs, layerSrs))
                {
                    var w = new double[4];
                    toLayer.TransformBounds(w, e[0], e[1], e[2], e[3], 21);

                    // How far one pixel of the image goes in the layer's coordinate system. The two can be turned from each other,
                    // so both a step across and a step up are measured, over the whole image to keep it precise.
                    double middleX = (e[0] + e[2]) / 2, middleY = (e[1] + e[3]) / 2;
                    double[] left = { e[0], middleY, 0 }, right = { e[2], middleY, 0 }, bottom = { middleX, e[1], 0 }, top = { middleX, e[3], 0 };
                    foreach (var p in new[] { left, right, bottom, top }) toLayer.TransformPoint(p);
                    double pixelX = Math.Max(Math.Abs(right[0] - left[0]) / width, Math.Abs(top[0] - bottom[0]) / height);
                    double pixelY = Math.Max(Math.Abs(right[1] - left[1]) / width, Math.Abs(top[1] - bottom[1]) / height);
                    if (!(pixelX > 0) || !(pixelY > 0) || w.Any(double.IsInfinity))
                        throw new Exception("The boundary can't be converted to the layer's coordinate system.");

                    const int margin = 2;
                    pixelsX = (int)Math.Ceiling((w[2] - w[0]) / pixelX) + 2 * margin;
                    pixelsY = (int)Math.Ceiling((w[3] - w[1]) / pixelY) + 2 * margin;
                    double x = (w[0] + w[2]) / 2, y = (w[1] + w[3]) / 2, halfX = pixelsX * pixelX / 2, halfY = pixelsY * pixelY / 2;

                    var g = new double[6];
                    whole.GetGeoTransform(g);
                    outside = w[2] < g[0] || w[0] > g[0] + g[1] * whole.RasterXSize || w[1] > g[3] || w[3] < g[3] + g[5] * whole.RasterYSize;
                    return new[] { x - halfX, y - halfY, x + halfX, y + halfY };
                }
            }
        }

        /// <summary>Adds a warning if there is nothing to see: fully transparent, or all one color. The last band is the transparency.</summary>
        private static void CheckContent(Dataset image, RasterResult result)
        {
            var range = new double[2];
            bool Same(int band) { image.GetRasterBand(band).ComputeRasterMinMax(range, 0); return range[0] == range[1]; }

            bool sameAlpha = Same(image.RasterCount);
            if (sameAlpha && range[1] == 0 && result.Warnings.Count > 0) return; // it already says the boundary is outside the layer
            if (sameAlpha && range[1] == 0)
                result.Warnings.Add("The image is empty: the layer has nothing to show here, or not at this scale.  Try a larger or smaller boundary, and see the scales in Layer Details.");
            else if (sameAlpha && Enumerable.Range(1, image.RasterCount - 1).All(Same))
                result.Warnings.Add("The image is all one color: the layer may have nothing to show here, or not at this scale.");
        }

        private static void Set(XElement parent, string name, object value) => parent.SetElementValue(name, value);

        private static string F(double d) => d.ToString("R", CultureInfo.InvariantCulture);
    }
}
