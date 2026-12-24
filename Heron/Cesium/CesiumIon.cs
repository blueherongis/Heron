// Cesium ion: the parts every Cesium component shares.
//
// Every dataset on Cesium ion is an "asset" with a number (ID). To use one, Heron asks ion for the asset's
// "endpoint" with the user's ion token: ion answers with the asset's type (3DTILES, TERRAIN, IMAGERY), where
// its files are, a short-lived access token for those files (valid for 1 hour), and the attribution to show.
// Some assets are not hosted by Cesium but by another company (Bing, Google): these come back as "external",
// with that company's own details instead of a URL.
//
// Requests use the token in an "Authorization: Bearer ..." header, never in the address.

using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace Heron
{
    /// <summary>One credit to show with a Cesium ion asset.</summary>
    public sealed class IonAttribution
    {
        public string Html;
        /// <summary>False for credits that must be shown on screen; true for ones that may be in a list behind a button.</summary>
        public bool Collapsible;
        /// <summary>The credit as plain text (images are given by their description).</summary>
        public string Text => CesiumIon.HtmlToText(Html);
    }

    /// <summary>What ion answers for an asset: where its files are and how to use them.</summary>
    public sealed class IonEndpoint
    {
        public long AssetId;
        public string Type;          // 3DTILES, TERRAIN, IMAGERY, ...
        public string ExternalType;  // for assets hosted elsewhere: BING, GOOGLE_2D_MAPS, GOOGLE_3D_TILES, ...
        public string Url;           // root of the asset's files (Cesium-hosted assets)
        public string AccessToken;   // for the asset's files, valid for about 1 hour
        public JObject Options;      // external assets: the other company's details
        public List<IonAttribution> Attributions = new List<IonAttribution>();
        public DateTime FetchedUtc;
        public DateTime ExpiresUtc;  // when AccessToken stops working

        /// <summary>All credits as plain text, one per line.</summary>
        public string AttributionText => string.Join(Environment.NewLine, Attributions.Select(a => a.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
    }

    public static class CesiumIon
    {
        public const string Api = "https://api.cesium.com";
        /// <summary>Environment variable read when no token is given.</summary>
        public const string TokenVariable = "HERONCESIUMTOKEN";

        // Cesium's servers send most files compressed (gzip), so this client unpacks them.
        private static readonly HttpClient _http = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        }, false);

        /// <summary>The token input, or the HERONCESIUMTOKEN environment variable when it is empty. Null if neither is set.</summary>
        public static string Token(string input)
        {
            if (!string.IsNullOrWhiteSpace(input)) return input.Trim();
            return HeronHttp.EnvironmentValue(TokenVariable);
        }

        /// <summary>Sends a request with a bearer token and waits for the answer. Doesn't throw on an error status.</summary>
        public static HttpResponseMessage Send(HttpMethod method, string url, string bearer)
        {
            using (var req = new HttpRequestMessage(method, url))
            {
                if (!string.IsNullOrEmpty(bearer)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                // Who is asking, with a contact address. OpenStreetMap and others refuse tiles to programs that don't say.
                req.Headers.TryAddWithoutValidation("User-Agent", HeronHttp.UserAgent);
                return _http.SendAsync(req).GetAwaiter().GetResult();
            }
        }

        /// <summary>Gets JSON from the ion API, throwing an error that says what went wrong.</summary>
        private static JObject GetJson(string url, string token, string what)
        {
            using (var resp = Send(HttpMethod.Get, url, token))
            {
                var text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (resp.IsSuccessStatusCode) return JObject.Parse(text);
                string message = null;
                try { message = (string)JObject.Parse(text)["message"]; } catch { }
                int code = (int)resp.StatusCode;
                string hint = code == 401 ? " Check the Cesium ion token." : "";
                throw new Exception($"{what} failed (HTTP {code})" + (string.IsNullOrEmpty(message) ? "." : ": " + message) + hint);
            }
        }

        // Endpoints are kept until shortly before their access token expires, per ion token and asset.
        private static readonly Dictionary<string, IonEndpoint> _endpoints = new Dictionary<string, IonEndpoint>();
        private static readonly object _lock = new object();

        private static string CacheKey(string token, long assetId) => token.GetHashCode() + "|" + assetId;

        /// <summary>Forgets a stored endpoint, so the next request asks ion again (e.g. after the access token was refused).</summary>
        public static void Forget(string token, long assetId)
        {
            lock (_lock) _endpoints.Remove(CacheKey(token, assetId));
        }

        /// <summary>
        /// Asks ion where an asset's files are. Reuses the last answer until 5 minutes before its access token expires.
        /// Throws with a plain message if the token is wrong or the asset can't be used with it.
        /// </summary>
        public static IonEndpoint Endpoint(string token, long assetId, out bool fromMemory)
        {
            if (string.IsNullOrEmpty(token)) throw new ArgumentException("A Cesium ion token is required.");
            var key = CacheKey(token, assetId);
            lock (_lock)
            {
                if (_endpoints.TryGetValue(key, out var cached) && DateTime.UtcNow < cached.ExpiresUtc.AddMinutes(-5))
                {
                    fromMemory = true;
                    return cached;
                }
            }

            JObject j;
            try { j = GetJson($"{Api}/v1/assets/{assetId}/endpoint", token, $"Cesium ion asset {assetId}"); }
            catch (Exception ex) when (ex.Message.Contains("HTTP 404"))
            {
                throw new Exception($"Cesium ion has no asset {assetId} that this token can use. " +
                    "Check the ID, and for an asset from the Asset Depot, add it to your account (My Assets) first.");
            }

            var ep = new IonEndpoint
            {
                AssetId = assetId,
                Type = (string)j["type"],
                ExternalType = (string)j["externalType"],
                Url = (string)j["url"],
                AccessToken = (string)j["accessToken"],
                Options = j["options"] as JObject,
                FetchedUtc = DateTime.UtcNow
            };
            if (j["attributions"] is JArray atts)
                foreach (var a in atts)
                    ep.Attributions.Add(new IonAttribution { Html = (string)a["html"], Collapsible = (bool?)a["collapsible"] ?? false });
            ep.ExpiresUtc = TokenExpiry(ep.AccessToken) ?? ep.FetchedUtc.AddMinutes(55);

            lock (_lock) _endpoints[key] = ep;
            fromMemory = false;
            return ep;
        }

        /// <summary>
        /// The logos ion asks to show with an asset (the Cesium ion logo, and e.g. Google's for Google tiles): one line
        /// per image in the credits, with its description and address.
        /// </summary>
        public static IEnumerable<string> LogoNotes(IonEndpoint ep)
        {
            if (ep == null) yield break;
            var html = string.Join(" ", ep.Attributions.Select(x => x.Html ?? ""));
            foreach (Match m in Regex.Matches(html, "<img[^>]*?alt=\"([^\"]*)\"[^>]*?src=\"([^\"]*)\"|<img[^>]*?src=\"([^\"]*)\"[^>]*?alt=\"([^\"]*)\""))
            {
                string alt = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[4].Value;
                string src = m.Groups[1].Success ? m.Groups[2].Value : m.Groups[3].Value;
                yield return "Show the " + alt + " logo with the attribution: " + src;
            }
        }

        /// <summary>When a token stops working, read from the token itself (a JWT carries an "exp" time). Null if it has none.</summary>
        private static DateTime? TokenExpiry(string jwt)
        {
            try
            {
                var parts = (jwt ?? "").Split('.');
                if (parts.Length < 2) return null;
                var p = parts[1].Replace('-', '+').Replace('_', '/');
                p = p.PadRight(p.Length + (4 - p.Length % 4) % 4, '=');
                var exp = (long?)JObject.Parse(Encoding.UTF8.GetString(System.Convert.FromBase64String(p)))["exp"];
                return exp.HasValue ? DateTimeOffset.FromUnixTimeSeconds(exp.Value).UtcDateTime : (DateTime?)null;
            }
            catch { return null; }
        }

        /// <summary>
        /// The assets in the user's account ("My Assets"). Needs a token with the assets:list scope;
        /// the default token only has assets:read.
        /// </summary>
        public static List<JObject> Assets(string token)
        {
            var list = new List<JObject>();
            for (int page = 1; page <= 100; page++)
            {
                JObject j;
                try { j = GetJson($"{Api}/v1/assets?limit=100&page={page}", token, "Listing Cesium ion assets"); }
                catch (Exception ex) when (ex.Message.Contains("HTTP 403") || ex.Message.Contains("HTTP 401"))
                {
                    throw new Exception(ex.Message + " Listing assets needs a token with the assets:list scope, which the default token doesn't have. " +
                        "Make a token with it at ion.cesium.com > Access Tokens.");
                }
                var items = (j["items"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
                list.AddRange(items);
                long total = (long?)j["total"] ?? list.Count;
                if (items.Count == 0 || list.Count >= total) break;
            }
            return list;
        }

        // Asset names, per token and asset, so each is asked for once.
        private static readonly Dictionary<string, string> _names = new Dictionary<string, string>();

        /// <summary>
        /// The asset's name in Cesium ion ("Bing Maps Aerial", "Cesium World Terrain"), or null if it can't be read
        /// (the token needs the assets:read scope, which the default token has).
        /// </summary>
        public static string AssetName(string token, long assetId)
        {
            string key = CacheKey(token, assetId);
            lock (_lock) { if (_names.TryGetValue(key, out var known)) return known; }
            string name = null;
            try { name = (string)GetJson($"{Api}/v1/assets/{assetId}", token, "Reading the asset's name")["name"]; } catch { }
            lock (_lock) { _names[key] = name; }
            return name;
        }

        /// <summary>
        /// Plain text from an attribution's HTML: images become their description ("Cesium ion"), links their text,
        /// and a Markdown link [text](url) its text.
        /// </summary>
        public static string HtmlToText(string html)
        {
            if (string.IsNullOrEmpty(html)) return string.Empty;
            var s = Regex.Replace(html, "<img[^>]*?alt=\"([^\"]*)\"[^>]*>", "$1", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, "<[^>]+>", " ");
            s = Regex.Replace(s, @"!?\[([^\]]*)\]\([^)]*\)", "$1");
            s = WebUtility.HtmlDecode(s);
            return Regex.Replace(s, @"\s+", " ").Trim();
        }
    }
}
