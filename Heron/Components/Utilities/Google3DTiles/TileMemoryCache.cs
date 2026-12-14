using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Geometry;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Heron.Utilities.Google3DTiles
{
    /// <summary>One imported, oriented tile kept in memory.</summary>
    public sealed class CachedTile
    {
        public List<Mesh> Meshes = new List<Mesh>();
        public List<GH_Material> Materials = new List<GH_Material>();
        public string Copyright;
        public long LastUsed;
        public BoundingBox Box = BoundingBox.Empty;
        public int Lod = -1;          // requested LOD of the job that imported it (-1 unknown)
        public bool IsCoarse;         // imported as a coarse preview tile (AOI Async)

        public static BoundingBox BoxOf(List<Mesh> meshes)
        {
            var b = BoundingBox.Empty;
            foreach (var m in meshes) if (m != null) b.Union(m.GetBoundingBox(false));
            return b;
        }
    }

    /// <summary>
    /// In-memory cache of imported tiles in model coordinates, shared by all Google 3D Tiles components
    /// (UI thread only, except Keys which download threads may read). Keyed by the GLB cache file path,
    /// which is named from the stable tile identity. Cleared when the geolocation setup changes.
    /// </summary>
    public static class TileMemoryCache
    {
        public static readonly Dictionary<string, CachedTile> Tiles = new Dictionary<string, CachedTile>(StringComparer.OrdinalIgnoreCase);
        public static readonly ConcurrentDictionary<string, byte> Keys = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        public static long UseClock;
        public static string Signature;
        public static int Invalidations;
        public const int MinTiles = 600;  // LRU bound: max(MinTiles, 2 x the plan being kept)

        public static void Put(string file, CachedTile tile)
        {
            tile.LastUsed = ++UseClock;
            Tiles[file] = tile;
            Keys[file] = 0;
        }

        public static bool TryGet(string file, out CachedTile tile)
        {
            if (file != null && Tiles.TryGetValue(file, out tile)) { tile.LastUsed = ++UseClock; return true; }
            tile = null;
            return false;
        }

        public static void Clear()
        {
            Tiles.Clear();
            Keys.Clear();
            TilePreview.ClearDisplayMaterials();
        }

        /// <summary>UI thread, after GeoUtils.SetSpatialReferences: clears the cache if the geolocation changed. True if cleared.</summary>
        public static bool EnsureSignature()
        {
            var sig = ComputeOrientationSignature();
            if (sig == Signature) return false;
            bool had = Tiles.Count > 0;
            Clear();
            Signature = sig;
            if (had) Invalidations++;
            return had;
        }

        /// <summary>LRU trim; tiles in keep are never dropped.</summary>
        public static void Trim(ICollection<string> keep)
        {
            int limit = Math.Max(MinTiles, 2 * (keep?.Count ?? 0));
            if (Tiles.Count <= limit) return;
            var keepSet = new HashSet<string>(keep ?? new string[0], StringComparer.OrdinalIgnoreCase);
            foreach (var k in Tiles.Where(kv => !keepSet.Contains(kv.Key)).OrderBy(kv => kv.Value.LastUsed)
                                   .Take(Tiles.Count - limit).Select(kv => kv.Key).ToList())
            {
                Tiles.Remove(k);
                Keys.TryRemove(k, out _);
            }
        }

        /// <summary>Identity of the model-space orientation: EarthAnchorPoint, units and Heron SRS.</summary>
        public static string ComputeOrientationSignature()
        {
            var doc = RhinoDoc.ActiveDoc;
            if (doc == null) return "nodoc";
            var e = doc.EarthAnchorPoint;
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            string srs = "";
            try { if (GeoUtils._heronSrs != null) { GeoUtils._heronSrs.ExportToWkt(out srs, null); } } catch { srs = "?"; }
            return string.Join("|",
                e.EarthBasepointLatitude.ToString("R", ci), e.EarthBasepointLongitude.ToString("R", ci), e.EarthBasepointElevation.ToString("R", ci),
                e.ModelBasePoint.ToString(), e.ModelNorth.ToString(), doc.ModelUnitSystem.ToString(),
                GeoUtils._heronSrsToModelTransform.ToString(), srs);
        }
    }
}
