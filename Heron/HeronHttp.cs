using System;
using System.IO;
using System.Net.Http;
using System.Threading;

namespace Heron
{
    /// <summary>
    /// Web requests for components.  These wait for the answer, and throw if the server cannot be reached or returns an error.
    /// </summary>
    internal static class HeronHttp
    {
        // One HttpClient for everything: it is made to be shared between threads and re-uses connections.
        // No cookies, so that one request cannot affect another.  The time limit is the default of 100 seconds.
        private static readonly HttpClient _http = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        /// <summary>Text of a web page or service.</summary>
        /// <param name="timeoutSeconds">Time limit for the whole answer. Without it only the server's first response is limited, to 100 seconds.</param>
        public static string GetString(string url, int? timeoutSeconds = null)
        {
            using (var cancel = new CancellationTokenSource())
            {
                if (timeoutSeconds.HasValue) cancel.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds.Value));
                var wait = timeoutSeconds.HasValue ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead;

                using (var response = Send(url, wait, cancel.Token))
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
                stream.CopyTo(file);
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

                using (var response = Send(url, HttpCompletionOption.ResponseContentRead, CancellationToken.None, userAgent))
                using (var stream = response.Content.ReadAsStream())
                using (var file = File.Create(filename))
                    stream.CopyTo(file);
            }
            catch (Exception e) when (!(e is HttpRequestException))
            {
                throw new HttpRequestException(e.Message, e);
            }
        }

        private static HttpResponseMessage Send(string url, HttpCompletionOption wait, CancellationToken cancel, string userAgent = null)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                if (!string.IsNullOrEmpty(userAgent)) request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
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
