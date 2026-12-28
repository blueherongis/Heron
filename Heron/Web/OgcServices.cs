// WMS and WFS services: reads what a service offers, for Get OGC Service Layers.
//
// WMS (Web Map Service) gives pictures of maps and WFS (Web Feature Service) gives vector data. Both are standards of the
// Open Geospatial Consortium (OGC). Either kind describes itself in an XML document called its "capabilities": who runs it,
// and every layer with its title, coordinate systems and extent.
//
// How a service is read:
//   1. ParseAddress tidies the address, which people copy in many forms, and works out if it is a WMS, a WFS or either.
//   2. Heron downloads the capabilities, so it can be cancelled and has a time limit.
//   3. For a WMS, GDAL opens the downloaded document and gives a "layer source" for each layer: the text GDAL needs to open
//      that layer. For a WFS, the text is short and documented (WFS:address with VERSION and TYPENAME), so it is put together here.
//   4. Heron reads the other details (description, styles, coordinate systems...) from the same document, because GDAL's list
//      of WMS layers only has titles.
//
// Nothing here uses Grasshopper or the Rhino document, so it can all run in the background.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace Heron
{
    /// <summary>One layer of a WMS or WFS.</summary>
    public sealed class OgcLayer
    {
        public string Name = "", Title = "", Description = "";

        /// <summary>Titles of the groups the layer is in, outermost first (WMS only).</summary>
        public List<string> Groups = new List<string>();
        public List<string> CoordinateSystems = new List<string>();
        public List<string> Styles = new List<string>();
        public List<string> Formats = new List<string>();

        /// <summary>Such as "time: 2020-01-01/2026-12-31/P1D" (WMS only).</summary>
        public List<string> Dimensions = new List<string>();

        /// <summary>The scales the layer is drawn at, such as 5000 for 1:5000, or null for no limit (WMS only).</summary>
        public double? MinScale, MaxScale;
        public bool Queryable;
        public string Attribution = "";

        /// <summary>West, south, east and north in degrees, or null if the service doesn't say.</summary>
        public double[] LonLatExtent;

        /// <summary>The text GDAL opens the layer with, or null if GDAL can't open it.</summary>
        public string Source;
    }

    /// <summary>What a WMS or WFS says about itself, and its layers.</summary>
    public sealed class OgcService
    {
        /// <summary>"WMS" or "WFS".</summary>
        public string Type;
        public string Version = "", Title = "", Description = "", Provider = "", Fees = "", AccessLimits = "";

        /// <summary>Limits the service states, such as "Largest image: 4096 x 4096 pixels".</summary>
        public List<string> Limits = new List<string>();
        public List<OgcLayer> Layers = new List<OgcLayer>();

        /// <summary>The largest image the service makes, in pixels, or null if it doesn't say (WMS only).</summary>
        public int? MaxWidth, MaxHeight;
    }

    public static class OgcServices
    {
        /// <summary>Seconds to wait for a service to describe itself. Big services can take a while to put the document together.</summary>
        private const int TimeLimitSeconds = 60;

        /// <summary>Address parts that belong to one particular request. Anything else, such as map= or a key, is kept.</summary>
        private static readonly HashSet<string> _requestParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "service", "request", "version", "layers", "layer", "styles", "style", "crs", "srs", "bbox", "width", "height", "format",
            "transparent", "exceptions", "bgcolor", "typename", "typenames", "srsname", "outputformat", "count", "maxfeatures",
            "startindex", "resulttype", "acceptversions", "sections", "updatesequence", "query_layers", "info_format", "i", "j", "x", "y"
        };

        /// <summary>
        /// Splits a service address into the part shared by all its requests, its type and its version. The type comes from a
        /// WMS: or WFS: prefix or a service= part, and is null if the address doesn't say. So is the version.
        /// </summary>
        public static (string BaseUrl, string Type, string Version) ParseAddress(string address)
        {
            string url = (address ?? "").Trim().Trim('"').Trim();
            string type = null, version = null;
            if (url.StartsWith("WMS:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("WFS:", StringComparison.OrdinalIgnoreCase))
            {
                type = url.Substring(0, 3).ToUpperInvariant();
                url = url.Substring(4).Trim();
            }
            if (url.Length > 0 && !url.Contains("://")) url = "https://" + url;
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new ArgumentException("This is not a web address: " + address);

            int hash = url.IndexOf('#');
            if (hash >= 0) url = url.Substring(0, hash);
            int question = url.IndexOf('?');
            if (question < 0) return (url, type, version);

            var kept = new List<string>();
            foreach (string part in url.Substring(question + 1).Split('&'))
            {
                if (part.Length == 0) continue;
                string[] pair = part.Split(new[] { '=' }, 2);
                string name = pair[0], value = pair.Length > 1 ? Uri.UnescapeDataString(pair[1]) : "";
                if (name.Equals("service", StringComparison.OrdinalIgnoreCase) && type == null)
                {
                    string service = value.ToUpperInvariant();
                    if (service == "WMS" || service == "WFS") type = service;
                    else if (service != "") throw new ArgumentException("Heron can list the layers of a WMS or WFS, but this is the address of a " + service + ".");
                }
                if (name.Equals("version", StringComparison.OrdinalIgnoreCase) && value != "") version = value;
                if (!_requestParts.Contains(name)) kept.Add(part);
            }
            url = url.Substring(0, question);
            return (kept.Count > 0 ? url + "?" + string.Join("&", kept) : url, type, version);
        }

        /// <summary>
        /// Reads the service at an address. If the address doesn't say which type it is, both are tried, and the ones that
        /// answer are returned. Throws, with a message for the user, if there are none.
        /// </summary>
        public static List<OgcService> Read(string address, Action<string> progress, CancellationToken cancel)
        {
            var (baseUrl, type, version) = ParseAddress(address);
            var services = new List<OgcService>();
            var errors = new List<string>();
            bool noAnswer = false;
            foreach (string t in type != null ? new[] { type } : new[] { "WMS", "WFS" })
            {
                progress("Asking for " + t + " layers...");
                try { services.Add(ReadOne(baseUrl, t, version, cancel)); }
                catch (OperationCanceledException) { throw; }
                catch (TimeoutException e) { errors.Add(t + ": " + e.Message); noAnswer = true; break; } // the other type is on the same server, so don't wait again
                catch (Exception e) { errors.Add(t + ": " + e.Message); }
            }
            if (services.Count > 0) return services;

            string message = "No layers could be read.  " + string.Join("  ", errors);
            if (baseUrl.IndexOf("/rest/services", StringComparison.OrdinalIgnoreCase) >= 0)
                message += "  This looks like an ArcGIS REST address, which Get REST Service Layers can read.";
            if (noAnswer) throw new TimeoutException(message);
            throw new InvalidOperationException(message);
        }

        private static OgcService ReadOne(string baseUrl, string type, string version, CancellationToken cancel)
        {
            string url = AddParts(baseUrl, "SERVICE=" + type, version == null ? null : "VERSION=" + version, "REQUEST=GetCapabilities");
            XDocument xml = Download(url, cancel);
            var service = type == "WMS" ? ParseWms(xml) : ParseWfs(xml, baseUrl);
            if (type == "WMS") AddWmsSources(service, xml);

            // Keep it for Get WMS Raster and Get WFS Vector. The address in the Layer Sources comes from the service itself and can
            // differ from the one typed in, so it is kept under both.
            _read[SameAddress(type, baseUrl)] = service;
            foreach (string source in service.Layers.Select(l => l.Source).Where(s => !string.IsNullOrEmpty(s)).Take(1))
                _read[SameAddress(type, ParseAddress(source).BaseUrl)] = service;
            return service;
        }

        /// <summary>Descriptions of the services read since Rhino started, by address. Reading one again replaces it.</summary>
        private static readonly ConcurrentDictionary<string, OgcService> _read = new ConcurrentDictionary<string, OgcService>();

        /// <summary>Descriptions being read right now for Get WMS Raster and Get WFS Vector.</summary>
        private static readonly ConcurrentDictionary<string, Lazy<Task<OgcService>>> _reading = new ConcurrentDictionary<string, Lazy<Task<OgcService>>>();

        /// <summary>
        /// The description of the service a Layer Source belongs to. If it was already read since Rhino started, usually by Get OGC
        /// Service Layers, it isn't downloaded again. If several boundaries or components ask at once, they share one download.
        /// A failed one isn't kept, so the next try downloads it again.
        /// </summary>
        internal static OgcService Description(string layerSource, CancellationToken cancel)
        {
            var (address, type, _) = ParseAddress(layerSource);
            string key = SameAddress(type, address);
            if (_read.TryGetValue(key, out OgcService known)) return known;
            var reading = _reading.GetOrAdd(key, k => new Lazy<Task<OgcService>>(() => Task.Run(() =>
            {
                // Not cancelled with the one that asked first, because others may be waiting for it. It has its own time limit.
                try { return Read(type + ":" + address, s => { }, CancellationToken.None)[0]; }
                finally { _reading.TryRemove(k, out _); }
            })));
            try { reading.Value.Wait(cancel); }
            catch (AggregateException) { } // the next line gives the error itself
            return reading.Value.GetAwaiter().GetResult();
        }

        /// <summary>
        /// The same text for addresses that only differ in upper and lower case of the server or the parameter names, or in the
        /// parameters' order. All other parameters count, such as a key or map=.
        /// </summary>
        private static string SameAddress(string type, string baseUrl)
        {
            var uri = new Uri(baseUrl);
            var parts = uri.Query.TrimStart('?').Split('&').Where(p => p != "").Select(p =>
            {
                int equals = p.IndexOf('=');
                return equals < 0 ? p.ToLowerInvariant() : p.Substring(0, equals).ToLowerInvariant() + p.Substring(equals);
            });
            return type + ":" + uri.GetLeftPart(UriPartial.Path) + "?" + string.Join("&", parts.OrderBy(p => p, StringComparer.Ordinal));
        }

        private static string AddParts(string url, params string[] parts)
        {
            string separator = !url.Contains('?') ? "?" : url.EndsWith("?") || url.EndsWith("&") ? "" : "&";
            return url + separator + string.Join("&", parts.Where(p => p != null));
        }

        /// <summary>Downloads an XML document.</summary>
        private static XDocument Download(string url, CancellationToken cancel)
        {
            HeronHttp.Answer answer;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                limit.CancelAfter(TimeSpan.FromSeconds(TimeLimitSeconds));
                try { answer = HeronHttp.SendAsync(url, null, limit.Token).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
                {
                    throw new TimeoutException("The service didn't answer within " + TimeLimitSeconds + " seconds.");
                }
                catch (HttpRequestException e) { throw new InvalidOperationException("The service can't be reached (" + e.Message + ")", e); }
            }

            XDocument xml = null;
            try { xml = ParseXml(answer.Body); } catch (XmlException) { }
            string error = xml == null ? null : ServiceError(xml);
            if (error != null) throw new InvalidOperationException("The service says: " + error);
            if (!answer.Ok) throw new InvalidOperationException("The server answered with error " + answer.Status + ".");
            if (xml == null) throw new InvalidOperationException("The answer is not a service description.");
            return xml;
        }

        /// <summary>Reads XML in whatever text encoding it states. Older services refer to a definition file (DTD), which isn't needed or downloaded.</summary>
        public static XDocument ParseXml(byte[] bytes)
        {
            // Lets .NET read older encodings such as windows-1250, which some European services still use
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
            using (var stream = new MemoryStream(bytes))
            using (var reader = XmlReader.Create(stream, settings))
                return XDocument.Load(reader);
        }

        /// <summary>The message in an error document (ServiceExceptionReport or ExceptionReport), or null if it isn't one.</summary>
        private static string ServiceError(XDocument xml)
        {
            if (!xml.Root.Name.LocalName.EndsWith("ExceptionReport", StringComparison.Ordinal)) return null;
            string text = Clean(string.Join(" ", xml.Descendants().Where(e => !e.HasElements).Select(e => e.Value)));
            return text != "" ? text : "an error, without a reason";
        }

        // ---- WMS ----

        /// <summary>Reads a WMS description (versions 1.0 to 1.3).</summary>
        public static OgcService ParseWms(XDocument xml)
        {
            var root = xml.Root;
            if (root.Name.LocalName != "WMS_Capabilities" && root.Name.LocalName != "WMT_MS_Capabilities")
                throw new InvalidOperationException("The answer is not a WMS description.");

            var info = Child(root, "Service");
            var capability = Child(root, "Capability");
            var service = new OgcService
            {
                Type = "WMS",
                Version = (string)root.Attribute("version") ?? "",
                Title = Text(info, "Title"),
                Description = Text(info, "Abstract"),
                Provider = Text(info, "ContactInformation", "ContactPersonPrimary", "ContactOrganization"),
                Fees = Text(info, "Fees"),
                AccessLimits = Text(info, "AccessConstraints")
            };
            string width = Text(info, "MaxWidth"), height = Text(info, "MaxHeight"), layerLimit = Text(info, "LayerLimit");
            if (width != "" && height != "") service.Limits.Add("Largest image: " + width + " x " + height + " pixels");
            service.MaxWidth = (int?)Number(width);
            service.MaxHeight = (int?)Number(height);
            if (layerLimit != "") service.Limits.Add("Most layers in one image: " + layerLimit);

            var formats = Children(Child(Child(capability, "Request"), "GetMap"), "Format").Select(f => Clean(f.Value)).ToList();
            foreach (var layer in Children(capability, "Layer")) AddWmsLayer(service, layer, new OgcLayer(), formats);
            return service;
        }

        /// <summary>
        /// Adds a layer and the layers inside it. In a WMS, layers can sit in groups, and what a group states also holds for its
        /// layers: coordinate systems and styles are added to the layer's own, and an extent, scale range or attribution is used
        /// if the layer has none. Only a layer with a name can be downloaded; one without is just a heading.
        /// </summary>
        private static void AddWmsLayer(OgcService service, XElement element, OgcLayer group, List<string> formats)
        {
            var layer = new OgcLayer
            {
                Name = Text(element, "Name"),
                Title = Text(element, "Title"),
                Description = Text(element, "Abstract"),
                Groups = group.Groups,
                Formats = formats,
                // Some services put all their codes in one element, separated by spaces
                CoordinateSystems = group.CoordinateSystems.Concat(Children(element, "CRS").Concat(Children(element, "SRS"))
                    .SelectMany(e => e.Value.Split((char[])null, StringSplitOptions.RemoveEmptyEntries))).Distinct().ToList(),
                Styles = group.Styles.Concat(Children(element, "Style").Select(s => Text(s, "Name"))).Where(s => s != "").Distinct().ToList(),
                MinScale = Number(Text(element, "MinScaleDenominator")) ?? group.MinScale,
                MaxScale = Number(Text(element, "MaxScaleDenominator")) ?? group.MaxScale,
                Attribution = Text(element, "Attribution", "Title"),
                LonLatExtent = WmsExtent(element) ?? group.LonLatExtent
            };
            if (layer.Attribution == "") layer.Attribution = group.Attribution;

            string queryable = (string)element.Attribute("queryable");
            layer.Queryable = queryable == null ? group.Queryable : queryable == "1" || queryable.Equals("true", StringComparison.OrdinalIgnoreCase);

            // Version 1.3 writes the values in Dimension; older versions write them in Extent
            var own = Children(element, "Dimension").Concat(Children(element, "Extent"))
                .Where(d => Clean(d.Value) != "").Select(d => ((string)d.Attribute("name") ?? "") + ": " + Clean(d.Value)).ToList();
            var ownNames = own.Select(NameOfDimension).ToHashSet(StringComparer.OrdinalIgnoreCase);
            layer.Dimensions = group.Dimensions.Where(d => !ownNames.Contains(NameOfDimension(d))).Concat(own).ToList();

            if (layer.Name != "")
            {
                if (layer.Title == "") layer.Title = layer.Name;
                service.Layers.Add(layer);
            }

            var inside = new OgcLayer
            {
                Groups = layer.Title == "" ? group.Groups : group.Groups.Append(layer.Title).ToList(),
                CoordinateSystems = layer.CoordinateSystems, Styles = layer.Styles, Dimensions = layer.Dimensions,
                MinScale = layer.MinScale, MaxScale = layer.MaxScale, Queryable = layer.Queryable,
                Attribution = layer.Attribution, LonLatExtent = layer.LonLatExtent
            };
            foreach (var child in Children(element, "Layer")) AddWmsLayer(service, child, inside, formats);
        }

        private static string NameOfDimension(string dimension) => dimension.Split(':')[0];

        private static double[] WmsExtent(XElement layer)
        {
            var box = Child(layer, "EX_GeographicBoundingBox"); // version 1.3
            if (box != null)
                return Extent(Text(box, "westBoundLongitude"), Text(box, "southBoundLatitude"), Text(box, "eastBoundLongitude"), Text(box, "northBoundLatitude"));
            return MinMaxExtent(Child(layer, "LatLonBoundingBox")); // older versions
        }

        /// <summary>
        /// Lets GDAL open the downloaded description, and gives each layer the text GDAL would open it with. GDAL lists its
        /// layers as "subdatasets": SUBDATASET_1_NAME=WMS:https://...&amp;LAYERS=roads&amp;CRS=...&amp;BBOX=... and so on.
        /// </summary>
        private static void AddWmsSources(OgcService service, XDocument xml)
        {
            // Only the root element is written, because GDAL looks for it at the very start of the file
            string file = "/vsimem/heron_wms_" + Guid.NewGuid().ToString("N") + ".xml";
            OSGeo.GDAL.Gdal.FileFromMemBuffer(file, new UTF8Encoding(false).GetBytes(xml.Root.ToString(SaveOptions.DisableFormatting)));
            try
            {
                using (var dataset = OSGeo.GDAL.Gdal.Open(file, OSGeo.GDAL.Access.GA_ReadOnly))
                {
                    if (dataset == null) return;
                    var sources = new Dictionary<string, string>();
                    foreach (string entry in dataset.GetMetadata("SUBDATASETS") ?? Array.Empty<string>())
                    {
                        string[] pair = entry.Split(new[] { '=' }, 2);
                        if (pair.Length < 2 || !pair[0].EndsWith("_NAME", StringComparison.Ordinal)) continue;
                        string layerName = Part(pair[1], "LAYERS");
                        if (layerName != null) sources.TryAdd(layerName, pair[1]);
                    }
                    foreach (var layer in service.Layers)
                        if (sources.TryGetValue(layer.Name, out string source)) layer.Source = source + ImageFormat(layer.Formats);
                }
            }
            // If GDAL can't read the description, the layers are still listed, just without a Layer Source
            catch (ApplicationException) { }
            finally { OSGeo.GDAL.Gdal.Unlink(file); }
        }

        /// <summary>
        /// The image format to ask for: PNG if there is one, because it can be transparent where the layer has nothing to show.
        /// Without this GDAL asks for JPEG, which not every service has.
        /// </summary>
        private static string ImageFormat(List<string> formats)
        {
            string png = formats.FirstOrDefault(f => f.Equals("image/png", StringComparison.OrdinalIgnoreCase))
                ?? formats.FirstOrDefault(f => f.StartsWith("image/png", StringComparison.OrdinalIgnoreCase));
            if (png != null) return "&FORMAT=" + Uri.EscapeDataString(png).Replace("%2F", "/") + "&TRANSPARENT=TRUE";
            string jpeg = formats.FirstOrDefault(f => f.StartsWith("image/jp", StringComparison.OrdinalIgnoreCase));
            return jpeg != null ? "&FORMAT=" + jpeg : "";
        }

        /// <summary>The value of one part of an address, such as LAYERS, or null.</summary>
        internal static string Part(string url, string name)
        {
            int question = url.IndexOf('?');
            foreach (string part in url.Substring(question + 1).Split('&'))
                if (part.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase)) return Uri.UnescapeDataString(part.Substring(name.Length + 1));
            return null;
        }

        // ---- WFS ----

        /// <summary>Reads a WFS description (versions 1.0 to 2.0).</summary>
        public static OgcService ParseWfs(XDocument xml, string baseUrl)
        {
            var root = xml.Root;
            if (root.Name.LocalName != "WFS_Capabilities") throw new InvalidOperationException("The answer is not a WFS description.");

            // Version 1.0 calls this part Service, later versions ServiceIdentification
            var info = Child(root, "ServiceIdentification") ?? Child(root, "Service");
            var operations = Child(root, "OperationsMetadata");
            var service = new OgcService
            {
                Type = "WFS",
                Version = (string)root.Attribute("version") ?? "",
                Title = Text(info, "Title"),
                Description = Text(info, "Abstract"),
                Provider = Text(root, "ServiceProvider", "ProviderName"),
                Fees = Text(info, "Fees"),
                AccessLimits = Text(info, "AccessConstraints")
            };

            var getFeature = Children(operations, "Operation").FirstOrDefault(o => (string)o.Attribute("name") == "GetFeature");
            // The limit can be stated for the whole service or just for downloading features
            string count = Children(operations, "Constraint").Concat(Children(getFeature, "Constraint"))
                .Where(c => (string)c.Attribute("name") == "CountDefault")
                .Select(c => Text(c, "DefaultValue")).FirstOrDefault(v => v != "");
            if (count != null) service.Limits.Add("Most features in one request: " + count);

            var formats = Children(getFeature, "Parameter").Where(p => (string)p.Attribute("name") == "outputFormat")
                .SelectMany(p => p.Descendants().Where(e => e.Name.LocalName == "Value")).Select(v => Clean(v.Value)).Distinct().ToList();

            foreach (var type in Children(Child(root, "FeatureTypeList"), "FeatureType"))
            {
                var layer = new OgcLayer
                {
                    Name = Text(type, "Name"), Title = Text(type, "Title"), Description = Text(type, "Abstract"),
                    Formats = formats,
                    Queryable = true, // a WFS always gives the values of its features
                    // The first is the one the data is kept in. The names of these elements differ between versions.
                    CoordinateSystems = new[] { "DefaultCRS", "DefaultSRS", "SRS", "OtherCRS", "OtherSRS" }
                        .SelectMany(n => Children(type, n)).Select(e => ShortCrs(Clean(e.Value))).Where(c => c != "").Distinct().ToList()
                };
                if (layer.Name == "") continue;
                if (layer.Title == "") layer.Title = layer.Name;

                var box = Child(type, "WGS84BoundingBox");
                string[] lower = Text(box, "LowerCorner").Split(' '), upper = Text(box, "UpperCorner").Split(' ');
                layer.LonLatExtent = lower.Length == 2 && upper.Length == 2 ? Extent(lower[0], lower[1], upper[0], upper[1])
                    : MinMaxExtent(Child(type, "LatLongBoundingBox")); // version 1.0

                layer.Source = "WFS:" + AddParts(baseUrl, service.Version == "" ? null : "VERSION=" + service.Version,
                    "TYPENAME=" + Uri.EscapeDataString(layer.Name).Replace("%3A", ":"));
                service.Layers.Add(layer);
            }
            return service;
        }

        /// <summary>
        /// A WFS can write a coordinate system in several ways: "urn:ogc:def:crs:EPSG::3005", "urn:x-ogc:def:crs:EPSG:3005" and
        /// "http://www.opengis.net/def/crs/EPSG/0/3005" all become "EPSG:3005". Anything else is left as it is.
        /// </summary>
        private static string ShortCrs(string crs)
        {
            var m = System.Text.RegularExpressions.Regex.Match(crs, @"\bEPSG\b.*?(\d+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return m.Success ? "EPSG:" + m.Groups[1].Value : crs;
        }

        // ---- Text for the outputs ----

        /// <summary>The service's own details, one per line.</summary>
        public static string Describe(OgcService s)
        {
            var lines = new List<string> { "Type: " + s.Type + (s.Version != "" ? " " + s.Version : "") };
            void Add(string label, string value) { if (value != "") lines.Add(label + ": " + value); }
            Add("Title", s.Title);
            Add("Description", s.Description);
            Add("Provider", s.Provider);
            Add("Fees", s.Fees);
            Add("Access limits", s.AccessLimits);
            lines.AddRange(s.Limits);
            lines.Add("Layers: " + s.Layers.Count);
            return string.Join("\n", lines);
        }

        /// <summary>A layer's technical details, one per line. Some services offer thousands of coordinate systems, so long lists are cut short.</summary>
        /// <param name="heronSrs">The coordinate system set in Set SRS, to say whether the layer offers it.</param>
        public static string Describe(OgcService s, OgcLayer l, string heronSrs)
        {
            var lines = new List<string> { "Type: " + s.Type };
            void Add(string label, List<string> values, int most)
            {
                if (values.Count == 0) return;
                lines.Add(label + ": " + string.Join(", ", values.Take(most)) + (values.Count > most ? " and " + (values.Count - most) + " more" : ""));
            }
            if (l.Groups.Count > 0) lines.Add("Group: " + string.Join(" > ", l.Groups));
            Add("Coordinate systems", l.CoordinateSystems, 10);
            if (heronSrs != null && heronSrs.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase))
                lines.Add("Offers the Heron SRS (" + heronSrs + "): " + (l.CoordinateSystems.Contains(heronSrs, StringComparer.OrdinalIgnoreCase) ? "yes" : "no"));
            Add("Styles", l.Styles, 20);
            Add("Formats", l.Formats, 20);
            foreach (string d in l.Dimensions) lines.Add("Values for " + (d.Length > 300 ? d.Substring(0, 300) + "..." : d));
            if (l.MinScale > 0 || l.MaxScale.HasValue)
                lines.Add("Drawn at scales: " + (l.MinScale > 0 ? "from 1:" + Whole(l.MinScale.Value) + " " : "") + (l.MaxScale.HasValue ? "up to 1:" + Whole(l.MaxScale.Value) : "and smaller"));
            if (s.Type == "WMS") lines.Add("Values can be queried at a point: " + (l.Queryable ? "yes" : "no"));
            if (l.Attribution != "") lines.Add("Attribution: " + l.Attribution);
            if (l.Source == null) lines.Add("GDAL can't open this layer, so it has no Layer Source");
            return string.Join("\n", lines);
        }

        private static string Whole(double d) => d.ToString("0", CultureInfo.InvariantCulture);

        /// <summary>True if every word is somewhere in the layer's name, title or description. No words means every layer.</summary>
        public static bool Matches(OgcLayer layer, string search)
        {
            string text = layer.Name + " " + layer.Title + " " + layer.Description;
            return (search ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
                .All(word => text.IndexOf(word, StringComparison.CurrentCultureIgnoreCase) >= 0);
        }

        // ---- XML helpers. They ignore namespaces, because those differ between versions and many services get them wrong. ----

        private static IEnumerable<XElement> Children(XElement parent, string name) =>
            parent == null ? Enumerable.Empty<XElement>() : parent.Elements().Where(e => e.Name.LocalName == name);

        private static XElement Child(XElement parent, string name) => Children(parent, name).FirstOrDefault();

        /// <summary>The text at a path of element names, or "" if there is none.</summary>
        private static string Text(XElement parent, params string[] path)
        {
            foreach (string name in path) parent = Child(parent, name);
            return parent == null ? "" : Clean(parent.Value);
        }

        /// <summary>Text on one line, without the line breaks and indents XML files are laid out with.</summary>
        private static string Clean(string s) => string.Join(" ", (s ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries));

        private static double? Number(string s) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && !double.IsNaN(d) && !double.IsInfinity(d) ? d : (double?)null;

        private static double[] MinMaxExtent(XElement box) => box == null ? null
            : Extent((string)box.Attribute("minx"), (string)box.Attribute("miny"), (string)box.Attribute("maxx"), (string)box.Attribute("maxy"));

        private static double[] Extent(string west, string south, string east, string north)
        {
            double? w = Number(west), s = Number(south), e = Number(east), n = Number(north);
            if (w == null || s == null || e == null || n == null || w > e || s > n) return null;
            return new[] { Math.Max(-180, w.Value), Math.Max(-90, s.Value), Math.Min(180, e.Value), Math.Min(90, n.Value) };
        }
    }
}
