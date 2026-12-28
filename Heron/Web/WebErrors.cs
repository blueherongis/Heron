using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OSGeo.GDAL;

namespace Heron
{
    /// <summary>
    /// A web request that failed, with a message that is ready to show on a component.  StatusCode is the server's error number, if
    /// it gave one.  It is a kind of HttpRequestException, so code that already catches those also catches this.
    /// </summary>
    internal sealed class WebServiceException : HttpRequestException
    {
        public WebServiceException(string message, int? status = null, Exception inner = null)
            : base(message, inner, status.HasValue ? (HttpStatusCode?)status.Value : null) { }

        /// <summary>
        /// True if the service itself can't be used right now (not reached, too slow, key refused, too many requests, broken), so asking
        /// it for something else is unlikely to help.  False if only this one question went wrong.
        /// </summary>
        public bool ServiceIsDown => StatusCode == null || (int)StatusCode == 401 || (int)StatusCode == 403 || (int)StatusCode == 429 ||
            (int)StatusCode == 498 || (int)StatusCode == 499 || (int)StatusCode >= 500;
    }

    /// <summary>
    /// Explains in plain words why a web service didn't give what was asked for, and checks that what arrived is really data.
    /// Many services answer "200 OK" and then send a web page or an error text, so the status alone isn't enough.
    /// </summary>
    internal static class WebErrors
    {
        // ---- Messages ----

        /// <summary>The error for a status such as 404, with the service's own reason if its answer has one.</summary>
        /// <param name="secrets">Texts that must never be shown, such as the key that was sent.</param>
        public static WebServiceException FromStatus(int status, string body, params string[] secrets)
        {
            string text;
            if (status == 401 || status == 403 || status == 498 || status == 499)
                text = $"The service refused the request (error {status}).  If it needs a key or token, check that it is right and allowed to use this service.";
            else if (status == 404 || status == 410) text = $"The service has nothing at this address (error {status}).  Check the address.";
            else if (status == 429) text = "The service got too many requests (error 429).  Wait a while, then try again.";
            else if (status == 408 || status == 504) text = $"The service took too long (error {status}).  Try again later, or ask for a smaller area.";
            else if (status >= 500) text = $"The service has a problem (error {status}).  Try again later.";
            else if (status == 400) text = "The service couldn't use this request (error 400).";
            else text = $"The service answered with error {status}.";

            string words = ServiceWords(body);
            if (words != null) text += "  The service said: " + words;
            return new WebServiceException(HideKeys(text, secrets), status);
        }

        /// <summary>Any failed request as an error with a plain message.  Errors that already have one are returned as they are.</summary>
        /// <param name="seconds">How long the request waited, for the message about a service that doesn't answer.</param>
        public static Exception Explain(Exception error, int seconds = 100, params string[] secrets)
        {
            // Work done on several threads puts its errors in a bag (AggregateException).  The first one is enough.
            if (error is AggregateException bag && bag.Flatten().InnerExceptions.Count > 0) error = bag.Flatten().InnerExceptions[0];

            if (error is WebServiceException) return error;
            if (error is OperationCanceledException) // HttpClient stops a request this way when its time limit is over
            {
                // .NET's own message names the limit of the client that was used
                var limit = Regex.Match(error.Message, @"Timeout of (\d+)");
                return new WebServiceException($"The service didn't answer within {(limit.Success ? limit.Groups[1].Value : seconds.ToString())} seconds.  Try again later.", null, error);
            }
            if (error is HttpRequestException request)
            {
                if (request.StatusCode.HasValue) return FromStatus((int)request.StatusCode.Value, null, secrets);
                if (request.HttpRequestError == HttpRequestError.ResponseEnded || request.InnerException is IOException)
                    return new WebServiceException("The connection broke off before the service had answered.  Try again.", null, error);
                return new WebServiceException(HideKeys("The service can't be reached.  Check the address and the internet connection.  (" + error.Message + ")", secrets), null, error);
            }
            if (error is HttpIOException) return new WebServiceException("The connection broke off before the whole answer had arrived.  Try again.", null, error);
            return error;
        }

