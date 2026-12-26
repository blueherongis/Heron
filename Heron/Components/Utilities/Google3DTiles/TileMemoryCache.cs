// Google 3D Tiles, step 6: remembers imported tiles, so moving the boundary or zooming back does not import them again.
// (See TilesetModels.cs for how the files fit together.)
// There are two caches: the files in the cache folder (GoogleTilesApi) save downloading, and this one saves
// reading and converting. This one is gone when Rhino closes.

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
        public bool IsCoarse;         // imported as a coarse preview tile (async components)
        public string Source;         // where the tile came from: null for Google, "ion<asset id>" for Cesium ion

        /// <summary>Bounding box around all the meshes of a tile.</summary>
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
        // Keys holds the names of the tiles in Tiles that are up to date. A normal Dictionary must not be read while
        // another thread changes it, so download threads only use Keys (a thread-safe type).
        public static readonly Dictionary<string, CachedTile> Tiles = new Dictionary<string, CachedTile>(StringComparer.OrdinalIgnoreCase);
        public static readonly ConcurrentDictionary<string, byte> Keys = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        // Goes up by one on every use. The tile with the lowest LastUsed is the one unused for longest.
        public static long UseClock;
        // Geolocation the cached meshes were made for (see EnsureSignature)
        public static string Signature;
        public static int Invalidations;
        // LRU = "least recently used": when there are too many tiles, the ones unused for longest go first.
        public const int MinTiles = 600;  // LRU bound: max(MinTiles, 2 x the plan being kept)

        /// <summary>True if the tile is in memory and was made from the file as it is now. Any thread.</summary>
        public static bool IsCurrent(string file) => file != null && Keys.ContainsKey(file);

        /// <summary>
        /// Any thread: the file was replaced by a different version, so it has to be imported again. The old meshes
        /// stay in Tiles until then, so they can still be shown while loading.
        /// </summary>
        public static void MarkOutdated(string file) => Keys.TryRemove(file, out _);

        /// <summary>Adds a tile, or replaces it.</summary>
        public static void Put(string file, CachedTile tile)
        {
            tile.LastUsed = ++UseClock;
            Tiles[file] = tile;
            Keys[file] = 0;
        }

        /// <summary>Looks up a tile and marks it as just used.</summary>
        public static bool TryGet(string file, out CachedTile tile)
        {
            if (file != null && Tiles.TryGetValue(file, out tile)) { tile.LastUsed = ++UseClock; return true; }
            tile = null;
            return false;
        }

        /// <summary>Forgets all tiles.</summary>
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
                GeoUtils._heronSrsToModelTransform.ToString(), srs, HeronSRS.Instance.VerticalDatum);
        }
    }
}
