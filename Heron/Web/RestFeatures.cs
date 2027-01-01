// The features of one layer of an ArcGIS REST service inside one area, for Get REST Vector.
//
// A service only sends so many features at once, often 1000 or 2000. The usual way to get the rest is to ask for the next page
// ("skip the first 1000"), but the service doesn't have to count in the same order each time. Then some features come twice and others
// never do (issue #100). So this doesn't use pages:
//   1. Ask for the ID of every feature in the area. Services send this list whole, also when there are more features than they send at once.
//   2. Ask for the features in the area, the same way as always. If they are all there, that's it, in the order the service sent them.
//      Both questions go out at the same time, because a slow service can take ten seconds for each.
//   3. If not, ask for the missing ones by their IDs, in groups that the service can send at once. Then put all of them in order of ID.
//   4. If some still didn't come, ask for them in smaller groups. The caller is told how many never came.
//
// A layer without IDs can't be checked this way. For those, NoIds is true and the caller decides what to do.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Heron
{
    internal sealed class RestFeatures
    {
        /// <summary>The service's answer, as one text with all the features in it, for GDAL's ESRIJSON driver.</summary>
        public string Json;

        /// <summary>How many features the area has, or -1 if the service doesn't say.</summary>
        public int InArea = -1;

        /// <summary>How many of those never came, even after asking again.</summary>
        public int Missing;

        /// <summary>How many the service sent at once, if that wasn't all of them, or 0.</summary>
        public int SentAtOnce;

        /// <summary>True if the layer has more features in the area than were sent, and no IDs to ask for the rest with.</summary>
        public bool NoIds;

        // After this many groups that gave an error or nothing at all, stop asking
        private const int MostFailures = 12;

        /// <param name="layerUrl">Address of the layer, ending in its number and a slash.</param>
        /// <param name="area">The part of the query that says which area: geometry, geometryType, inSR and spatialRel.</param>
        /// <param name="answer">The part of the query that says what to send: outFields, outSR and so on.</param>
        /// <param name="areaQuery">The full address that asks for the features in the area.</param>
        /// <param name="cancel">Stops the download, also while it waits for an answer.</param>
        /// <param name="progress">Is told what is going on, in a few words.</param>
        public static RestFeatures Download(string layerUrl, string area, string answer, string areaQuery, CancellationToken cancel = default, Action<string> progress = null)
        {
            var result = new RestFeatures();
            string query = layerUrl + "query";
            progress?.Invoke("Downloading...");

            // The two questions.  Each waits for its answer on a thread of its own
            var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            var askIds = Task.Run(() => HeronHttp.GetString(query + "?where=&" + area + "&returnIdsOnly=true&returnGeometry=false&f=json", stop.Token));
            var askFeatures = Task.Run(() => HeronHttp.GetString(areaQuery, stop.Token));

            // 1. The IDs
            string idField = null;
            List<string> ids = null;
            try
            {
                var list = Read(askIds.GetAwaiter().GetResult());
                idField = (string)(list["objectIdFieldName"] as JValue);
                // Without features in the area some services send no list, only the name of the field
                if (!string.IsNullOrEmpty(idField)) ids = InOrder((list["objectIds"] as JArray ?? new JArray()).Select(id => id.ToString()).Distinct());
            }
            // With an error from the service, go on without the IDs
            catch (WebServiceException e) when (e.StatusCode != null) { }
            // No answer at all: waiting for the features as well would only take longer
            catch { stop.Cancel(); throw; }

            // 2. The features in the area, as far as the service sends them at once
            var all = Read(askFeatures.GetAwaiter().GetResult());
            var features = all["features"] as JArray;
            bool more = TakeMoreMark(all);
            if (features == null) { result.Json = AsText(all); return result; } // GDAL says what is wrong with it
            if (ids == null) { result.NoIds = more; result.Json = AsText(all); return result; }
            result.InArea = ids.Count;

            // The features by ID, which also leaves out any that came twice
            var have = new Dictionary<string, JToken>();
            foreach (var feature in features)
            {
                string id = IdOf(feature, idField);
                if (id == null) // the service keeps its IDs to itself, so only the number of features can be checked
                {
                    if (!more && features.Count >= ids.Count) { result.Json = AsText(all); return result; }
                    result.NoIds = true;
                    result.Json = AsText(all);
                    return result;
                }
                have.TryAdd(id, feature);
            }

            var missing = ids.Where(id => !have.ContainsKey(id)).ToList();
            if (missing.Count > 0)
            {
                // 3 and 4. The rest
                result.SentAtOnce = features.Count;
                AskById(query, idField, answer, missing, Math.Max(features.Count, 1), have, cancel, progress);
                result.Missing = ids.Count(id => !have.ContainsKey(id));
                all["features"] = new JArray(InOrder(have.Keys).Select(id => have[id]));
            }
            else if (have.Count < features.Count) all["features"] = new JArray(have.Values);

            result.Json = AsText(all);
            return result;
        }

        /// <summary>Asks for features by their IDs, "size" at a time, and adds them to "have".</summary>
        private static void AskById(string query, string idField, string answer, List<string> ids, int size, Dictionary<string, JToken> have, CancellationToken cancel, Action<string> progress)
        {
            var groups = new Queue<List<string>>(Groups(ids, size));
            bool post = true;
            int failures = 0, all = have.Count + ids.Count;
            while (groups.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                progress?.Invoke(have.Count.ToString("N0", CultureInfo.InvariantCulture) + " of " + all.ToString("N0", CultureInfo.InvariantCulture) + "...");
                var group = groups.Dequeue();
                string ask = "objectIds=" + string.Join("%2C", group) + "&" + answer;
                int before = have.Count;
                try
                {
                    // A long list of IDs doesn't fit in an address, so it is sent as a form (POST)
                    var some = Read(post ? HeronHttp.PostForm(query, ask, cancel) : HeronHttp.GetString(query + "?" + ask, cancel));
                    foreach (var feature in some["features"] as JArray ?? new JArray())
                    {
                        string id = IdOf(feature, idField);
                        if (id != null) have.TryAdd(id, feature);
                    }
                }
                catch (WebServiceException e) when (post && e.StatusCode != null && (int)e.StatusCode is 403 or 404 or 405 or 411 or 501)
                {
                    // This service, or something on the way to it, doesn't allow forms. Use addresses, with few enough IDs to fit
                    post = false;
                    var rest = group.Concat(groups.SelectMany(g => g)).ToList();
                    groups = new Queue<List<string>>(Groups(rest, Math.Min(size, 100)));
                    continue;
                }
                catch (WebServiceException e) when (e.StatusCode != null)
                {
                    // Often the group was too much for the service, so it is tried again in halves below. If it's one feature that the
                    // service can't send, only that one ends up missing
                }

                var left = group.Where(id => !have.ContainsKey(id)).ToList();
                if (left.Count == 0) continue;
                if (have.Count > before) { groups.Enqueue(left); continue; } // it sent a part, so ask for the rest
                if (++failures > MostFailures) return;
                if (group.Count > 1) foreach (var half in Groups(left, (left.Count + 1) / 2)) groups.Enqueue(half);
            }
        }

        private static IEnumerable<List<string>> Groups(List<string> ids, int size)
        {
            for (int i = 0; i < ids.Count; i += size) yield return ids.GetRange(i, Math.Min(size, ids.Count - i));
        }

        /// <summary>IDs are nearly always whole numbers. Sorted as text, 10 would come before 9.</summary>
        private static List<string> InOrder(IEnumerable<string> ids) =>
            ids.OrderBy(id => long.TryParse(id, out long number) ? number : long.MaxValue).ThenBy(id => id, StringComparer.Ordinal).ToList();

        /// <summary>The ID of a feature, or null. Some services write the field's name with other capitals here than in the list of IDs.</summary>
        private static string IdOf(JToken feature, string idField)
        {
            var id = (feature["attributes"] as JObject)?.GetValue(idField, StringComparison.OrdinalIgnoreCase);
            return id == null || id.Type == JTokenType.Null ? null : id.ToString();
        }

        /// <summary>
        /// True if the service says that there are more features than it sent. The mark is taken out, because GDAL would see it and ask for
        /// the next page itself.
        /// </summary>
        private static bool TakeMoreMark(JObject answer)
        {
            bool more = false;
            foreach (var part in new[] { answer, answer["properties"] as JObject })
            {
                if (part?["exceededTransferLimit"] is JValue { Type: JTokenType.Boolean } mark) more |= (bool)mark;
                part?.Remove("exceededTransferLimit");
            }
            return more;
        }

        /// <summary>
        /// The answer as text again. The empty list of converters matters: ToString(Formatting.None) without it is new in Newtonsoft.Json 13.0.4.
        /// Heron is built with that version, but Rhino can load an older one, and then the component fails with "Method not found".
        /// </summary>
        private static string AsText(JObject json) => json.ToString(Formatting.None, Array.Empty<JsonConverter>());

        /// <summary>Reads an answer. Unlike JObject.Parse, texts that look like dates stay exactly as they are.</summary>
        private static JObject Read(string text)
        {
            try
            {
                using (var reader = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None })
                {
                    var json = JObject.Load(reader);
                    if (!(json["error"] is JObject)) return json;
                }
            }
            catch (JsonException) { }
            return WebErrors.ReadJson(text); // throws, with a message that says what is wrong
        }
    }

    /// <summary>A text that GDAL can open as if it were a file. It is only in memory, until this is disposed (the end of a "using").</summary>
    internal sealed class GdalMemoryFile : IDisposable
    {
        public string Path { get; }

        public GdalMemoryFile(string text, string extension)
        {
            Path = "/vsimem/heron_" + Guid.NewGuid().ToString("N") + extension;
            OSGeo.GDAL.Gdal.FileFromMemBuffer(Path, System.Text.Encoding.UTF8.GetBytes(text));
        }

        public void Dispose() => OSGeo.GDAL.Gdal.Unlink(Path);
    }
}
