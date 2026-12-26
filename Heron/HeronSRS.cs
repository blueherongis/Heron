using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Heron
{
    /// <summary>
    /// https://discourse.mcneel.com/t/defining-plugin-wide-variables-for-grasshopper-plugin/67582/2
    /// </summary>
    public sealed class HeronSRS
    {
        private static HeronSRS _instance;
        private HeronSRS() { } // private constructor, should only access through Instance. Any necessary initialization here, too.
        public static HeronSRS Instance
        {
            get
            {
                if (_instance == null)
                    _instance = new HeronSRS();

                return _instance;
            }
        }

        /// <summary>The horizontal coordinate system, such as "EPSG:26910".  Never holds the vertical part (see VerticalDatum).</summary>
        public string SRS { get; set; } = "WGS84"; // initialize to min value of int. Can use any valid value here. Or init in the private constructor.

        /// <summary>
        /// The EPSG code of the heights Heron gives back: 3855 (EGM2008, a worldwide sea level model, the default) or 5703 (NAVD88,
        /// the US heights).  Set with Set SRS by adding it after a "+", as in "EPSG:26910+5703".  See VerticalDatums.cs.
        /// </summary>
        public int VerticalDatum { get; set; } = VerticalDatums.Egm2008;

        /// <summary>The whole setting as text, such as "EPSG:26910+5703": changes whenever either part does, so it can tell runs apart.</summary>
        public string Text => VerticalDatum == VerticalDatums.Egm2008 ? SRS : SRS + "+" + VerticalDatum;

        /// <summary>
        /// Splits Set SRS text into its horizontal part and its vertical datum: "EPSG:26910+5703" gives "EPSG:26910" and 5703.
        /// Text with no vertical part gives EGM2008.  PROJ strings (which start with "+") are left whole.
        /// The vertical datum can also be a name, as in "EPSG:26910+NAVD88" (see VerticalDatums.FromName); an unknown name gives -1.
        /// </summary>
        public static void Split(string text, out string horizontal, out int vertical)
        {
            horizontal = (text ?? "").Trim();
            vertical = VerticalDatums.Egm2008;
            ///PROJ strings are left whole.  WKT ends with "]", so it only splits if a "+" and a datum follow the last "]".
            if (horizontal.StartsWith("+")) return;
            ///A "+" then a number at the end, with or without "EPSG:" before the number
            var m = System.Text.RegularExpressions.Regex.Match(horizontal, @"^(.*\S)\s*\+\s*(?:EPSG:)?(\d+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success)
            {
                horizontal = m.Groups[1].Value;
                vertical = int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
                return;
            }
            ///Or a "+" then a name, such as NAVD88, AHD or EGM2008
            m = System.Text.RegularExpressions.Regex.Match(horizontal, @"^(.*\S)\s*\+\s*([A-Za-z][A-Za-z0-9_\-\. ()]*)$");
            if (!m.Success) return;
            horizontal = m.Groups[1].Value;
            vertical = VerticalDatums.FromName(m.Groups[2].Value.Trim());
        }
    }
}