        /// <summary>
        /// The reason a service gives in its answer, or null if there is none to show.  Handles the usual forms: ArcGIS, Google, Mapbox
        /// and Yelp errors in JSON, errors in XML, and Overpass (OpenStreetMap) errors, which are in a web page.
        /// </summary>
        public static string ServiceWords(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return null;
            body = body.Trim().TrimStart('\uFEFF');
            string words = null;
            try
            {
                if (body[0] == '{')
                {
                    var json = JObject.Parse(body);
                    var error = json["error"];
                    var from = error as JObject ?? json;
                    words = Text(from["message"]) ?? Text(from["description"]) ?? Text(from["detail"]) ?? Text(error);
                    if (from["details"] is JArray details) // ArcGIS often puts the useful part here
                        foreach (string detail in details.Select(Text).Where(d => d != null && d != words))
                            words = words == null ? detail : words + "  " + detail;
                }
                else if (body[0] == '<')
                {
                    if (IsPage(body))
                    {
                        // Overpass explains mistakes in a query as <p><strong ...>Error</strong>: the reason </p>
                        var reasons = Regex.Matches(body, @"Error</strong>:\s*(.*?)</p>", RegexOptions.Singleline).Select(m => Regex.Replace(m.Groups[1].Value, "<.*?>", "").Trim());
                        words = WebUtility.HtmlDecode(string.Join("  ", reasons));
                    }
                    else words = string.Join("  ", XElement.Parse(Regex.Replace(body, @"^<\?xml.*?\?>\s*", "")).DescendantNodesAndSelf().OfType<XText>().Select(t => t.Value.Trim()).Where(t => t != ""));
                }
                else if (body.Length < 300) words = body;
            }
            catch (Exception e) when (e is JsonException || e is System.Xml.XmlException) { } // not readable, so nothing to show

            if (string.IsNullOrWhiteSpace(words)) return null;
            words = Regex.Replace(words, @"\s+", " ").Trim();
            return words.Length > 300 ? words.Substring(0, 300) + "..." : words;
        }

        private static string Text(JToken value) =>
            value is JValue v && v.Type == JTokenType.String && !string.IsNullOrWhiteSpace((string)v) ? ((string)v).Trim() : null;

        /// <summary>
        /// Replaces keys and tokens in a text with ***.  Services sometimes repeat the address they were asked for, and that can have a key
        /// in it.  Messages end up in screenshots and forum posts, so a key must never be in one.
        /// </summary>
        public static string HideKeys(string text, params string[] secrets)
        {
            if (string.IsNullOrEmpty(text)) return text;
            foreach (string secret in secrets ?? Array.Empty<string>())
                if (secret != null && secret.Length >= 6) text = text.Replace(secret, "***").Replace(Uri.EscapeDataString(secret), "***");
            text = Regex.Replace(text, @"\b([a-z_\-]*(?:key|token|signature|secret|password)=)[^&\s""'<>)]+", "$1***", RegexOptions.IgnoreCase);
            // Forms that are clearly keys: a bearer token, Mapbox, Cesium ion and Google
            return Regex.Replace(text, @"(?<=\bbearer\s)[\w\-.~+/=]{16,}|\b[ps]k\.[\w\-.]{16,}|\beyJ[\w\-.]{16,}|\bAIza[\w\-]{16,}", "***", RegexOptions.IgnoreCase);
        }

        /// <summary>The keys in an address, such as the value of "access_token=".</summary>
        public static string[] KeysIn(string url) =>
            Regex.Matches(url ?? "", @"[?&][a-z_\-]*(?:key|token|signature|secret|password)=([^&\s]+)", RegexOptions.IgnoreCase)
                .Select(m => Uri.UnescapeDataString(m.Groups[1].Value)).ToArray();

        // ---- Checking answers ----

        /// <summary>Asks a service for JSON.  Throws a WebServiceException with a plain message if it doesn't send any, or sends an error.</summary>
        public static JObject GetJson(string url, int? timeoutSeconds = null, params (string Name, string Value)[] headers)
        {
            string text = HeronHttp.GetString(url, timeoutSeconds, headers);
            return ReadJson(text, KeysIn(url).Concat(headers.Select(h => h.Value?.Replace("Bearer ", ""))).ToArray());
        }

        /// <summary>Reads JSON from a service.  Throws a WebServiceException if it is something else, or an error.  An answer without results is fine.</summary>
        public static JObject ReadJson(string text, params string[] secrets)
        {
            JObject json;
            try { json = JObject.Parse(text); }
            catch (JsonException e) { throw new WebServiceException(NotData(text), null, e); }

            // ArcGIS sends its errors with the status "200 OK": {"error": {"code": 499, "message": "Token Required"}}
            if (json["error"] is JObject error)
                throw int.TryParse((string)(error["code"] as JValue), out int code) ? FromStatus(code, text, secrets)
                    : new WebServiceException(HideKeys("The service answered with an error.  The service said: " + (ServiceWords(text) ?? "nothing more"), secrets), 400);
            return json;
        }

