using System;
using System.IO;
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
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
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

                using (var response = Send(url, wait, cancel.Token, headers))
                using (var reader = new StreamReader(response.Content.ReadAsStream()))
                    return reader.ReadToEnd();
            }
        }

        /// <summary>Saves a web file to disk, replacing any file that is already there.</summary>
        public static void DownloadFile(string url, string filename)
        {
            using (var response = Send(url, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None))
            using (var stream = response.Content.ReadAsStream())
            using (var file = File.Create(filename))
            {
                try
                {
                    stream.CopyTo(file);
                }
                catch
                {
                    file.Dispose();
                    File.Delete(filename); // do not leave part of a file behind
                    throw;
                }
            }
        }

        /// <summary>
        /// Saves a map tile to disk.  Nothing is saved unless the whole tile arrives, because components re-use the tiles they find there.
        /// Any problem is thrown as an HttpRequestException.
        /// </summary>
        /// <param name="userAgent">Some servers, OpenStreetMap's for example, can refuse requests without one.</param>
        public static void DownloadTile(string url, string filename, string userAgent = null)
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
                using (var stream = response.Content.ReadAsStream())
                using (var file = File.Create(filename))
                    stream.CopyTo(file);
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
        public static string DownloadTileWithHeader(string url, string filename, string headerName)
        {
            try
            {
                using (var response = Send(url, HttpCompletionOption.ResponseContentRead, CancellationToken.None, ("User-Agent", null)))
                {
                    using (var stream = response.Content.ReadAsStream())
                    using (var file = File.Create(filename))
                        stream.CopyTo(file);
                    return response.Headers.TryGetValues(headerName, out var values) ? string.Join(", ", values) : null;
                }
            }
            catch (Exception e) when (!(e is HttpRequestException))
            {
                throw new HttpRequestException(e.Message, e);
            }
        }

        /// <summary>
        /// Saves a web file to disk without making the caller wait, and without a time limit.
        /// The file only appears, or replaces an older one, once all of it has arrived.
        /// </summary>
        /// <param name="progress">Called a few times a second, not on the UI thread, with the bytes so far and the total if the server gave it.</param>
        public static async Task DownloadFileAsync(Uri url, string filename, Action<long, long?> progress, CancellationToken cancel)
        {
            string partFile = filename + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                    using (var response = await _httpNoLimit.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false))
                    {
                        response.EnsureSuccessStatusCode();
                        long? total = response.Content.Headers.ContentLength;
                        using (var stream = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false))
                        using (var file = File.Create(partFile))
                        {
                            var buffer = new byte[81920];
                            long received = 0;
                            var sinceReport = System.Diagnostics.Stopwatch.StartNew();
                            int read;
                            while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cancel).ConfigureAwait(false)) > 0)
                            {
                                file.Write(buffer, 0, read);
                                received += read;
                                if (sinceReport.ElapsedMilliseconds < 250) continue;
                                progress(received, total);
                                sinceReport.Restart();
                            }
                            progress(received, total);
                        }
                    }
                }
                cancel.ThrowIfCancellationRequested();
                File.Move(partFile, filename, true);
            }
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

        private static HttpResponseMessage Send(string url, HttpCompletionOption wait, CancellationToken cancel, params (string Name, string Value)[] headers)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                foreach (var header in headers)
                    if (!string.IsNullOrEmpty(header.Value)) request.Headers.TryAddWithoutValidation(header.Name, header.Value);

                var response = _http.Send(request, wait, cancel);
                try
                {
                    return response.EnsureSuccessStatusCode();
                }
                catch
                {
                    response.Dispose();
                    throw;
                }
            }
        }
    }
}
