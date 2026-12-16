// Google 3D Tiles, data classes: what Google's tileset JSON looks like as C# objects.
//
// The Google 3D Tiles code works in this order (good order to read the files in, too):
//   1. TilesetModels      the data classes (this file)
//   2. GoogleTilesApi     talks to Google and keeps downloaded files in the cache folder
//   3. TilesetWalker      searches the tree of tiles and decides which ones are needed
//   4. TileDownloader     downloads those tiles, several at a time
//   5. GlbReader          turns a tile file (.glb) into Rhino meshes
//      TileImportSession  fallback reader, materials, and moving meshes to their place in the model
//      TileImporter       runs step 5 for a whole list of files
//   6. TileMemoryCache    remembers finished meshes; TilePreview draws and bakes them
// The components in "GIS API/Google3DTiles*.cs" tie these steps together.
//
// A tileset is a tree. The root tile covers the whole Earth coarsely; each level of children covers
// smaller areas in more detail. Going deeper in the tree = higher LOD (level of detail).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace Heron.Utilities.Google3DTiles
{
    // Only the parts of the 3D Tiles format that Heron needs. [JsonProperty] gives the name used in the JSON.

    /// <summary>One tileset JSON file: a tree of tiles starting at Root.</summary>
    public class Tileset
    {
        [JsonProperty("asset")] public Asset Asset { get; set; }
        [JsonProperty("root")] public TileNode Root { get; set; }
        [JsonProperty("geometricError")] public double GeometricError { get; set; }
        [JsonProperty("refine")] public string Refine { get; set; }
    }

    /// <summary>General information about a tileset.</summary>
    public class Asset
    {
        [JsonProperty("version")] public string Version { get; set; }
        [JsonProperty("tilesetVersion")] public string TilesetVersion { get; set; }
        [JsonProperty("copyright")] public string Copyright { get; set; }
    }

    /// <summary>
    /// One tile in the tree: the area it covers, its content (a mesh file, or a link to another
    /// tileset JSON) and its more detailed children.
    /// </summary>
    public class TileNode
    {
        [JsonProperty("boundingVolume")] public BoundingVolume BoundingVolume { get; set; }
        [JsonProperty("geometricError")] public double GeometricError { get; set; }
        // GeometricError (above): how far off, in meters, this tile is from full detail. Smaller = more detailed.
        // Refine: REPLACE = the children take this tile's place; ADD = the children are shown together with it.
        [JsonProperty("refine")] public string Refine { get; set; } // "ADD" or "REPLACE"
        [JsonProperty("content")] public TileContent Content { get; set; }
        [JsonProperty("children")] public List<TileNode> Children { get; set; }
    }

    /// <summary>Link to a tile's content: a .glb (mesh) or a .json (another tileset that continues the tree).</summary>
    public class TileContent
    {
        // Google uses "uri" frequently; spec also allows "url"
        [JsonProperty("uri")] public string Uri { get; set; }
        [JsonProperty("url")] public string Url { get; set; }
        public string EffectiveUri => !string.IsNullOrEmpty(Uri) ? Uri : Url;
    }

    /// <summary>
    /// The space a tile occupies. Used to skip tiles outside the boundary.
    /// ECEF = "Earth-centered, Earth-fixed": X, Y, Z in meters measured from the center of the Earth.
    /// OBB = oriented bounding box, a box that can be rotated.
    /// </summary>
    public class BoundingVolume
    {
        // 3D Tiles allows: "region" (radians, min/max heights), "box" (ECEF OBB), "sphere" (ECEF)
        // A tile normally has one of them. If there are several, Heron uses box, then sphere or region.
        [JsonProperty("region")] public double[] Region { get; set; }   // [west,south,east,north,minH,maxH] in radians
        [JsonProperty("box")] public double[] Box { get; set; }         // 12/16 numbers (center + axes)
        [JsonProperty("sphere")] public double[] Sphere { get; set; }   // [x,y,z,r] ECEF
    }

    /// <summary>A tile the walker has decided is needed (not downloaded yet).</summary>
    public class PlannedTile
    {
        public string ContentUri;   // relative (Google)
        // Level in the tree, counted from the root (0). Compared with the LOD input.
        public int Depth;
        public BoundingVolume BV;
        public string Refine;       // ADD/REPLACE/null
        public string StableKey;    // session-independent tile identity (TileIdentity), used for the GLB cache name
        public string CoarseKey;    // coarse-to-fine: ContentUri of the coarse ancestor this tile replaces (null if none)
        public bool IsCoarse;       // coarse-to-fine: this is a coarse preview tile, not part of the plan
    }

    /// <summary>
    /// Session-independent identity for a tile. Google's GLB URLs change with every session, so the
    /// cache is keyed on the node's bounding volume, geometric error and refine mode instead.
    /// </summary>
    public static class TileIdentity
    {
        /// <summary>Builds the identity as text, e.g. "box|x|y|z...|ge=12.5|r=REPLACE". Null if the tile has no bounding volume.</summary>
        public static string ComputeStableKey(TileNode node, string refine)
        {
            if (node?.BoundingVolume == null) return null;
            var bv = node.BoundingVolume;
            string kind; double[] values;
            if (bv.Box != null && bv.Box.Length > 0) { kind = "box"; values = bv.Box; }
            else if (bv.Region != null && bv.Region.Length > 0) { kind = "region"; values = bv.Region; }
            else if (bv.Sphere != null && bv.Sphere.Length > 0) { kind = "sphere"; values = bv.Sphere; }
            else return null;

            var ci = System.Globalization.CultureInfo.InvariantCulture;
            var sb = new StringBuilder(kind);
            // "G15" and the invariant culture give the same text on every computer (always "." for decimals).
            foreach (var v in values) sb.Append('|').Append(v.ToString("G15", ci));
            sb.Append("|ge=").Append(node.GeometricError.ToString("G15", ci));
            sb.Append("|r=").Append((refine ?? string.Empty).ToUpperInvariant());
            return sb.ToString();
        }
    }

}
