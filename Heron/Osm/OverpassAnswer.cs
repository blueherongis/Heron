using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;

namespace Heron.Osm
{
    /// <summary>Explains the answers of OpenStreetMap servers: why one was refused, and whether a downloaded file is whole and useful.</summary>
    internal static class OverpassAnswer
    {
        /// <summary>
        /// Looks through a downloaded file.  Returns what is wrong with it if it must not be kept, or null.  A server that runs out of time or
        /// memory halfway still answers "200 OK", and only says so in a remark at the end of the file.
        /// </summary>
        /// <param name="warning">For a file that is whole, but gives Import OSM nothing to draw.</param>
        public static string Problem(string file, out string warning)
        {
            warning = null;
            string problem = WebErrors.AnyDataProblem(file);
            string start = Start(file);
            if (start.StartsWith("{") && problem == null) return "The server sent JSON, which Import OSM can't read.  Write [out:xml] in the query.";
            if (start.StartsWith("<") && problem != null && WebErrors.ServiceWords(start) is string words) return Stopped(words) ?? "The server couldn't answer the query.  It said: " + words;
            if (problem != null) return problem;

            bool isOsm = false;
            long points = 0, lines = 0, groups = 0;
            string remark = null;
            try
            {
                using (var xml = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreWhitespace = true }))
                    while (xml.Read())
                    {
                        if (xml.NodeType != XmlNodeType.Element) continue;
                        switch (xml.Name)
                        {
                            case "osm": isOsm = true; break;
                            case "node": points++; break;
                            case "way": lines++; break;
                            case "relation": groups++; break;
                            case "remark": remark = xml.ReadString().Trim(); break;
                        }
                        if (!isOsm) return "The server sent something else than an .osm file.";
                    }
            }
            catch (XmlException)
            {
                return isOsm ? "The file stops in the middle, so it wasn't kept.  Try again." : "The server sent something else than an .osm file.";
            }

            if (!string.IsNullOrEmpty(remark))
            {
                if (Regex.IsMatch(remark, "error|timed out|out of memory", RegexOptions.IgnoreCase))
                    return Stopped(remark) ?? "The server stopped before it had everything, so the file wasn't kept.  It said: " + remark;
                warning = "The server said: " + remark;
            }
            else if (points + lines + groups == 0) warning = "The server found nothing.  Check the search term or the query, and where the Boundary is.";
            else if (points == 0) warning = "The file has lines or groups but not the points they are made of, so Import OSM can't draw them.  End the query with (._;>;); out;";
            return null;
        }

        /// <summary>For a query that took too much time or memory.  Null if it is about something else.</summary>
        private static string Stopped(string words)
        {
            bool time = words.Contains("timed out", StringComparison.OrdinalIgnoreCase), memory = words.Contains("out of memory", StringComparison.OrdinalIgnoreCase);
            if (!time && !memory) return null;
            return "The server stopped before it had everything, because the search " + (time ? "took too long" : "needed too much memory") + ".  The file wasn't kept.  Try a smaller Boundary or search for fewer things" +
                (time ? ", or allow more time: in the right-click menu, or with [timeout:180] at the start of your own query." : ".");
        }

        /// <summary>Why a server refused, with what to do about it.</summary>
        /// <param name="wait">How long the server asks to wait, if it said so.</param>
        public static string Refused(int status, string body, TimeSpan? wait)
        {
            string words = WebErrors.ServiceWords(body), said = words == null ? "" : "  The server said: " + WebErrors.HideKeys(words);
            string later = wait == null ? "Wait a while" : "Wait " + Words(wait.Value);
            if (words != null && Stopped(words) is string stopped) return stopped;
            switch (status)
            {
                case 400: return "The server couldn't use this request (error 400)." + (words == null ? "  Check the search term or the query." : said);
                case 403:
                case 406: return $"The server refuses requests from Heron (error {status}).  Pick another service in the right-click menu." + said;
                case 414:
                case 413: return $"The query is too long for this server (error {status}).";
                case 429: return "The server got too many requests from your network (error 429).  " + later + ", then try again.";
                case 509: return "You have downloaded too much from this server (error 509).  " + later + ", then try again.";
                case 502:
                case 503:
                case 504: return $"The server is too busy right now (error {status}).  {later} and try again, or pick another service in the right-click menu.";
                default: return null;
            }
        }

        private static string Words(TimeSpan time) => time.TotalSeconds < 100 ? Math.Max(2, (int)Math.Ceiling(time.TotalSeconds)) + " seconds" : (int)Math.Ceiling(time.TotalMinutes) + " minutes";

        /// <summary>
        /// Reads from an Overpass status page how long to wait before the next request, or null if it doesn't say.  It has lines such as
        /// "Slot available after: 2026-12-31T18:00:00Z, in 12 seconds."
        /// </summary>
        public static TimeSpan? WaitFromStatus(string page)
        {
            if (Regex.IsMatch(page, @"[1-9]\d* slots? available now")) return TimeSpan.FromSeconds(2);
            var waits = Regex.Matches(page, @"Slot available after:.*?in (-?\d{1,8}) seconds").Select(m => int.Parse(m.Groups[1].Value)).ToList();
            return waits.Count == 0 ? (TimeSpan?)null : TimeSpan.FromSeconds(Math.Max(2, waits.Min() + 1));
        }

        private static string Start(string file)
        {
            using (var reader = new StreamReader(file))
            {
                var buffer = new char[4000];
                return new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length)).TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
            }
        }
    }
}
