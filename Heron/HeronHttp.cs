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

        private static HttpResponseMessage Send(string url, HttpCompletionOption wait, CancellationToken cancel)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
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
