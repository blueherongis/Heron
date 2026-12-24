// Cesium ion 3D Tiles: the Google 3D Tiles engine (Components/Utilities/Google3DTiles), pointed at Cesium ion.
//
// The tile tree, boundary test, downloads, cache, reading and preview are all shared with the Google components.
// What differs, and is replaced here:
//   - the root comes from the asset's endpoint (see CesiumIon.cs), not from Google's root.json
//   - links in a tileset are relative to that tileset's own address, and keep its "?v=" version
//   - requests are signed with the asset's access token in a header, and the token is renewed when it expires
//   - an asset ion links to elsewhere (Google Photorealistic 3D Tiles, asset 2275207) is read from that address,
//     which carries its own key, with no ion token
//   - many tiles are .b3dm (an older 3D Tiles format) rather than .glb: they are turned into .glb when downloaded
//     (B3dm.cs), and their feature properties are saved next to them (FeatureProperties.cs)

using Heron.Utilities.Google3DTiles;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;

namespace Heron
{
    public sealed class CesiumTilesApi : GoogleTilesApi
    {
        private readonly string _token;
        private readonly long _assetId;
        private IonEndpoint _endpoint;
        private readonly object _lock = new object();

        // Root tilesets in memory, per token and asset, for as long as the endpoint is good.
        private static readonly Dictionary<string, (string Json, DateTime FetchedUtc)> _roots = new Dictionary<string, (string, DateTime)>();
        private static readonly object _rootsLock = new object();

        public CesiumTilesApi(string token, long assetId, string cacheFolder) : base(token, cacheFolder)
        {
            _token = token;
            _assetId = assetId;
        }

        // Used in the Info lines ("downloaded from ..."): for a linked asset, the other company's server.
        public override string ServerName => _external && _endpoint?.Options?["url"] != null
            ? new Uri((string)_endpoint.Options["url"]).Host + " (linked by Cesium ion)" : "Cesium ion";

        /// <summary>The asset's endpoint, after GetRootTileset: its type and attribution.</summary>
        public IonEndpoint Endpoint => _endpoint;

        // Tiles of different assets in one cache folder never share a file name.
        protected override string CacheKeyPrefix => "ion" + _assetId + "|";

        private bool _endpointFromMemory;
        private bool _external; // tiles are kept by another company; links carry that company's key, not the ion token

        public override Tileset GetRootTileset()
        {
            var ep = CesiumIon.Endpoint(_token, _assetId, out _endpointFromMemory);
            if (ep.Type != "3DTILES")
                throw new Exception($"Cesium ion asset {_assetId} is {Describe(ep)}, not 3D Tiles.");
            // Assets kept elsewhere (externalType set) give their own root address in "options", e.g. Google's root.json
            // with a key that ion provides. Those files are fetched straight from there (see Send).
            string rootUrl = ep.Url;
            if (!string.IsNullOrEmpty(ep.ExternalType)) rootUrl = (string)ep.Options?["url"];
            if (string.IsNullOrEmpty(rootUrl))
                throw new Exception($"Cesium ion asset {_assetId} is {Describe(ep)}, and ion gave no address for its tileset.");
            lock (_lock) { _endpoint = ep; _external = !string.IsNullOrEmpty(ep.ExternalType); }

            string key = _token.GetHashCode() + "|" + _assetId;
            string json = null;
            lock (_rootsLock)
                if (_roots.TryGetValue(key, out var r) && r.FetchedUtc > ep.FetchedUtc.AddSeconds(-1)) json = r.Json;
            LastRootFromCache = json != null;
            if (json == null)
            {
                using (var resp = Send(HttpMethod.Get, rootUrl))
                {
                    if (!resp.IsSuccessStatusCode) throw new Exception($"HTTP {(int)resp.StatusCode} when fetching the tileset of Cesium ion asset {_assetId}.");
                    json = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                }
                lock (_rootsLock) _roots[key] = (json, DateTime.UtcNow);
            }
            return ParseTileset(json, rootUrl) ?? throw new Exception("Failed to read the tileset of Cesium ion asset " + _assetId + ".");
        }

