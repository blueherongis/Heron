// Finds out which building each building part belongs to.
//
// In OpenStreetMap a building with details has an outline (building=yes) and, inside it, parts (building:part=yes) that each have their own
// height.  Some buildings also have a group (type=building) that lists the outline and the parts.  Most don't, and then only their position
// tells that they belong together.
//
// This looks at all buildings in the file, also those that won't be imported.  So a part never ends up with the wrong building because its own
// was left out by a filter or the boundary.

using System.Collections.Generic;
using System.Linq;
using Rhino.Geometry;

namespace Heron.Osm
{
    /// <summary>The flat shape of a building or a building part.</summary>
    internal sealed class OsmFootprint
    {
        public OsmFeature Feature;
        public List<PolygonPiece> Pieces;
        public BoundingBox Box;
        public double Area;

        /// <summary>For a building: its parts, in the order of the file.</summary>
        public List<OsmFootprint> Parts = new List<OsmFootprint>();

        /// <summary>For a part: the building it belongs to, or null if there is none.</summary>
        public OsmFootprint Building;

        /// <summary>True once it has been put in the output.</summary>
        public bool Done;

        public OsmFootprint(OsmFeature feature, List<PolygonPiece> pieces)
        {
            Feature = feature;
            Pieces = pieces;
            Box = FlatOutline.Box(pieces.SelectMany(p => p.Outline).ToList());
            Area = pieces.Sum(p => p.Area);
        }

        public bool IsNear(OsmFootprint other) => Box.Min.X <= other.Box.Max.X && other.Box.Min.X <= Box.Max.X && Box.Min.Y <= other.Box.Max.Y && other.Box.Min.Y <= Box.Max.Y;
    }

    internal static class OsmParts
    {
        /// <summary>Fills in Building and Parts of all footprints of a file.  Each part gets one building at most.</summary>
        public static void Match(OsmFile file, Dictionary<OsmFeature, OsmFootprint> footprints)
        {
            var listed = Listed(file, footprints);
            // Something can be tagged as a building and as a part.  Mostly it is a building whose lowest part has the shape of the outline, so it counts as a
            // building.  Only if OpenStreetMap lists it as a part of another building, it is a part.  These go first, because a part can't have parts itself
            var buildings = footprints.Values.Where(f => f.Feature.Is("building")).ToList();
            foreach (var both in buildings.Where(f => f.Feature.Is("building:part")).ToList())
            {
                both.Building = BuildingOf(both, listed, Enumerable.Empty<OsmFootprint>());
                if (both.Building != null) buildings.Remove(both);
            }
            foreach (var part in footprints.Values.Where(f => !f.Feature.Is("building"))) part.Building = BuildingOf(part, listed, buildings);
            foreach (var part in footprints.Values) part.Building?.Parts.Add(part);
        }

        private static OsmFootprint BuildingOf(OsmFootprint part, Dictionary<OsmFeature, List<OsmFootprint>> listed, IEnumerable<OsmFootprint> buildings)
        {
            // OpenStreetMap's own list comes first.  A list with several outlines leaves it to the position to choose one of them
            if (listed.TryGetValue(part.Feature, out var outlines))
            {
                outlines = outlines.Where(o => o != part && o.Building == null).ToList();
                if (outlines.Count == 1) return outlines[0];
                if (outlines.Count > 1) return Around(part, outlines) ?? outlines[0];
            }
            return Around(part, buildings);
        }

        /// <summary>
        /// The building that covers most of a part, seen from above, or null if none covers half of it.  If two cover it equally, it is the smaller one.
        /// Outlines often share corners and edges with the building next door, so a single point of the part would not be enough to tell.
        /// </summary>
        private static OsmFootprint Around(OsmFootprint part, IEnumerable<OsmFootprint> buildings)
        {
            OsmFootprint best = null;
            double most = 0.5;
            foreach (var building in buildings)
            {
                if (building == part || !building.IsNear(part)) continue;
                double covered = PolygonRegion.SharedArea(building.Pieces, part.Pieces) / part.Area;
                if (covered < 0.5 || covered < most - 0.01) continue;
                if (best != null && covered < most + 0.01 && building.Area >= best.Area) continue;
                best = building;
                most = covered;
            }
            return best;
        }

        /// <summary>For each part that is listed in a group of type=building: the outlines in that group.</summary>
        private static Dictionary<OsmFeature, List<OsmFootprint>> Listed(OsmFile file, Dictionary<OsmFeature, OsmFootprint> footprints)
        {
            var listed = new Dictionary<OsmFeature, List<OsmFootprint>>();
            foreach (var group in file.Features.Where(f => f.Kind == OsmKind.Group && f.Tag("type") == "building"))
            {
                var outlines = new List<OsmFootprint>();
                var parts = new List<OsmFeature>();
                foreach (var member in group.Members)
                {
                    var found = file.Find(member.Kind, member.Id);
                    if (found == null || !footprints.TryGetValue(found, out var footprint)) continue;
                    if (member.Role == "outline") { if (found.Is("building")) outlines.Add(footprint); }
                    else if (found.Is("building:part")) parts.Add(found);
                }
                if (outlines.Count > 0) foreach (var part in parts) listed[part] = outlines;
            }
            return listed;
        }
    }
}
