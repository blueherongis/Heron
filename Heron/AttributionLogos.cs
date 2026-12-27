// The logos map services ask to be shown with their data, built into Heron.dll as embedded resources (see Heron.csproj).
//   Google Maps: the official "Google Maps" logo with a light outline, for use over maps and images, from
//     https://developers.google.com/maps/documentation/tile/policies#logo  (don't change it or its proportions).
//   Cesium ion: the credit logo Cesium ion's own asset endpoints link to (assets.ion.cesium.com/ion-credit.png).
//   Microsoft Bing: the brand logo Bing's imagery metadata names (brandLogoUri,
//     dev.virtualearth.net/Branding/logo_powered_by.png), used with Bing Maps imagery from Cesium ion.
//   Mapbox: the official logo for digital use, in black and in white, from the "Download logo" link on
//     https://www.mapbox.com/brand-guidelines  (don't change it, its colors or its proportions).
// All have transparent backgrounds.

using System.Drawing;
using System.Reflection;

namespace Heron
{
    public static class AttributionLogos
    {
        /// <summary>Google Maps logo, 210 x 44 pixels (twice the size it is shown on screen).</summary>
        public static Bitmap GoogleMaps() => Load("Heron.Logos.GoogleMaps_2x.png");

        /// <summary>Google Maps logo at screen size, 105 x 22 pixels.</summary>
        public static Bitmap GoogleMapsSmall() => Load("Heron.Logos.GoogleMaps_1x.png");

        /// <summary>Cesium ion logo, 138 x 28 pixels.</summary>
        public static Bitmap CesiumIon() => Load("Heron.Logos.CesiumIon.png");

        /// <summary>Microsoft Bing logo, 64 x 21 pixels.</summary>
        public static Bitmap MicrosoftBing() => Load("Heron.Logos.MicrosoftBing.png");

        /// <summary>Mapbox logo, 800 x 180 pixels, in black for light backgrounds or in white for dark ones.</summary>
        public static Bitmap Mapbox(bool white) => Load(white ? "Heron.Logos.MapboxWhite.png" : "Heron.Logos.MapboxBlack.png");

        /// <summary>A new copy of an embedded image (the caller may dispose it), or null if it is missing.</summary>
        private static Bitmap Load(string name)
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                if (s == null) return null;
                using (var img = Image.FromStream(s)) return new Bitmap(img);
            }
        }
    }
}