        /// <summary>What is wrong with an answer that can't be read.</summary>
        private static string NotData(string start)
        {
            start = (start ?? "").Trim().TrimStart('\uFEFF');
            if (start == "") return "The service sent an empty answer.";
            if (IsPage(start)) return "The service sent a web page instead of data.  Check the address, and whether this network asks you to sign in first.";
            if (start[0] == '{')
            {
                // An ArcGIS error with its number, such as 499 for "Token Required"
                try { if (int.TryParse((string)((JObject.Parse(start)["error"] as JObject)?["code"] as JValue), out int code)) return FromStatus(code, start).Message; }
                catch (JsonException) { }
            }
            string words = start[0] == '{' || start[0] == '<' ? ServiceWords(start) : null;
            return "The service sent something else than the data asked for." + (words == null ? "" : "  The service said: " + HideKeys(words));
        }

        private static bool IsPage(string text) =>
            Regex.IsMatch(text.Length > 2000 ? text.Substring(0, 2000) : text, @"<!doctype\s+html|<html[\s>]", RegexOptions.IgnoreCase);

        // ---- Checking files ----
        // Each of these looks at a file and returns what is wrong with it, or null if it looks right.  They only read its start, so they are
        // also used on files that are already in the cache: versions before v0.6.1 could keep a web page there as if it were a tile.

        /// <summary>For any kind of data: wrong only if the file is empty, a web page, or an error text from the service.</summary>
        public static string AnyDataProblem(string file)
        {
            string start = Start(file, out bool whole);
            string text = start.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
            if (text == "" || IsPage(text)) return NotData(text);
            if (!whole) return null; // errors are short
            if (text[0] == '{')
            {
                try { return JObject.Parse(text)["error"] == null ? null : NotData(text); }
                catch (JsonException) { return null; }
            }
            // An XML error, such as <error>...</error> or <ServiceExceptionReport>
            return Regex.IsMatch(text, @"^(<\?xml.*?\?>)?\s*(<!--.*?-->\s*)*<(\w+:)?(error|\w*Exception\w*|result>\s*<error)[\s>]", RegexOptions.Singleline | RegexOptions.IgnoreCase) ? NotData(text) : null;
        }

        /// <summary>For images and terrain: GDAL must know the file type.</summary>
        public static string ImageProblem(string file)
        {
            string problem = AnyDataProblem(file);
            if (problem != null) return problem;
            try { using (var driver = Gdal.IdentifyDriver(file, null)) if (driver != null) return null; }
            catch (ApplicationException) { } // GDAL can't read it at all
            return NotData(Start(file, out _));
        }

        /// <summary>For LAS and LAZ point clouds, which always start with the letters LASF.</summary>
        public static string LasProblem(string file)
        {
            string start = Start(file, out _);
            return start.StartsWith("LASF", StringComparison.Ordinal) ? null : NotData(start);
        }

        /// <summary>For Mapbox vector tiles.  These are binary, and can't start with the { or &lt; of a text answer.</summary>
        public static string VectorTileProblem(string file)
        {
            string start = Start(file, out _).TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
            return start == "" || start[0] == '{' || start[0] == '<' ? NotData(start) : null;
        }

        /// <summary>The first part of a file as text, at most 64 KB.</summary>
        private static string Start(string file, out bool whole)
        {
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                // Data that isn't text is recognized from its first few bytes, so only read more when it can be text
                var buffer = new byte[(int)Math.Min(stream.Length, 65536)];
                int read = stream.ReadAtLeast(buffer, Math.Min(buffer.Length, 512), false);
                if (read > 0 && Array.IndexOf(buffer, (byte)0, 0, read) < 0) read += stream.ReadAtLeast(buffer.AsSpan(read), buffer.Length - read, false);
                whole = read == stream.Length;
                return Encoding.UTF8.GetString(buffer, 0, read);
            }
        }
    }

    /// <summary>
    /// Makes GDAL give up on a web service that has gone quiet.  Without this GDAL waits forever, and Rhino with it.  It gives up when it can't
    /// connect in half a minute, or when nothing at all has arrived for the given time.  A long download that is still going isn't cut off.
    /// Only GDAL's work on this thread is affected, until this is disposed (the end of a "using").
    /// </summary>
    internal sealed class GdalTimeLimit : IDisposable
    {
        private readonly string[] _names = { "GDAL_HTTP_LOW_SPEED_LIMIT", "GDAL_HTTP_LOW_SPEED_TIME", "GDAL_HTTP_CONNECTTIMEOUT" };

        public GdalTimeLimit(int seconds)
        {
            Gdal.SetThreadLocalConfigOption(_names[0], "1");
            Gdal.SetThreadLocalConfigOption(_names[1], seconds.ToString());
            Gdal.SetThreadLocalConfigOption(_names[2], "30");
        }

        public void Dispose() { foreach (string name in _names) Gdal.SetThreadLocalConfigOption(name, null); }
    }
}
