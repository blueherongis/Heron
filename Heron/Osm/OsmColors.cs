// The colors of Import OSM: what the preview shows and what the color outputs give.
//
// Where the color of a feature comes from, in this order:
// 1. Its own tags, building:colour for the walls and roof:colour for the roof.  A part without them uses those of its building, and a roof without
//    a color gets the one of the walls.
// 2. The colors of the standard map on openstreetmap.org, by the feature's other tags (Table, below).
// 3. One gray for everything that map has no color for.
//
// The map colors are from OpenStreetMap Carto, https://github.com/gravitystorm/openstreetmap-carto, the files in its style folder as of commit
// 104dc51f8a98517010e3954109675559904db179 (2026-12-07).  They are in the public domain (CC0 1.0), so no license has to come along.  Only
// colors were taken: the map also has patterns, symbols and see-through areas, and it leaves some features out.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Rhino.Geometry;

namespace Heron.Osm
{
    /// <summary>The colors of a feature.  Only solids have a roof, everything else uses the color of the walls.</summary>
    internal struct OsmColor
    {
        public Color Walls, Roof;
    }

    internal static class OsmColors
    {
        /// <summary>For everything without a color of its own.</summary>
        public static readonly Color Neutral = Hex("#999999");

        /// <summary>The background of the map, for areas that it doesn't fill, such as a city.</summary>
        public static readonly Color Land = Hex("#f2efe9");

        private const string Building = "#d9d0c9", MajorBuilding = "#c4b6ab";