        public override IEnumerable<string> RootInfo()
        {
            yield return "Cesium ion asset " + _assetId + (_endpointFromMemory ? " (endpoint reused from memory)" : " (endpoint fetched from Cesium ion)");
            yield return LastRootFromCache ? "Root tileset reused from memory." : "Root tileset fetched from " + ServerName + ".";
        }

        private static string Describe(IonEndpoint ep) =>
            (ep.Type ?? "an unknown type") + (string.IsNullOrEmpty(ep.ExternalType) ? "" : " (" + ep.ExternalType + ")");

        /// <summary>Reads a tileset and makes all its links full addresses, so they work from anywhere.</summary>
        protected override Tileset ParseTileset(string json, string jsonUri)
        {
            var ts = JsonConvert.DeserializeObject<Tileset>(json);
            if (ts?.Root == null) return ts;
            var stack = new Stack<TileNode>();
            stack.Push(ts.Root);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                if (n.Content != null)
                {
                    var link = n.Content.EffectiveUri;
                    if (!string.IsNullOrEmpty(link)) { n.Content.Uri = Resolve(jsonUri, link); n.Content.Url = null; }
                }
                if (n.Children != null) foreach (var c in n.Children) stack.Push(c);
            }
            return ts;
        }

        /// <summary>
        /// A link relative to the tileset it is in, as a full address. Like CesiumJS, the tileset's query
        /// (e.g. "?v=21", the dataset version) is kept on the links, unless a link has its own value.
        /// </summary>
        internal static string Resolve(string baseUrl, string link)
        {
            var abs = new Uri(new Uri(baseUrl), link);
            var baseQuery = new Uri(baseUrl).Query.TrimStart('?');
            if (string.IsNullOrEmpty(baseQuery)) return abs.AbsoluteUri;
            var own = abs.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=')[0]).ToHashSet();
            var add = baseQuery.Split('&', StringSplitOptions.RemoveEmptyEntries).Where(p => !own.Contains(p.Split('=')[0])).ToList();
            if (add.Count == 0) return abs.AbsoluteUri;
            var builder = new UriBuilder(abs);
            builder.Query = string.Join("&", abs.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Concat(add));
            return builder.Uri.AbsoluteUri;
        }

        // Links are full addresses already (see ParseTileset); the access token goes in a header, not the address.
        protected override string BuildUrl(string relative) => relative;

        /// <summary>Sends a request with the asset's access token. If ion has turned the token down (it lasts an hour), gets a new one and tries once more.</summary>
        protected override HttpResponseMessage Send(HttpMethod method, string url)
        {
            IonEndpoint ep;
            bool external;
            lock (_lock) { ep = _endpoint; external = _external; }
            // Another company's server: its key is already in the address (kept on every link by Resolve), and an
            // ion token in the header could be refused, so none is sent. A rejected session is handled by the engine.
            if (external) return CesiumIon.Send(method, url, null);
            if (ep == null || DateTime.UtcNow >= ep.ExpiresUtc.AddMinutes(-5)) ep = Renew();
            var resp = CesiumIon.Send(method, url, ep.AccessToken);
            if ((int)resp.StatusCode != 401) return resp;
            resp.Dispose();
            CesiumIon.Forget(_token, _assetId);
            return CesiumIon.Send(method, url, Renew().AccessToken);
        }

        private IonEndpoint Renew()
        {
            var ep = CesiumIon.Endpoint(_token, _assetId, out _);
            lock (_lock) _endpoint = ep;
            return ep;
        }

        protected override void OnSessionRejected() => CesiumIon.Forget(_token, _assetId);

        /// <summary>Turns a downloaded tile into a GLB, and saves its feature properties next to it.</summary>
        protected override byte[] PrepareContent(byte[] data, string uri, string local)
        {
            data = B3dm.Unzip(data);
            if (B3dm.IsB3dm(data))
            {
                var glb = B3dm.ToGlb(data, out var props);
                FeatureProperties.Write(local, props);
                return glb;
            }
            var result = base.PrepareContent(data, uri, local); // a GLB, or throws
            FeatureProperties.Write(local, null);
            return B3dm.FoldCesiumRtc(B3dm.PadChunks(result));
        }
    }
}
