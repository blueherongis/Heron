using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace Heron.Utilities.Google3DTiles
{
    // Minimal models for 3D Tiles / Google tileset
    public class Tileset
    {
        [JsonProperty("asset")] public Asset Asset { get; set; }
        [JsonProperty("root")] public TileNode Root { get; set; }
        [JsonProperty("geometricError")] public double GeometricError { get; set; }
        [JsonProperty("refine")] public string Refine { get; set; }
    }

    public class Asset
    {
        [JsonProperty("version")] public string Version { get; set; }
        [JsonProperty("tilesetVersion")] public string TilesetVersion { get; set; }
        [JsonProperty("copyright")] public string Copyright { get; set; }
    }

    public class TileNode
    {
        [JsonProperty("boundingVolume")] public BoundingVolume BoundingVolume { get; set; }
        [JsonProperty("geometricError")] public double GeometricError { get; set; }
        [JsonProperty("refine")] public string Refine { get; set; } // "ADD" or "REPLACE"
        [JsonProperty("content")] public TileContent Content { get; set; }
        [JsonProperty("children")] public List<TileNode> Children { get; set; }
    }

    public class TileContent
    {
        // Google uses "uri" frequently; spec also allows "url"
        [JsonProperty("uri")] public string Uri { get; set; }
        [JsonProperty("url")] public string Url { get; set; }
        public string EffectiveUri => !string.IsNullOrEmpty(Uri) ? Uri : Url;
    }

    public class BoundingVolume
    {
        // 3D Tiles allows: "region" (radians, min/max heights), "box" (ECEF OBB), "sphere" (ECEF)
        // We'll prioritize region (best for spatial pruning).
        [JsonProperty("region")] public double[] Region { get; set; }   // [west,south,east,north,minH,maxH] in radians
        [JsonProperty("box")] public double[] Box { get; set; }         // 12/16 numbers (center + axes)
        [JsonProperty("sphere")] public double[] Sphere { get; set; }   // [x,y,z,r] ECEF
    }

    public class PlannedTile
    {
        public string ContentUri;   // relative (Google)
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
            foreach (var v in values) sb.Append('|').Append(v.ToString("G15", ci));
            sb.Append("|ge=").Append(node.GeometricError.ToString("G15", ci));
            sb.Append("|r=").Append((refine ?? string.Empty).ToUpperInvariant());
            return sb.ToString();
        }
    }

}
