using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Heron.Osm
{
    /// <summary>The south, west, north and east side of a search area, in degrees.</summary>
    internal readonly struct GeoBox
    {
        public readonly double South, West, North, East;
        public GeoBox(double south, double west, double north, double east) { South = south; West = west; North = north; East = east; }

        /// <summary>Always with a decimal point, also on a computer that writes 1,5 for one and a half.  Seven decimals are about 1 cm.</summary>
        public static string Degrees(double value) => value.ToString("0.0######", CultureInfo.InvariantCulture);

        /// <summary>The order Overpass wants: south, west, north, east.</summary>
        public string ForQuery => string.Join(",", new[] { South, West, North, East }.Select(Degrees));
        public string Center => Degrees((South + North) / 2) + "," + Degrees((West + East) / 2);
    }

    /// <summary>
    /// Gets a query in the Overpass query language ready to send.  It fills in the boundary, understands the {{...}} shortcuts of the
    /// overpass turbo website, asks for the kind of answer that Import OSM can read, and looks for searches that would cover the whole world.
    /// Nothing is sent from here.
    /// </summary>
    internal sealed class OverpassQuery
    {
        /// <summary>The query to send, or null if there is a problem with it.</summary>
        public string Text { get; private set; }
        /// <summary>Why the query can't be sent, or null.</summary>
        public string Problem { get; private set; }
        /// <summary>What was changed in the query.</summary>
        public readonly List<string> Remarks = new List<string>();
        public readonly List<string> Warnings = new List<string>();

        private bool _usesBoundary;

        /// <param name="box">The boundary, or null if there is none.</param>
        public static OverpassQuery Prepare(string text, GeoBox? box)
        {
            var query = new OverpassQuery();
            query.Problem = query.Fill(ref text, box) ?? (text.TrimStart().StartsWith("<") ? query.CheckXml(ref text, box) : query.Check(ref text, box));
            if (query.Problem == null) query.Text = text;
            return query;
        }

        // ---- Shortcuts ----

        /// <summary>Replaces the shortcuts.  Returns what is wrong, or null.</summary>
        private string Fill(ref string text, GeoBox? box)
        {
            // Heron used to put the query into the web address as it was, so people had to write + as %2B themselves.  Keep those working.
            if (Regex.IsMatch(text, "%[0-9A-Fa-f]{2}"))
            {
                text = Uri.UnescapeDataString(text);
                Remarks.Add("The query had web address codes such as %2B in it.  They were turned back into normal characters, and aren't needed any more.");
            }

            bool xml = text.TrimStart().StartsWith("<");
            var found = Shortcuts(text, xml);
            if (found == null) return "The query has {{ without }}.";

            // People can define their own: {{key=building}} at the top, then {{key}} further on
            var own = new Dictionary<string, string>();
            foreach (var (_, _, inside) in found)
            {
                var definition = Regex.Match(inside, @"^\s*([A-Za-z_]\w*)\s*=(.*)$", RegexOptions.Singleline);
                if (definition.Success) own[definition.Groups[1].Value] = definition.Groups[2].Value.Trim();
            }

            // From the last to the first, so the places of the ones before stay right
            foreach (var (start, length, inside) in Enumerable.Reverse(found))
            {
                string name = Regex.Match(inside, @"^\s*(\w*)").Groups[1].Value, rest = inside.TrimStart().Substring(name.Length).TrimStart(':').Trim(), value;
                if (Regex.IsMatch(inside, @"^\s*[A-Za-z_]\w*\s*=")) value = "";
                else if (own.TryGetValue(name, out value)) { }
                else if (name == "bbox" || name == "center")
                {
                    if (box == null) return "The query uses {{" + name + "}}, so connect a Boundary.";
                    _usesBoundary = true;
                    value = name == "center" ? (xml ? $"lat=\"{box.Value.Center.Replace(",", "\" lon=\"")}\"" : box.Value.Center)
                        : xml ? $"s=\"{GeoBox.Degrees(box.Value.South)}\" w=\"{GeoBox.Degrees(box.Value.West)}\" n=\"{GeoBox.Degrees(box.Value.North)}\" e=\"{GeoBox.Degrees(box.Value.East)}\""
                        : box.Value.ForQuery;
                }
                else if (name == "date")
                {
                    value = Date(rest);
                    if (value == null) return "Heron can't read {{" + inside.Trim() + "}} in the query.  Write it like {{date:1 day}} or {{date:3 months}}.";
                }
                else if (name == "style") value = ""; // only colors for the website's map
                else if (name == "data" && !rest.StartsWith("sql"))
                {
                    value = "";
                    Remarks.Add("{{data:...}} in the query was left out.  Pick the service in this component's right-click menu.");
                }
                else if (name.StartsWith("geocode"))
                    return "Heron can't look up the place in {{" + inside.Trim() + "}}.  Connect a Boundary and write ({{bbox}}) after each search instead.  For a whole town, " +
                        "write area[\"name\"=\"Vienna\"]->.a; in front and (area.a) after each search.";
                else return "Heron doesn't know the overpass turbo shortcut {{" + inside.Trim() + "}} in the query.  It knows {{bbox}}, {{center}}, {{date:...}} and your own, such as {{key=building}}.";
                text = text.Substring(0, start) + value + text.Substring(start + length);
            }

            // Heron's own older way, {bbox}, brings its parentheses along, unless they are there already or it is in the first line: [bbox:{bbox}]
            string code = Blank(text, false, xml);
            var places = Regex.Matches(code, @"(?<before>bbox\s*:\s*|\(\s*)?\{bbox\}");
            if (places.Count > 0 && box == null) return "The query uses {bbox}, so connect a Boundary.";
            foreach (Match place in places.Reverse())
            {
                _usesBoundary = true;
                int start = place.Index + place.Groups["before"].Length;
                string value = place.Groups["before"].Success ? box.Value.ForQuery : "(" + box.Value.ForQuery + ")";
                text = text.Substring(0, start) + value + text.Substring(start + "{bbox}".Length);
            }
            return null;
        }

        /// <summary>Finds each {{...}} that isn't in a comment.  A map style can have { and } inside.  Null if one doesn't end.</summary>
        private static List<(int Start, int Length, string Inside)> Shortcuts(string text, bool xml)
        {
            string code = Blank(text, false, xml);
            var found = new List<(int, int, string)>();
            for (int i = code.IndexOf("{{", StringComparison.Ordinal); i >= 0; i = code.IndexOf("{{", i, StringComparison.Ordinal))
            {
                int depth = 0, end = i + 2;
                for (; end < code.Length; end++)
                {
                    if (code[end] == '{') depth++;
                    else if (code[end] == '}' && depth > 0) depth--;
                    else if (code[end] == '}' && end + 1 < code.Length && code[end + 1] == '}') break;
                }
                if (end >= code.Length) return null;
                found.Add((i, end + 2 - i, text.Substring(i + 2, end - i - 2)));
                i = end + 2;
            }
            return found;
        }

        /// <summary>The time some days, months and so on ago, the way Overpass writes it.  Without anything given: now.</summary>
        private static string Date(string ago)
        {
            DateTime time = DateTime.UtcNow;
            if (ago != "")
            {
                var parts = Regex.Match(ago, @"^(\d{1,6})\s*(second|minute|hour|day|week|month|year)s?$", RegexOptions.IgnoreCase);
                if (!parts.Success) return null;
                int n = -int.Parse(parts.Groups[1].Value, CultureInfo.InvariantCulture);
                try
                {
                    switch (parts.Groups[2].Value.ToLowerInvariant())
                    {
                        case "second": time = time.AddSeconds(n); break;
                        case "minute": time = time.AddMinutes(n); break;
                        case "hour": time = time.AddHours(n); break;
                        case "day": time = time.AddDays(n); break;
                        case "week": time = time.AddDays(7.0 * n); break;
                        case "month": time = time.AddMonths(n); break;
                        default: time = time.AddYears(n); break;
                    }
                }
                catch (ArgumentOutOfRangeException) { return null; }
            }
            return time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }

        // ---- What the query asks for ----

        /// <summary>Checks and adjusts a query, after its shortcuts are filled in.  Returns what is wrong, or null.</summary>
        private string Check(ref string text, GeoBox? box)
        {
            // The kind of file.  Overpass turbo nearly always writes [out:json]
            var kind = Regex.Match(Blank(text), @"\[\s*out\s*:\s*(\w+)");
            if (kind.Success && kind.Groups[1].Value == "json")
            {
                text = text.Substring(0, kind.Groups[1].Index) + "xml" + text.Substring(kind.Groups[1].Index + 4);
                Remarks.Add("[out:json] in the query was changed to [out:xml], the kind of file that Import OSM reads.");
            }
            else if (kind.Success && kind.Groups[1].Value != "xml")
                return "The query asks for [out:" + kind.Groups[1].Value + "], which Import OSM can't read.  Use [out:xml].";

            const string Out = @"(?<=^|[;{}\s])(?<set>\.\w+\s+)?out\b(?<how>[^;:\]]*);";
            if (!Regex.IsMatch(Blank(text), Out)) return "The query has no \"out;\", so the server would send nothing.  End it with (._;>;); out;";

            // "out geom;" and "out center;" write the points inside the lines, where Import OSM doesn't look for them.  Get the points themselves instead.
            // The result goes in a set of its own, so the rest of the query isn't affected.
            // A query that gets the points in another way, or only looks for points, works already and stays as it is.
            string before = Blank(text);
            bool hasPoints = Regex.IsMatch(before, @"(?<!-)>(?=\s*(;|>|->))|\bnode\s*\(\s*(w|r)\b") || !Regex.IsMatch(before, @"(?<=^|[;({}\s])(way|rel|relation|nwr|nw|nr|wr)(?![\w:])");
            if (!hasPoints) foreach (Match print in Regex.Matches(Blank(text), Out).Reverse())
            {
                string how = Regex.Replace(print.Groups["how"].Value, @"\([^)]*\)", " ");
                var words = how.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (!words.Any(w => w == "geom" || w == "center" || w == "bb")) continue;
                if (words.Any(w => char.IsDigit(w[0]))) continue; // only the first so many: the points would count too
                string set = print.Groups["set"].Success ? print.Groups["set"].Value.Trim() : "._";
                string keep = string.Concat(words.Where(w => w == "meta" || w == "skel" || w == "qt").Select(w => " " + w));
                text = text.Substring(0, print.Index) + $"({set};{set} >;)->.heron;.heron out{keep};" + text.Substring(print.Index + print.Length);
                Remarks.Add($"\"out{Regex.Replace(print.Groups["how"].Value, @"\s+", " ")};\" in the query was changed so that lines and areas come with their points.  Import OSM needs those.");
            }

            return Area(text, box);
        }

        /// <summary>Looks for searches without any limit to where they look.  Returns why the query can't be sent, or null.</summary>
        private string Area(string text, GeoBox? box)
        {
            string code = Blank(text);
            bool everywhere = Regex.IsMatch(code, @"\[\s*bbox\s*:") || code.Contains("map_to_area"); // [bbox:...] in the first line limits every search
            int limited = 0;
            var open = new List<string>();
            foreach (Match search in Regex.Matches(code, @"(?<=^|[;({}\s])(node|way|rel|relation|nwr|nw|nr|wr)(?![\w:])(?<what>[^;{}]*);"))
            {
                // Limits are in parentheses: (around:...), (area.a), an id, four numbers, (w) for the points of a line.  Or it looks in a set: way.a
                // Those that start with if:, newer: or changed: only pick by a formula or a date, so they still look everywhere
                string what = Regex.Replace(search.Groups["what"].Value, @"->\s*\.\w+", "");
                bool limit = Regex.IsMatch(what, @"(?<!\w)\(\s*(?!if\s*:|newer\s*:|changed\s*:|\s)") || Regex.IsMatch(what, @"^\s*\.\w");
                // An exact Wikidata number or country code finds one thing, quickly
                string written = text.Substring(search.Index, search.Length);
                if (limit || everywhere || Regex.IsMatch(written, @"(wikidata|ISO3166[-\w]*)[""']?\s*=")) limited++;
                else open.Add(Regex.Replace(written, @"\s+", " ").Trim());
            }

            if (box != null && !_usesBoundary)
            {
                if (open.Count > 0 && limited == 0)
                    return "The query doesn't use the Boundary, so it would search the whole world.  It wasn't sent.  Write ({{bbox}}) after each search, for example way[\"building\"]({{bbox}});  " +
                        "To really search everywhere, disconnect the Boundary.";
                Remarks.Add("The query has its own limits and doesn't use the Boundary.");
            }
            if (open.Count > 0) Warnings.Add("This part of the query searches the whole world, which can take long or fail: " + open[0] + (open.Count > 1 ? $"  ({open.Count} parts in all)" : ""));
            return null;
        }

        /// <summary>The same checks for Overpass's older query language, which is written in XML.</summary>
        private string CheckXml(ref string text, GeoBox? box)
        {
            var kind = Regex.Match(text, @"<osm-script\b[^>]*\boutput\s*=\s*[""'](\w+)");
            if (kind.Success && kind.Groups[1].Value != "xml")
            {
                text = text.Substring(0, kind.Groups[1].Index) + "xml" + text.Substring(kind.Groups[1].Index + kind.Groups[1].Length);
                Remarks.Add("output=\"" + kind.Groups[1].Value + "\" in the query was changed to output=\"xml\", the kind of file that Import OSM reads.");
            }
            if (box != null && !_usesBoundary && !Regex.IsMatch(text, @"<(bbox-query|around|area-query|id-query|polygon-query)\b|\bbbox\s*="))
                return "The query doesn't use the Boundary, so it would search the whole world.  It wasn't sent.  Add <bbox-query {{bbox}}/> to each search.";
            return null;
        }

        /// <summary>
        /// The query with its comments replaced by spaces, and the texts in quotes too, so that a word in one of those isn't mistaken for a
        /// command.  Everything else stays at the same place.
        /// </summary>
        private static string Blank(string text, bool quotes = true, bool xml = false)
        {
            if (xml) return Regex.Replace(text, "<!--.*?-->", m => new string(' ', m.Length), RegexOptions.Singleline);
            var code = new StringBuilder(text); // (the // of a web address isn't a comment)
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '"' || c == '\'')
                {
                    int end = i + 1;
                    while (end < text.Length && text[end] != c) end += text[end] == '\\' ? 2 : 1;
                    if (quotes) for (int k = i + 1; k < Math.Min(end, text.Length); k++) code[k] = '_';
                    i = end;
                }
                else if (c == '/' && (i == 0 || text[i - 1] != ':') && i + 1 < text.Length && (text[i + 1] == '/' || text[i + 1] == '*'))
                {
                    bool line = text[i + 1] == '/';
                    int end = line ? text.IndexOfAny(new[] { '\n', '\r' }, i) : text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    end = end < 0 ? text.Length : line ? end : end + 2;
                    for (int k = i; k < end; k++) code[k] = ' ';
                    i = end - 1;
                }
            }
            return code.ToString();
        }
    }
}
