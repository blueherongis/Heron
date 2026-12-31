// Reads the numbers in OpenStreetMap tags.  Tags are typed by people, so a height can be 12, 12.5m, 40 ft or 41'6", and sometimes
// something that isn't a height at all.
//
// OpenStreetMap always writes a point in decimal numbers.  A computer set to German or French reads 12.5 as 125 unless told
// otherwise, so numbers are always read with InvariantCulture: the same way on every computer.

using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Heron.Osm
{
    internal static class OsmText
    {
        // A number, an optional unit, and optional inches: 12 | 12.5m | 12.5 m | 40 ft | 40' | 41'6" | 41' 6.5"
        private static readonly Regex LengthText = new Regex(@"^(\d+(?:\.\d+)?|\.\d+)\s*(m|meters?|metres?|ft|feet|foot|')?\s*(?:(\d+(?:\.\d+)?)\s*(?:""|''|in|inch|inches))?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // The 16 directions of a compass, clockwise from north, 22.5 degrees apart
        private static readonly string[] Compass = { "N", "NNE", "NE", "ENE", "E", "ESE", "SE", "SSE", "S", "SSW", "SW", "WSW", "W", "WNW", "NW", "NNW" };

        /// <summary>Reads a plain number.  False if the text isn't one.</summary>
        public static bool Number(string text, out double number) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && !double.IsNaN(number) && !double.IsInfinity(number);

        /// <summary>Reads a length and gives it in meters.  Without a unit it is in meters already.  False if it can't be read.</summary>
        public static bool Length(string text, out double meters)
        {
            meters = 0;
            if (text == null) return false;
            // Curly quotes and the real signs for feet and inches count as ' and "
            var match = LengthText.Match(text.Trim().Replace('’', '\'').Replace('′', '\'').Replace('”', '"').Replace('″', '"'));
            if (!match.Success || !Number(match.Groups[1].Value, out double number)) return false;
            string unit = match.Groups[2].Value.ToLowerInvariant();
            bool feet = unit == "'" || unit.StartsWith("f");
            bool hasInches = match.Groups[3].Success;
            if (hasInches && !feet) return false;   // inches only make sense after feet
            double inches = 0;
            if (hasInches) Number(match.Groups[3].Value, out inches);
            meters = feet ? number * 0.3048 + inches * 0.0254 : number;
            return true;
        }

        /// <summary>Reads a direction in degrees clockwise from north, given as a number or as a compass direction such as NW.</summary>
        public static bool Direction(string text, out double degrees)
        {
            degrees = 0;
            if (text == null) return false;
            text = text.Trim().TrimEnd('°').Trim();
            if (Number(text, out degrees)) return true;
            int i = Array.IndexOf(Compass, text.ToUpperInvariant());
            degrees = i * 22.5;
            return i >= 0;
        }
    }
}