        /// <summary>
        /// The colors of the map: a key, its values (* for any), the color of areas, and the color of lines and points if that is another one.  White streets
        /// can't be seen without the gray edges they have on the map, so those lines get the color of the edge.  - is for no color.
        ///
        /// The first row that fits counts.  The keys are in the order of OsmPrimaryFeatures, and rows with * come after the others of their key.
        /// </summary>
        private static readonly (string Key, string Values, string Area, string Thin)[] Rows = {
            ("highway", "motorway motorway_link", "#e892a2", null),
            ("highway", "trunk trunk_link", "#f9b29c", null),
            ("highway", "primary primary_link", "#fcd6a4", null),
            ("highway", "secondary secondary_link", "#f7fabf", "#e7ed9d"),
            ("highway", "tertiary tertiary_link", "#ffffff", "#8f8f8f"),
            ("highway", "living_street", "#ededed", "#bbbbbb"),
            ("highway", "pedestrian", "#dddde8", "#999999"),
            ("highway", "footway path steps", "#dddde8", "#fa8072"),
            ("highway", "cycleway", "#dddde8", "#0000ff"),
            ("highway", "bridleway", "#008000", null),
            ("highway", "track", "#996600", null),
            ("highway", "raceway", "#ffc0cb", null),
            ("highway", "bus_guideway", "#6699ff", null),
            ("highway", "construction proposed", "#aaaaaa", null),
            ("highway", "platform", "#bbbbbb", null),
            ("highway", "services rest_area", "#efc8c8", null),
            ("highway", "bus_stop", "#0092da", null),
            ("highway", "street_lamp traffic_signals crossing stop give_way turning_circle turning_loop mini_roundabout motorway_junction elevator", "#666666", null),
            ("highway", "*", "#ffffff", "#bbbbbb"),
            ("area:highway", "footway path pedestrian steps cycleway", "#dddde8", null),
            ("area:highway", "*", "#ffffff", "#bbbbbb"),
            ("railway", "station", "#ebdbe8", "#7981b0"),
            ("railway", "platform", "#bbbbbb", null),
            ("railway", "rail", "#707070", null),
            ("railway", "light_rail funicular narrow_gauge", "#666666", null),
            ("railway", "tram", "#6e6e6e", null),
            ("railway", "monorail", "#777777", null),
            ("railway", "disused abandoned razed", "#aaaaaa", null),
            ("railway", "construction", "#808080", null),
            ("railway", "tram_stop halt subway_entrance", "#7981b0", null),
            ("railway", "*", "#999999", null),
            ("aeroway", "runway taxiway helipad", "#bbbbcc", null),
            ("aeroway", "apron", "#dadae0", null),
            ("aeroway", "aerodrome", "#e9e7e2", "#8461c4"),
            ("aeroway", "*", "#bbbbcc", "#8461c4"),
            ("aerialway", "*", "#808080", null),
            ("waterway", "dam", "#adadad", null),
            ("waterway", "weir lock_gate", "#aaaaaa", null),
            ("waterway", "*", "#aad3df", null),
            ("water", "*", "#aad3df", null),
            ("barrier", "hedge", "#add19e", null),
            ("barrier", "city_wall", "#909090", null),
            ("barrier", "*", "#444444", null),
            ("power", "plant generator substation", "#e2cbde", "#888888"),
            ("power", "*", "#888888", null),
            ("man_made", "bridge", "#b8b8b8", null),
            ("man_made", "pier", "#f2efe9", "#bbbbbb"),
            ("man_made", "breakwater groyne", "#aaaaaa", null),
            ("man_made", "works wastewater_plant water_works", "#ebdbe8", "#666666"),
            ("man_made", "*", "-", "#666666"),
            ("public_transport", "platform", "#bbbbbb", null),
            ("public_transport", "*", "-", "#0092da"),
            ("amenity", "parking bicycle_parking motorcycle_parking taxi parking_space", "#eeeeee", "#0092da"),
            ("amenity", "hospital clinic", "#ffffe5", "#bf0000"),
            ("amenity", "pharmacy doctors dentist veterinary", "-", "#bf0000"),
            ("amenity", "university college school kindergarten community_centre social_facility arts_centre", "#ffffe5", "#734a08"),
            ("amenity", "fire_station police", "#f3e3dd", "#734a08"),
            ("amenity", "grave_yard", "#aacbaf", null),
            ("amenity", "place_of_worship", "#d0d0d0", "#000000"),
            ("amenity", "marketplace", "#ffd6d1", "#ac39ac"),
            ("amenity", "ferry_terminal bus_station", "#e9e7e2", "#0092da"),
            ("amenity", "fountain", "#aad3df", null),
            ("amenity", "restaurant cafe bar fast_food pub food_court ice_cream biergarten", "-", "#c77400"),
            ("amenity", "*", "-", "#734a08"),
            ("healthcare", "*", "-", "#bf0000"),
            ("shop", "mall", "#ffd6d1", "#ac39ac"),
            ("shop", "*", "-", "#ac39ac"),
            ("office", "*", "-", "#4863a0"),
            ("tourism", "camp_site caravan_site picnic_site", "#def6c0", "#734a08"),
            ("tourism", "hotel hostel motel guest_house apartment chalet", "-", "#0092da"),
            ("tourism", "*", "-", "#734a08"),
            // Golf courses are drawn in detail, with several of these keys on the same area
            ("golf", "green", "#88e0be", null),
            ("golf", "bunker", "#f5e9c6", null),
            ("golf", "tee fairway rough driving_range", "#cdebb0", null),
            ("leisure", "park", "#c8facc", "#0c8416"),
            ("leisure", "garden", "#cdebb0", "#0c8416"),
            ("leisure", "swimming_pool", "#aad3df", null),
            ("leisure", "pitch track", "#88e0be", null),
            ("leisure", "golf_course miniature_golf", "#def6c0", "#0c8416"),
            ("leisure", "ice_rink", "#ddecec", null),
            ("leisure", "playground dog_park fitness_station sports_centre water_park stadium", "#dffce2", "#0c8416"),
            ("leisure", "*", "-", "#0c8416"),
            ("historic", "citywalls city_wall", "#909090", null),
            ("historic", "*", "-", "#734a08"),
            ("wetland", "swamp", "#add19e", null),
            ("wetland", "mangrove", "#c8d7ab", null),
            ("wetland", "bog string_bog", "#d6d99f", null),
            ("wetland", "tidalflat", "#e6dcd1", null),
            ("natural", "water bay strait coastline spring", "#aad3df", null),
            ("natural", "wood tree tree_row", "#add19e", null),
            ("natural", "scrub shrubbery", "#c8d7ab", null),
            ("natural", "grassland wetland", "#cdebb0", null),
            ("natural", "heath", "#d6d99f", null),
            ("natural", "sand", "#f5e9c6", null),
            ("natural", "beach shoal", "#fff1ba", null),
            ("natural", "bare_rock scree shingle", "#eee5dc", null),
            ("natural", "mud", "#e6dcd1", null),
            ("natural", "glacier", "#ddecec", null),
            ("natural", "peak saddle volcano", "#d08f55", null),
            ("landuse", "grass meadow village_green flowerbed", "#cdebb0", null),
            ("landuse", "forest", "#add19e", null),
            ("landuse", "orchard vineyard plant_nursery", "#aedfa3", null),
            ("landuse", "allotments", "#c9e1bf", null),
            ("landuse", "recreation_ground", "#dffce2", null),
            ("landuse", "farmland greenhouse_horticulture", "#eef0d5", null),
            ("landuse", "farmyard", "#f5dcba", null),
            ("landuse", "cemetery", "#aacbaf", null),
            ("landuse", "residential", "#e0dfdf", null),
            ("landuse", "retail", "#ffd6d1", null),
            ("landuse", "commercial", "#f2dad9", null),
            ("landuse", "industrial railway", "#ebdbe8", null),
            ("landuse", "garages", "#dfddce", null),
            ("landuse", "construction brownfield", "#c7c7b4", null),
            ("landuse", "landfill", "#b6b592", null),
            ("landuse", "quarry", "#c5c3c3", null),
            ("landuse", "religious", "#d0d0d0", null),
            ("landuse", "salt_pond reservoir basin", "#aad3df", null),
            ("boundary", "protected_area national_park", "#f2efe9", "#008000"),
            ("boundary", "*", "#f2efe9", "#8d618b"),
            ("place", "*", "#f2efe9", "#999999"),
            ("route", "ferry", "-", "#6666ff") };

