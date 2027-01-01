// Decides whether a line that ends where it starts is an area to fill, such as a park, or only a line that goes around, such as a
// garden wall or a roundabout.  OpenStreetMap stores both the same way, so only the tags can tell.
//
// The rules follow https://wiki.openstreetmap.org/wiki/Key:area and the list at https://github.com/tyrasd/osm-polygon-features
// (public domain).  Two things are different from that list, on purpose:
// - Walls, fences and hedges stay lines, as the wiki says.  The list fills some of them.
// - A running track stays a line.  The wiki calls it unclear, and most are drawn along the lane.

using System.Collections.Generic;

namespace Heron.Osm
{
    internal static class OsmAreaRules
    {
        // Tags that always mean an area, whatever their value
        private static readonly HashSet<string> Always = new HashSet<string> {
            "building", "building:part", "landuse", "amenity", "leisure", "boundary", "place", "shop", "tourism", "historic", "public_transport", "office",
            "military", "ruins", "area:highway", "craft", "golf", "indoor", "natural", "man_made", "aeroway" };

        // The values of those tags that are lines after all
        private static readonly Dictionary<string, HashSet<string>> ButNot = new Dictionary<string, HashSet<string>> {
            ["natural"] = new HashSet<string> { "coastline", "cliff", "ridge", "arete", "tree_row", "valley", "earth_bank" },
            ["man_made"] = new HashSet<string> { "cutline", "embankment", "pipeline", "dyke" },
            ["aeroway"] = new HashSet<string> { "taxiway" },
            ["leisure"] = new HashSet<string> { "track", "slipway" },
            ["historic"] = new HashSet<string> { "citywalls", "city_wall", "wall", "aqueduct", "railway", "road" },
            ["indoor"] = new HashSet<string> { "wall" },
            ["golf"] = new HashSet<string> { "cartpath", "path", "hole" } };

        // Tags that mean a line, except for these values
        private static readonly Dictionary<string, HashSet<string>> Only = new Dictionary<string, HashSet<string>> {
            ["highway"] = new HashSet<string> { "services", "rest_area", "escape", "elevator" },
            ["waterway"] = new HashSet<string> { "riverbank", "dock", "boatyard", "dam" },
            ["railway"] = new HashSet<string> { "station", "turntable", "roundhouse", "platform" },
            ["power"] = new HashSet<string> { "plant", "substation", "generator", "transformer" } };

        // A closed line that is a wall, road or railway can also be the edge of something, such as a fence around a meadow.  Only these
        // tags are strong enough to say so.  With others, such as historic, it is the wall or road itself that is meant.
        private static readonly HashSet<string> Strong = new HashSet<string> { "building", "building:part", "landuse", "natural", "leisure", "amenity", "area:highway" };

        /// <summary>True if a closed way with these tags is an area to fill.</summary>
        public static bool IsArea(OsmFeature way)
        {
            // The mapper's own answer always wins, except that a building stays a building
            string area = way.Tag("area");
            if (area == "yes") return true;
            if (way.Is("building") || way.Is("building:part")) return true;
            if (area == "no") return false;

            bool isLine = way.Is("barrier") || way.Is("aerialway"), isArea = false;
            foreach (var tag in way.Tags)
            {
                if (tag.Value == "no") continue;
                if (!Only.TryGetValue(tag.Key, out var values)) continue;
                if (values.Contains(tag.Value)) isArea = true; else isLine = true;
            }
            // An island is an area, also when its shore is tagged as coastline
            if (way.Tag("place") == "island" || way.Tag("place") == "islet") return true;

            foreach (var tag in way.Tags)
            {
                if (tag.Value == "no" || !Always.Contains(tag.Key)) continue;
                if (ButNot.TryGetValue(tag.Key, out var lines) && lines.Contains(tag.Value)) { isLine = true; continue; }
                if (Strong.Contains(tag.Key)) return true;
                isArea = true;
            }
            return isArea && !isLine;
        }

        // Things that stand up like a building, although OpenStreetMap doesn't call them one
        private static readonly HashSet<string> Structures = new HashSet<string> { "tower", "communications_tower", "water_tower", "chimney", "silo", "storage_tank",
            "gasometer", "lighthouse", "windmill", "obelisk", "mast", "beacon" };

        /// <summary>
        /// True if a feature is built as a solid although it isn't tagged as a building, such as a chimney or the pier of a bridge.  It needs a height that
        /// can be read, and one of these tags:
        /// - man_made with one of the values above
        /// - bridge:support, for the piers and pylons of a bridge
        /// - tower:type, for towers that have no other tag that says so, such as four of Sagrada Familia's
        /// - historic=tower or historic=monument
        /// So the deck of a bridge, a pier in the sea and a wall stay flat or a line, also if they have a height.  building=no is never built.
        /// </summary>
        public static bool IsStructure(OsmFeature f)
        {
            if (f.Tag("building") != null || f.Is("building:part")) return false;
            if (!OsmText.Length(f.Tag("height"), out double height) || height <= 0) return false;
            string historic = f.Tag("historic");
            return Structures.Contains(f.Tag("man_made") ?? "") || f.Is("bridge:support") || f.Is("tower:type") || historic == "tower" || historic == "monument";
        }

        /// <summary>
        /// True if a group describes an area.  Only these two types do.  Others, such as bus routes, sites and the groups that tie a building
        /// to its parts, can also hold lines that go around, but there is nothing between those lines to fill.
        /// </summary>
        public static bool IsRegion(OsmFeature group)
        {
            string type = group.Tag("type");
            return type == "multipolygon" || type == "boundary";
        }
    }
}
