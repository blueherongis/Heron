// Sorts features by primary feature, which is OpenStreetMap's word for the types of features on https://wiki.openstreetmap.org/wiki/Map_features, with the number that each type
// has on that page (1 for 1.1 Aerialway, up to 28 for 1.28 Waterway), and 0 for everything else.  The number is part of a feature's branch,
// so all roads can be picked with one tree rule.
//
// This is also the only place where branches get their numbers:
//   {input path;file;primary feature;feature}         every feature
//   {input path;file;primary feature;feature;part}    the parts of a building
// The input path is the branch the file or boundary came in on.  With one file and one boundary, the first building is on {0;0;6;0}.

using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel.Data;

namespace Heron.Osm
{
    internal static class OsmPrimaryFeatures
    {
        public const int Other = 0, Building = 6, Route = 23;

        /// <summary>
        /// Every primary feature with its number, its name and the OpenStreetMap key it is for.  This is the only list: hover text, the right-click menu
        /// and the sorting all use it.
        ///
        /// The numbers never change, even if the wiki page does, because people's definitions depend on them.  New types get 29 and up.
        ///
        /// The rows are in the order in which they are tried.  A feature can have several of these keys, and then the first row that fits
        /// counts: a building with a shop is a building, and a road on a bridge is a highway.
        /// </summary>
        private static readonly (int Number, string Name, string Key)[] Table = {
            (6, "Building", "building"),
            (11, "Highway", "highway"),
            (22, "Railway", "railway"),
            (2, "Aeroway", "aeroway"),
            (1, "Aerialway", "aerialway"),
            (28, "Waterway", "waterway"),
            (27, "Water", "water"),
            (4, "Barrier", "barrier"),
            (20, "Power", "power"),
            (25, "Telecom", "telecom"),
            (15, "Man made", "man_made"),
            (21, "Public transport", "public_transport"),
            (3, "Amenity", "amenity"),
            (10, "Healthcare", "healthcare"),
            (8, "Emergency", "emergency"),
            (24, "Shop", "shop"),
            (18, "Office", "office"),
            (7, "Craft", "craft"),
            (26, "Tourism", "tourism"),
            (14, "Leisure", "leisure"),
            (12, "Historic", "historic"),
            (16, "Military", "military"),
            (17, "Natural", "natural"),
            (9, "Geological", "geological"),
            (13, "Landuse", "landuse"),
            (5, "Boundary", "boundary"),
            (19, "Place", "place"),
            (23, "Route", "route") };

        /// <summary>The numbers and names in the order of the numbers, with everything else at the end.</summary>
        public static readonly (int Number, string Name)[] All = Table.OrderBy(c => c.Number).Select(c => (c.Number, c.Name)).Append((Other, "Everything else")).ToArray();

        /// <summary>The numbers and names for hover text, in short lines.</summary>
        public static string List => string.Join("\n", Enumerable.Range(0, (All.Length + 4) / 5).Select(row => string.Join(", ", All.Skip(row * 5).Take(5).Select(c => c.Number + " = " + c.Name))));

        public static int Highest => All.Max(c => c.Number);

        // All the wording that people see for this input is here and nowhere else, except for hover text that explains the branches
        public const string InputName = "Primary Features", InputNickname = "primaryFeatures",
            PickText = "Pick primary features", AllText = "All primary features";

        public static string Hover => "Optional numbers of the primary features to import.  A primary feature is the main OpenStreetMap key of a feature, such as building or highway.  " +
            "Left empty, everything comes in.  Right-click to pick them by name.\n" +
            "The numbers are those on https://wiki.openstreetmap.org/wiki/Map_features:\n" + List;

        public static string NoSuch(int number) => "There is no primary feature " + number + ", so it is left out.  They are numbered 0 to " + Highest +
            ".  Right-click the input to see their names.";

        /// <summary>True if there is a primary feature with this number.</summary>
        public static bool Exists(int number) => All.Any(c => c.Number == number);

        /// <summary>The primary feature that a feature belongs to, from its own tags.  Whether it is a point, a line or an area makes no difference.</summary>
        public static int Of(OsmFeature f)
        {
            // A bus or hiking route is a list of roads that are in the file already, so it must not end up among the roads
            string type = f.Tag("type");
            if (type == "route" || type == "route_master" || type == "superroute") return Route;

            foreach (var row in Table) if (Fits(f, row.Key)) return row.Number;
            return Other;
        }

        /// <summary>True if a feature has the key of a primary feature, or one that means the same.  A key with the value "no" doesn't count.</summary>
        private static bool Fits(OsmFeature f, string key)
        {
            switch (key)
            {
                case "building": return f.Is(key) || f.Is("building:part");
                case "highway": return f.Is(key) || f.Is("area:highway");
                // A lake is natural=water, and water=lake only says what kind.  This way all lakes are together
                case "water": return f.Is(key) || f.Tag("natural") == "water";
                // emergency=yes says that ambulances may use a road.  It isn't a thing by itself
                case "emergency": return f.Is(key) && f.Tag(key) != "yes";
                default: return f.Is(key);
            }
        }
    }

    /// <summary>Gives out the branches for one file.</summary>
    internal sealed class OsmBranches
    {
        private readonly GH_Path _file;
        private readonly Dictionary<int, int> _used = OsmPrimaryFeatures.All.ToDictionary(c => c.Number, c => 0);   // how many features each primary feature has so far

        /// <param name="file">The input path with the number of the file added.</param>
        public OsmBranches(GH_Path file) { _file = file; }

        /// <summary>The branch for the next feature of a primary feature.  It stays the next one until Use is called.</summary>
        public GH_Path Next(int c) => _file.AppendElement(c).AppendElement(_used[c]);

        /// <summary>Marks the next branch of a primary feature as used.  A feature that turns out to be left out doesn't use up a number.</summary>
        public void Use(int c) => _used[c]++;

        /// <summary>The branch for a part of a building.</summary>
        public static GH_Path Part(GH_Path building, int number) => building.AppendElement(number);
    }
}