        // The rows by key and value.  "Order" has every key once
        private static readonly Dictionary<(string, string), (Color? Area, Color? Thin)> Table = Rows
            .SelectMany(r => r.Values.Split(' ').Select(v => (At: (r.Key, v), Colors: (Read(r.Area), Read(r.Thin ?? r.Area))))).ToDictionary(r => r.At, r => r.Colors);
        private static readonly string[] Order = Rows.Select(r => r.Key).Distinct().ToArray();
        private static Color? Read(string hex) => hex == "-" ? (Color?)null : Hex(hex);

        /// <summary>The color of a feature on the map.</summary>
        /// <param name="isArea">False for lines and points.  Some have another color, because a pale one can't be seen on something thin.</param>
        public static Color OnMap(OsmFeature f, bool isArea)
        {
            if (f.Is("building") || f.Is("building:part"))
                return Hex(f.Tag("amenity") == "place_of_worship" || f.Tag("aeroway") == "terminal" || f.Tag("aerialway") == "station" || f.Tag("building") == "train_station" ||
                    f.Tag("public_transport") == "station" ? MajorBuilding : Building);
            // The tags of a route describe the route, and not the roads it is made of
            string type = f.Tag("type");
            bool isRoute = type == "route" || type == "route_master" || type == "superroute";
            foreach (string key in Order)
            {
                if (isRoute && key != "route" || !f.Is(key)) continue;
                if (!Table.TryGetValue((key, f.Tag(key)), out var found) && !Table.TryGetValue((key, "*"), out found)) continue;
                var color = isArea ? found.Area : found.Thin;
                if (color != null) return color.Value;
            }
            return Neutral;
        }

        /// <summary>The colors of a building, a part or something else that stands up.</summary>
        /// <param name="building">The building that a part belongs to, or null.</param>
        public static OsmColor Of(OsmFeature f, OsmFeature building, OsmNotes notes)
        {
            var walls = Walls(f, building, notes);
            Color? roof = Own(f, "roof", notes) ?? (building == null ? null : Own(building, "roof", notes));
            return new OsmColor { Walls = walls, Roof = roof ?? walls };
        }

