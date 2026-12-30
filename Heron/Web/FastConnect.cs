// Connects to a web server without getting stuck on an address that doesn't answer.
//
// Many servers have two kinds of address, IPv6 (new) and IPv4 (old). Some publish an IPv6 address that doesn't work. .NET tries the
// addresses one at a time, and can wait more than a minute for the first before it tries the second, with Rhino frozen all that time.
// Web browsers and GDAL don't wait: if one address hasn't answered after a moment they also try the next, and use whichever answers first.
// This does the same (it's called "Happy Eyeballs", RFC 8305).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Heron
{
    internal static class FastConnect
    {
        // How long one address gets before the next is tried as well
        private const int HeadStartMilliseconds = 300;

        /// <summary>For SocketsHttpHandler.ConnectCallback.</summary>
        public static async ValueTask<Stream> Connect(SocketsHttpConnectionContext context, CancellationToken cancel)
        {
            var host = context.DnsEndPoint;
            var addresses = await Dns.GetHostAddressesAsync(host.Host, cancel).ConfigureAwait(false);
            var socket = await ConnectFirst(TakeTurns(addresses), host.Port, cancel).ConfigureAwait(false);
            return new NetworkStream(socket, true);
        }

        /// <summary>The addresses in the order the computer prefers, but with the two kinds taking turns.</summary>
        internal static List<IPAddress> TakeTurns(IPAddress[] addresses)
        {
            if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
            var first = addresses.Where(a => a.AddressFamily == addresses[0].AddressFamily).ToList();
            var other = addresses.Where(a => a.AddressFamily != addresses[0].AddressFamily).ToList();
            var turns = new List<IPAddress>();
            for (int i = 0; i < Math.Max(first.Count, other.Count); i++)
            {
                if (i < first.Count) turns.Add(first[i]);
                if (i < other.Count) turns.Add(other[i]);
            }
            return turns;
        }

        /// <summary>Connects to whichever address answers first. Throws the first address's error if none of them do.</summary>
        internal static async Task<Socket> ConnectFirst(List<IPAddress> addresses, int port, CancellationToken cancel)
        {
            var tries = new List<Task<Socket>>();
            Exception problem = null;
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                try
                {
                    int next = 0;
                    while (next < addresses.Count || tries.Count > 0)
                    {
                        if (next < addresses.Count) tries.Add(Try(addresses[next++], port, stop.Token));

                        // Wait for an answer. While there are other addresses left, only for a moment
                        var answer = Task.WhenAny(tries);
                        if (next < addresses.Count) await Task.WhenAny(answer, Task.Delay(HeadStartMilliseconds, stop.Token)).ConfigureAwait(false);
                        else await answer.ConfigureAwait(false);
                        cancel.ThrowIfCancellationRequested();
                        if (!answer.IsCompleted) continue;

                        var done = await answer.ConfigureAwait(false);
                        tries.Remove(done);
                        try { return await done.ConfigureAwait(false); }
                        catch (Exception e) when (!cancel.IsCancellationRequested) { problem ??= e; } // go on with the others
                    }
                    throw problem;
                }
                finally
                {
                    // Give up on the slower ones. One that connects at the last moment is closed again
                    stop.Cancel();
                    foreach (var late in tries)
                        _ = late.ContinueWith(t => { if (t.Status == TaskStatus.RanToCompletion) t.Result.Dispose(); else _ = t.Exception; }, TaskScheduler.Default);
                }
            }
        }

        private static async Task<Socket> Try(IPAddress address, int port, CancellationToken cancel)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(address, port, cancel).ConfigureAwait(false);
                return socket;
            }
            catch { socket.Dispose(); throw; }
        }
    }
}
