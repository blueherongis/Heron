using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Heron
{
    /// <summary>
    /// Web requests for components.  These wait for the answer, and throw if the server cannot be reached or returns an error.
    /// </summary>
    internal static class HeronHttp
    {
        // One HttpClient for everything: it is made to be shared between threads and re-uses connections.
        // No cookies, so that one request cannot affect another.  The time limit is the default of 100 seconds.
        private static readonly SocketsHttpHandler _handler = new SocketsHttpHandler
        {
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = FastConnect.Connect // doesn't wait long for an address that doesn't answer
        };
        private static readonly HttpClient _http = new HttpClient(_handler, false);

        // For background downloads: no time limit, because large OSM searches can take minutes to start.
        private static readonly HttpClient _httpNoLimit = new HttpClient(_handler, false) { Timeout = Timeout.InfiniteTimeSpan };

        /// <summary>
        /// An environment variable, such as an API key, or null. A program only sees the variables that were set when it
        /// started, so on Windows this also looks in the saved user and system variables: a key added while Rhino is
        /// open is found without restarting Rhino. (On a Mac only the first lookup applies.)
        /// </summary>
        public static string EnvironmentValue(string name)
        {
            string v = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(v) && OperatingSystem.IsWindows())
            {
                try { v = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User); } catch { }
                if (string.IsNullOrWhiteSpace(v))
                    try { v = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine); } catch { }
            }
            return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        }

        /// <summary>The name Heron gives to servers that ask for one.</summary>
        public const string UserAgent = "heron (blueherongis@gmail.com)";

        /// <summary>Text of a web page or service.</summary>
        /// <param name="timeoutSeconds">Time limit for the whole answer. Without it only the server's first response is limited, to 100 seconds.</param>
        /// <param name="headers">Extra headers to send, for example an API key.</param>
        public static string GetString(string url, int? timeoutSeconds = null, params (string Name, string Value)[] headers)
        {
            using (var cancel = new CancellationTokenSource())
            {
                if (timeoutSeconds.HasValue) cancel.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds.Value));
                var wait = timeoutSeconds.HasValue ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead;

                try
                {
                    using (var response = Send(url, wait, cancel.Token, headers))
                    using (var text = new MemoryStream())
                    {
                        Copy(response, text, cancel.Token);
                        text.Position = 0;
                        using (var reader = new StreamReader(text)) return reader.ReadToEnd();
                    }
                }
                catch (OperationCanceledException e) { throw WebErrors.Explain(e, timeoutSeconds ?? 100); }
            }
        }

        /// <summary>Text of a web page or service, for background downloads: "cancel" also stops a request that is waiting for its answer.</summary>
        public static string GetString(string url, CancellationToken cancel)
        {
            using (var response = Send(url, HttpCompletionOption.ResponseHeadersRead, cancel)) return ReadText(response, cancel);
        }

        private static string ReadText(HttpResponseMessage response, CancellationToken cancel)
        {
            using (var text = new MemoryStream())
            {
                Copy(response, text, cancel);
                text.Position = 0;
                using (var reader = new StreamReader(text)) return reader.ReadToEnd();
            }
        }

        /// <summary>Sends a filled-in form (POST) and returns the text of the answer.  For questions that are too long for an address.</summary>
        /// <param name="form">The fields the way they are in an address: "name=value&amp;name=value".</param>
        public static string PostForm(string url, string form, CancellationToken cancel = default)
        {
            var content = new StringContent(form, System.Text.Encoding.UTF8, "application/x-www-form-urlencoded");
            using (var response = Send(url, HttpCompletionOption.ResponseHeadersRead, cancel, content)) return ReadText(response, cancel);
        }

        // A download that has started may take as long as it needs, but stops when nothing at all has arrived for this long.
        private const int QuietSeconds = 100;

        /// <summary>Reads all of an answer into "to".  Without the limit, a server that goes quiet halfway would freeze Rhino.</summary>
        private static void Copy(HttpResponseMessage response, Stream to, CancellationToken cancel)
        {
            using (var stream = response.Content.ReadAsStream())
            using (var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                var buffer = new byte[81920];
                try
                {
                    while (true)
                    {
                        quiet.CancelAfter(TimeSpan.FromSeconds(QuietSeconds)); // starts counting again for each piece
                        int read = stream.ReadAsync(buffer, 0, buffer.Length, quiet.Token).GetAwaiter().GetResult();
                        if (read == 0) return;
                        to.Write(buffer, 0, read);
                    }
                }
                catch (OperationCanceledException e) when (!cancel.IsCancellationRequested) { throw WebErrors.Explain(e, QuietSeconds); }
                catch (HttpIOException e) { throw WebErrors.Explain(e); }
            }
        }

        /// <summary>
        /// Saves a file safely.  It is written under another name first, checked, and only then given its real name, so a download that
        /// fails or turns out to be a web page never replaces a good file from before.
        /// </summary>
        /// <param name="check">Returns what is wrong with the file, or null.  See WebErrors, for example WebErrors.ImageProblem.</param>
        private static void Save(string filename, Action<Stream> write, Func<string, string> check)
        {
            string part = filename + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                using (var file = File.Create(part)) write(file);
                string problem = check?.Invoke(part);
                if (problem != null) throw new WebServiceException(problem);
                Replace(part, filename);
            }
            finally
            {
                if (File.Exists(part)) File.Delete(part);
            }
        }

        /// <summary>Gives a finished file its real name, in place of an older one.</summary>
        private static void Replace(string part, string filename)
        {
            try { File.Move(part, filename, true); }
            // Windows can refuse this while another program has the old file open, but still allow writing into it
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { File.Copy(part, filename, true); }
        }

        /// <summary>Saves a web file to disk, replacing any file that is already there.</summary>
        /// <param name="check">Returns what is wrong with the file, or null.  A file with a problem isn't kept.</param>
        public static void DownloadFile(string url, string filename, Func<string, string> check = null)
        {
            using (var response = Send(url, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None))
                Save(filename, file => Copy(response, file, CancellationToken.None), check);
        }

        /// <summary>
        /// Saves a map tile to disk.  Nothing is saved unless the whole tile arrives, because components re-use the tiles they find there.
        /// Any problem is thrown as an HttpRequestException.
        /// </summary>
        /// <param name="userAgent">Some servers, OpenStreetMap's for example, can refuse requests without one.</param>
        /// <param name="check">Returns what is wrong with the file, or null.  A file with a problem isn't kept.</param>
        public static void DownloadTile(string url, string filename, string userAgent = null, Func<string, string> check = null)
        {
            try
            {
                var uri = new Uri(url);
                if (uri.IsFile) // tiles in a folder on this computer or network
                {
                    File.Copy(uri.LocalPath, filename, true);
                    return;
                }

                using (var response = Send(url, HttpCompletionOption.ResponseContentRead, CancellationToken.None, ("User-Agent", userAgent)))
                    Save(filename, file => Copy(response, file, CancellationToken.None), check);
            }
            catch (Exception e) when (!(e is HttpRequestException))
            {
                throw new HttpRequestException(e.Message, e);
            }
        }

        /// <summary>
        /// Saves one map tile to disk, like <see cref="DownloadTile"/>, and returns the value of one of the server's response
        /// headers (all its values, joined with ", "), or null if it didn't send it.  AWS Terrain Tiles name the data each tile
        /// was made from in a header, which Web Topography uses for the tile's vertical datum and credits.
        /// </summary>
        public static string DownloadTileWithHeader(string url, string filename, string headerName, Func<string, string> check = null)
        {
            try
            {
                using (var response = Send(url, HttpCompletionOption.ResponseContentRead, CancellationToken.None, ("User-Agent", null)))
                {
                    Save(filename, file => Copy(response, file, CancellationToken.None), check);
                    return response.Headers.TryGetValues(headerName, out var values) ? string.Join(", ", values) : null;
                }
            }
            catch (Exception e) when (!(e is HttpRequestException))
            {
                throw new HttpRequestException(e.Message, e);
            }
        }

        /// <summary>What a download can need besides its address.  All of it may be left out.</summary>
        public sealed class Extras
        {
            /// <summary>Fields to send as a filled-in form (POST), written the way they are in an address: "name=value&amp;name=value".</summary>
            public string Form;
            /// <summary>Explains an error from its number, the answer and the time the server asks to wait.  May return null for the usual message.</summary>
            public Func<int, string, TimeSpan?, string> Explain;
            /// <summary>Address of a page that says how long to wait after "too many requests", for a server that doesn't say so in its answer.</summary>
            public string StatusPage;
            /// <summary>Reads the time to wait from that page.</summary>
            public Func<string, TimeSpan?> ReadStatusPage;
            /// <summary>
            /// If set, a server that is busy and says how long to wait, at most a minute, is asked one more time after that.  Never more than
            /// once.  This is called with the number of seconds when the wait starts, not on the UI thread.
            /// </summary>
            public Action<int> Waiting;
        }

        /// <summary>
        /// The answer to a download request, or the error a server gave.  See <see cref="Extras.Waiting"/> for the second try.
        /// </summary>
        private static async Task<HttpResponseMessage> Ask(Uri url, Extras extras, CancellationToken cancel)
        {
            for (bool again = extras?.Waiting != null; ; again = false)
            {
                var response = await _httpNoLimit.SendAsync(Request(url, extras?.Form), HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return response;
                using (response)
                {
                    int status = (int)response.StatusCode;
                    string body = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);

                    // How long the server asks to wait: a number of seconds or a time
                    var after = response.Headers.RetryAfter;
                    TimeSpan? wait = after?.Delta ?? (after?.Date - DateTimeOffset.UtcNow);
                    if (wait == null && status == 429 && extras?.StatusPage != null)
                    {
                        try
                        {
                            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                            {
                                limit.CancelAfter(TimeSpan.FromSeconds(10));
                                using (var page = await _httpNoLimit.SendAsync(Request(new Uri(extras.StatusPage), null), limit.Token).ConfigureAwait(false))
                                    if (page.IsSuccessStatusCode) wait = extras.ReadStatusPage(await page.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false));
                            }
                        }
                        catch (Exception e) when (!cancel.IsCancellationRequested && (e is HttpRequestException || e is OperationCanceledException || e is IOException)) { } // then without it
                    }

                    bool busy = status == 429 || status == 503 || status == 504;
                    if (again && busy && wait != null && wait.Value <= TimeSpan.FromMinutes(1))
                    {
                        int seconds = Math.Max(1, (int)Math.Ceiling(wait.Value.TotalSeconds));
                        extras.Waiting(seconds);
                        await Task.Delay(TimeSpan.FromSeconds(seconds), cancel).ConfigureAwait(false);
                        continue;
                    }

                    string text = extras?.Explain?.Invoke(status, body, wait);
                    if (text != null) throw new WebServiceException(text, status);
                    throw WebErrors.FromStatus(status, body, WebErrors.KeysIn(url.AbsoluteUri));
                }
            }
        }

        private static HttpRequestMessage Request(Uri url, string form)
        {
            var request = new HttpRequestMessage(form == null ? HttpMethod.Get : HttpMethod.Post, url);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            if (form != null) request.Content = new StringContent(form, System.Text.Encoding.UTF8, "application/x-www-form-urlencoded");
            return request;
        }

        /// <summary>
        /// Saves a web file to disk without making the caller wait, and without a time limit.
        /// The file only appears, or replaces an older one, once all of it has arrived and it passed the check.
        /// </summary>
        /// <param name="check">Returns what is wrong with the file, or null.</param>
        /// <param name="progress">Called a few times a second, not on the UI thread, with the bytes so far and the total if the server gave it.</param>
        public static async Task DownloadFileAsync(Uri url, string filename, Action<long, long?> progress, CancellationToken cancel, Func<string, string> check = null, Extras extras = null)
        {
            string partFile = filename + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                using (var response = await Ask(url, extras, cancel).ConfigureAwait(false))
                {
                    long? total = response.Content.Headers.ContentLength;
                    using (var stream = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false))
                    using (var file = File.Create(partFile))
                    using (var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                    {
                        var buffer = new byte[81920];
                        long received = 0;
                        var sinceReport = System.Diagnostics.Stopwatch.StartNew();
                        while (true)
                        {
                            // There is no limit on the whole download, only on how long nothing at all arrives
                            quiet.CancelAfter(TimeSpan.FromSeconds(QuietSeconds));
                            int read = await stream.ReadAsync(buffer, 0, buffer.Length, quiet.Token).ConfigureAwait(false);
                            if (read == 0) break;
                            file.Write(buffer, 0, read);
                            received += read;
                            if (sinceReport.ElapsedMilliseconds < 250) continue;
                            progress(received, total);
                            sinceReport.Restart();
                        }
                        progress(received, total);
                    }
                }
                cancel.ThrowIfCancellationRequested();
                string problem = check?.Invoke(partFile);
                if (problem != null) throw new WebServiceException(problem);
                Replace(partFile, filename);
            }
            catch (Exception e) when (!cancel.IsCancellationRequested) { throw WebErrors.Explain(e, QuietSeconds, WebErrors.KeysIn(url.AbsoluteUri)); }
            finally
            {
                if (File.Exists(partFile)) File.Delete(partFile);
            }
        }

        /// <summary>What a server answered: its status, the body, and how long the answer may be kept.</summary>
        public sealed class Answer
        {
            public int Status;
            public byte[] Body = Array.Empty<byte>();
            /// <summary>How long the server allows the answer to be kept (Cache-Control max-age), or null if it does not say.</summary>
            public TimeSpan? MaxAge;
            public bool Ok => Status >= 200 && Status < 300;
            public string Text => System.Text.Encoding.UTF8.GetString(Body);
        }

        /// <summary>
        /// Sends a GET, or a POST when json is given, without throwing for an error status, so that the caller can read the server's
        /// own explanation in the body.  Throws only if the server cannot be reached or the request is cancelled.
        /// </summary>
        public static async Task<Answer> SendAsync(string url, string json, CancellationToken cancel)
        {
            using (var request = new HttpRequestMessage(json == null ? HttpMethod.Get : HttpMethod.Post, url))
            {
                if (json != null) request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
                using (var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancel).ConfigureAwait(false))
                {
                    return new Answer
                    {
                        Status = (int)response.StatusCode,
                        Body = await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false),
                        MaxAge = response.Headers.CacheControl?.MaxAge
                    };
                }
            }
        }

        private static HttpResponseMessage Send(string url, HttpCompletionOption wait, CancellationToken cancel, params (string Name, string Value)[] headers) =>
            Send(url, wait, cancel, null, headers);

        /// <param name="form">What to send with a POST, or null for a GET.</param>
        private static HttpResponseMessage Send(string url, HttpCompletionOption wait, CancellationToken cancel, HttpContent form, params (string Name, string Value)[] headers)
        {
            using (var request = new HttpRequestMessage(form == null ? HttpMethod.Get : HttpMethod.Post, url) { Content = form })
            {
                foreach (var header in headers)
                    if (!string.IsNullOrEmpty(header.Value)) request.Headers.TryAddWithoutValidation(header.Name, header.Value);

                // For error messages: what was sent as a key must not be shown
                string[] secrets = WebErrors.KeysIn(url).Concat(headers.Where(h => h.Name == "Authorization").Select(h => h.Value?.Replace("Bearer ", ""))).ToArray();

                HttpResponseMessage response;
                try { response = _http.Send(request, wait, cancel); }
                // If "cancel" stopped it, the caller knows the time limit and explains it
                catch (Exception e) when (!cancel.IsCancellationRequested) { throw WebErrors.Explain(e, 100, secrets); }
                if (response.IsSuccessStatusCode) return response;

                // An error: read the service's own explanation, but don't wait long for it
                using (response)
                using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                using (var body = new MemoryStream())
                {
                    try { Copy(response, body, limit.Token); }
                    catch (Exception e) when (e is OperationCanceledException || e is IOException || e is HttpRequestException) { } // then without it
                    throw WebErrors.FromStatus((int)response.StatusCode, System.Text.Encoding.UTF8.GetString(body.ToArray()), secrets);
                }
            }
        }
    }
}