        /// <summary>The color of only the walls, which is also the one for a flat outline.</summary>
        public static Color Walls(OsmFeature f, OsmFeature building, OsmNotes notes) =>
            Own(f, "building", notes) ?? (building == null ? null : Own(building, "building", notes)) ?? OnMap(building ?? f, true);

        /// <summary>The color a feature's own tag gives.  Null if there is none, or if it can't be read, which is noted.</summary>
        private static Color? Own(OsmFeature f, string what, OsmNotes notes)
        {
            foreach (string key in new[] { what + ":colour", what + ":color" })
            {
                string text = f.Tag(key);
                if (text == null) continue;
                if (Parse(text, out var color)) return color;
                notes.Add("with a tag that can't be read, which was left out", f, key + "=" + text);
            }
            return null;
        }

        // The color names that websites use (CSS), with gray for both spellings.  .NET has them too, but in Rhino for Mac some of those are different or missing
        private static readonly Dictionary<string, Color> Names = MakeNames(
            "aliceblue f0f8ff antiquewhite faebd7 aqua 00ffff aquamarine 7fffd4 azure f0ffff beige f5f5dc bisque ffe4c4 black 000000 blanchedalmond ffebcd " +
            "blue 0000ff blueviolet 8a2be2 brown a52a2a burlywood deb887 cadetblue 5f9ea0 chartreuse 7fff00 chocolate d2691e coral ff7f50 cornflowerblue 6495ed " +
            "cornsilk fff8dc crimson dc143c cyan 00ffff darkblue 00008b darkcyan 008b8b darkgoldenrod b8860b darkgray a9a9a9 darkgreen 006400 darkkhaki bdb76b " +
            "darkmagenta 8b008b darkolivegreen 556b2f darkorange ff8c00 darkorchid 9932cc darkred 8b0000 darksalmon e9967a darkseagreen 8fbc8f " +
            "darkslateblue 483d8b darkslategray 2f4f4f darkturquoise 00ced1 darkviolet 9400d3 deeppink ff1493 deepskyblue 00bfff dimgray 696969 dodgerblue 1e90ff " +
            "firebrick b22222 floralwhite fffaf0 forestgreen 228b22 fuchsia ff00ff gainsboro dcdcdc ghostwhite f8f8ff gold ffd700 goldenrod daa520 gray 808080 " +
            "green 008000 greenyellow adff2f honeydew f0fff0 hotpink ff69b4 indianred cd5c5c indigo 4b0082 ivory fffff0 khaki f0e68c lavender e6e6fa " +
            "lavenderblush fff0f5 lawngreen 7cfc00 lemonchiffon fffacd lightblue add8e6 lightcoral f08080 lightcyan e0ffff lightgoldenrodyellow fafad2 " +
            "lightgray d3d3d3 lightgreen 90ee90 lightpink ffb6c1 lightsalmon ffa07a lightseagreen 20b2aa lightskyblue 87cefa lightslategray 778899 " +
            "lightsteelblue b0c4de lightyellow ffffe0 lime 00ff00 limegreen 32cd32 linen faf0e6 magenta ff00ff maroon 800000 mediumaquamarine 66cdaa " +
            "mediumblue 0000cd mediumorchid ba55d3 mediumpurple 9370db mediumseagreen 3cb371 mediumslateblue 7b68ee mediumspringgreen 00fa9a " +
            "mediumturquoise 48d1cc mediumvioletred c71585 midnightblue 191970 mintcream f5fffa mistyrose ffe4e1 moccasin ffe4b5 navajowhite ffdead navy 000080 " +
            "oldlace fdf5e6 olive 808000 olivedrab 6b8e23 orange ffa500 orangered ff4500 orchid da70d6 palegoldenrod eee8aa palegreen 98fb98 paleturquoise afeeee " +
            "palevioletred db7093 papayawhip ffefd5 peachpuff ffdab9 peru cd853f pink ffc0cb plum dda0dd powderblue b0e0e6 purple 800080 rebeccapurple 663399 " +
            "red ff0000 rosybrown bc8f8f royalblue 4169e1 saddlebrown 8b4513 salmon fa8072 sandybrown f4a460 seagreen 2e8b57 seashell fff5ee sienna a0522d " +
            "silver c0c0c0 skyblue 87ceeb slateblue 6a5acd slategray 708090 snow fffafa springgreen 00ff7f steelblue 4682b4 tan d2b48c teal 008080 thistle d8bfd8 " +
            "tomato ff6347 turquoise 40e0d0 violet ee82ee wheat f5deb3 white ffffff whitesmoke f5f5f5 yellow ffff00 yellowgreen 9acd32");

        private static Dictionary<string, Color> MakeNames(string text)
        {
            var words = text.Split(' ');
            return Enumerable.Range(0, words.Length / 2).ToDictionary(i => words[2 * i], i => Hex("#" + words[2 * i + 1]));
        }

        private static readonly Regex HexText = new Regex("^#([0-9a-f]{3}|[0-9a-f]{6})$", RegexOptions.CultureInvariant);

        /// <summary>
        /// Reads a color: #f80, #ff8800 or an English name such as light gray.  Capitals, spaces, dashes and underscores make no difference.  Of several colors with
        /// a semicolon between them, the first one counts.
        /// </summary>
        public static bool Parse(string text, out Color color)
        {
            color = Neutral;
            text = Regex.Replace(text.Split(';')[0].ToLowerInvariant(), @"[\s_-]", "");
            if (HexText.IsMatch(text)) { color = Hex(text); return true; }
            return Names.TryGetValue(text.Replace("grey", "gray"), out color);
        }

        private static Color Hex(string text)
        {
            text = text.Substring(1);
            if (text.Length == 3) text = string.Concat(text.Select(c => new string(c, 2)));
            int n = int.Parse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return Color.FromArgb(n >> 16, n >> 8 & 255, n & 255);
        }

        // ---------- Walls and roof of a mesh ----------

        /// <summary>
        /// Finds the faces of a solid that are its roof: all that aren't straight up, except for the bottom.
        /// </summary>
        public static List<int> RoofFaces(Mesh mesh)
        {
            var roof = new List<int>();
            var points = Enumerable.Range(0, mesh.Vertices.Count).Select(i => mesh.Vertices.Point3dAt(i)).ToArray();
            if (points.Length == 0) return roof;
            double low = points.Min(p => p.Z), high = points.Max(p => p.Z), bottom = low + (high - low) * 1e-6;
            for (int i = 0; i < mesh.Faces.Count; i++)
            {
                var f = mesh.Faces[i];
                Point3d a = points[f.A], b = points[f.B], c = points[f.C], d = points[f.D];
                if (a.Z <= bottom && b.Z <= bottom && c.Z <= bottom && d.Z <= bottom) continue;
                var normal = Vector3d.CrossProduct(c - a, f.IsQuad ? d - b : c - b);
                if (Math.Abs(normal.Z) > 0.001 * normal.Length) roof.Add(i);
            }
            return roof;
        }

        /// <summary>
        /// Stores the colors in a mesh made by Heron, so that they stay with it when it is moved, for example by Multi Move to Topo, and when it is baked.
        /// Its walls and roof don't share corners, so nothing about the shape changes.
        /// Grasshopper's own Custom Preview doesn't draw meshes with vertex colors in the Rendered and Arctic display modes.  The colors stay here anyway,
        /// because keeping them through other components matters more, and Custom Preview Materials from the Human plug-in shows them.
        /// </summary>
        public static void Paint(Mesh mesh, OsmColor color)
        {
            if (color.Roof == color.Walls) { mesh.VertexColors.CreateMonotoneMesh(color.Walls); return; }
            var corners = Enumerable.Repeat(color.Walls, mesh.Vertices.Count).ToArray();
            foreach (int i in RoofFaces(mesh))
            {
                var f = mesh.Faces[i];
                corners[f.A] = corners[f.B] = corners[f.C] = corners[f.D] = color.Roof;
            }
            mesh.VertexColors.SetColors(corners);
        }
    }
}
