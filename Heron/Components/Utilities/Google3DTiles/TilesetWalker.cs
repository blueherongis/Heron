// Google 3D Tiles, step 3: decides WHICH tiles are needed; it does not download any meshes.
// (See TilesetModels.cs for how the files fit together.)
//
// Starting at the root, it looks at one tile at a time ("walks" the tree):
//   - outside the boundary?           skip it and everything below it
//   - detailed enough?                add it to the plan (the list of tiles to download)
//   - otherwise                       look at its children
// "Detailed enough" means the requested LOD is reached or, for the POI components, that the tile is far
// enough from the points of interest that extra detail would not be noticed.
// All overlap tests are done in ECEF (meters from the center of the Earth), as Google's tiles use it.

using Rhino;
using Rhino.Geometry;
using Rhino.Geometry.Intersect;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Linq;
using static System.Windows.Forms.VisualStyles.VisualStyleElement.ScrollBar;
// Removed direct using of OSGeo.OSR to avoid name collision with the Heron GH component named CoordinateTransformation.
// Use an alias instead.
using OSR = OSGeo.OSR;

namespace Heron.Utilities.Google3DTiles
{
    /// <summary>
    /// Counts of what happened during a walk, shown in the Info output.
    /// </summary>
    public class TilesetTraversalStats
    {
        public int PlannedGlbs;
        public int JsonFetches;
        public int NodeVisits;
        public int PrunedByAoi;
        public int LeafHeuristicStops;
        public int ExpandedJsonAtMaxDepth;
        public int MaxDepthSeen;
        public bool HitTilePlanBudget;
        public bool HitJsonFetchBudget;
        public bool HitNodeVisitBudget;
        public bool EmptyPlan;
        public string EmptyPlanReason;
        public double RelaxAoiMeters;
        public int ChildFetchFailures;      // child tilesets that could not be fetched (their subtree is missing from the plan)
        public string FirstChildFetchError;
        public bool RelaxedMode => RelaxAoiMeters > 0;

        public IEnumerable<string> ToInfoLines()
        {
            yield return string.Format("Traversal: GLBs={0}, JsonFetches={1}, NodeVisits={2}, PrunedAoi={3}", PlannedGlbs, JsonFetches, NodeVisits, PrunedByAoi);
            yield return string.Format("HeuristicLeaves={0}, JsonAtMaxExpanded={1}, MaxDepthSeen={2}", LeafHeuristicStops, ExpandedJsonAtMaxDepth, MaxDepthSeen);
            if (HitTilePlanBudget || HitJsonFetchBudget || HitNodeVisitBudget)
            {
                yield return string.Format("Budgets hit: plan={0}, json={1}, visits={2}", HitTilePlanBudget, HitJsonFetchBudget, HitNodeVisitBudget);
            }
            if (ChildFetchFailures > 0)
            {
                yield return string.Format("Child tileset fetches FAILED: {0} (those areas are missing). First error: {1}", ChildFetchFailures, FirstChildFetchError);
            }
            if (RelaxedMode)
            {
                yield return string.Format("AOI relaxed by {0} m for pruning.", RelaxAoiMeters);
            }
            if (EmptyPlan && !string.IsNullOrEmpty(EmptyPlanReason))
            {
                yield return "Empty plan reason: " + EmptyPlanReason;
            }
        }
    }

    /// <summary>
    /// Walks the tile tree and returns the tiles needed for a boundary (and points of interest).
    /// "Pruning" = skipping a tile and everything below it.
    /// </summary>
    public class TilesetWalker
    {
        private readonly GoogleTilesApi _api;
        // AOI = area of interest: the boundary's bounding rectangle.
        private readonly List<Point3d> _aoiEcef;
        private readonly Point3d _aoiEcefMin, _aoiEcefMax, _aoiEcefCenter;
        private readonly double _aoiEcefRadius;
        private readonly int _maxLod;
        private readonly double _relaxAoiMeters;
        private readonly Point3d _aoiEcefMinExpanded, _aoiEcefMaxExpanded;
        private readonly double _aoiEcefRadiusExpanded;
        private readonly Box _aoiEcefBox;
        // Boundary as longitude/latitude in degrees (with the relax margin), for "region" bounding volumes
        private readonly bool _hasAoiDegrees;
        private readonly double _aoiWest, _aoiSouth, _aoiEast, _aoiNorth;

        // POI = points of interest (POI components only)
        private readonly List<Point3d> _pois;
        private readonly PointCloud _poisEcefCloud = new PointCloud();
        // The POIs as longitude/latitude (degrees) and height, for tiles whose bounding volume is a region.
        private readonly List<(double Lon, double Lat, double H)> _poisDegrees = new List<(double, double, double)>();
        private readonly double _maxSSE;
        private readonly double _k;

        // Traversal budgets
        // Safety limits, so a huge boundary with a high LOD cannot run forever. The Info output says if one was hit.
        private const int TilePlanBudget = 20000;
        private const int JsonFetchBudget = 4000;
        private const int NodeVisitBudget = 80000;
        private const double LeafSizeRelaxFactor = 1.15;
        
        
        // AOI metrics (meters) for size heuristic - computed from ECEF bounds
        private readonly double _aoiWidthMeters;
        private readonly double _aoiHeightMeters;
        private readonly double _targetLeafWidthMeters;
        private readonly double _targetLeafHeightMeters;
        

        // Stats
        public TilesetTraversalStats Stats { get; private set; } = new TilesetTraversalStats();

        /// <summary>
        /// Sets up a tileset walker for the given AOI and max LOD. Optionally relaxes AOI for culling.
        /// Set relaxAoiMeters > 0 to expand AOI by that many meters in all directions for culling purposes.
        /// Create it on the UI thread: it reads the Rhino document. PlanDownloads can then run on a background thread.
        /// </summary>
        /// <param name="api">Used to fetch child tilesets.</param>
        /// <param name="aoiModel">Boundary rectangle in model coordinates; the first four points are its corners.</param>
        /// <param name="maxLod">Deepest level of the tree to use.</param>
        /// <param name="relaxAoiMeters">Extra margin around the boundary (0 = none).</param>
        /// <param name="pois">Points of interest in model coordinates (POI components only).</param>
        /// <param name="maxSSE">Largest acceptable screen space error, in pixels (POI components only).</param>
        /// <param name="k">Pixels per meter seen from 1 meter away (POI components only).</param>
        /// <exception cref="InvalidOperationException">The boundary or a POI could not be converted to ECEF.</exception>
        public TilesetWalker(GoogleTilesApi api, Polyline aoiModel, int maxLod, double relaxAoiMeters = 0.0, 
            List<Point3d> pois = null, double maxSSE = 16.0, double k = 600.0)
        {
            _api = api;
            _maxLod = Math.Max(0, maxLod);
            // Private copies of the SRS definitions: the traversal may run on a background thread, while
            // GeoUtils' static GDAL objects are replaced by every solve on the UI thread (and are not thread-safe).
            try
            {
                _llhSrs = GeoUtils._wgsLatLonHeightSrs?.Clone();
                _ecefSrs = GeoUtils._wgsEcefSrs?.Clone();
            }
            catch { _llhSrs = null; _ecefSrs = null; }
            _relaxAoiMeters = relaxAoiMeters < 0 ? 0 : relaxAoiMeters;
            _pois = pois;

            // Maximum Screen Space Error.
            // Screen space error = how many pixels wrong a tile would look from a POI. Lower = more detail.
            // Standard = 16, High Fidelity = 8, Cinematic = 1 to 2, Mobile Default = 32, Max Performance = 64
            _maxSSE = Math.Max(1.0, maxSSE);

            // Pseudo viewport factor; tune this.
            // K is a constant depending on FOV and viewport height.
            // Distance Influence: K is essentially the conversion factor that defines
            // how many pixels a 1-meter object occupies when it is exactly 1 meter away from the camera. 
            // 1080p at 60deg FOV ~= 935
            // 4k at 60deg FOV ~= 1870
            // 720p at 60deg FOV ~= 620
            _k = Math.Max(100.0, k); 
            
            // Convert AOI to ECEF polygon once
            try
            {
                _aoiEcef = GeoUtils.AoiToEcefGdal(aoiModel);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "Failed to convert AOI to ECEF coordinates. This may be due to missing or invalid EarthAnchorPoint. " +
                    "Ensure Rhino document is open and EarthAnchorPoint is properly set using Heron's SetEAP component.", ex);
            }

            // Precompute ECEF bounds for fast culling
            var polylineEcef = new Polyline(_aoiEcef);
            _aoiEcefCenter = polylineEcef.CenterPoint();
            _aoiEcefMin = _aoiEcef[0]; // Lower left
            _aoiEcefMax = _aoiEcef[2]; // Upper right
            _aoiEcefRadius = _aoiEcefCenter.DistanceTo(_aoiEcefMax);

            // Expanded bounds if relaxing
            if (_relaxAoiMeters > 0)
            {
                _aoiEcefMinExpanded = new Point3d(_aoiEcefMin.X - _relaxAoiMeters, _aoiEcefMin.Y - _relaxAoiMeters, _aoiEcefMin.Z - _relaxAoiMeters);
                _aoiEcefMaxExpanded = new Point3d(_aoiEcefMax.X + _relaxAoiMeters, _aoiEcefMax.Y + _relaxAoiMeters, _aoiEcefMax.Z + _relaxAoiMeters);
                _aoiEcefRadiusExpanded = _aoiEcefRadius + _relaxAoiMeters;
            }
            else
            {
                _aoiEcefMinExpanded = _aoiEcefMin;
                _aoiEcefMaxExpanded = _aoiEcefMax;
                _aoiEcefRadiusExpanded = _aoiEcefRadius;
            }

            // Translate the AOI to an ECEF oriented box for disjoint test
            _aoiEcefBox = GetAoiEcefBox(_aoiEcefCenter, _aoiEcefMinExpanded, _aoiEcefMaxExpanded);

            try
            {
                var wgs = GeoUtils.AoiToWgs(aoiModel);
                double marginLat = _relaxAoiMeters / 111320.0;
                double marginLon = marginLat / Math.Max(0.01, Math.Cos(RhinoMath.ToRadians((wgs.minLat + wgs.maxLat) / 2)));
                _aoiWest = wgs.minLon - marginLon; _aoiEast = wgs.maxLon + marginLon;
                _aoiSouth = wgs.minLat - marginLat; _aoiNorth = wgs.maxLat + marginLat;
                _hasAoiDegrees = true;
            }
            catch { _hasAoiDegrees = false; }

            // Approximate AOI size in meters. Only used for tiles with a "region" bounding volume (see PlanDownloadsCore).
            var diagonal = _aoiEcefMax - _aoiEcefMin;
            _aoiWidthMeters = Math.Max(diagonal.X, diagonal.Y); // Rough approximation
            _aoiHeightMeters = Math.Max(diagonal.X, diagonal.Y);

            double denom = Math.Pow(2.0, _maxLod <= 0 ? 1 : _maxLod);
            _targetLeafWidthMeters = (_aoiWidthMeters / denom);
            _targetLeafHeightMeters = (_aoiHeightMeters / denom);

            if (_pois != null)
            {
                try
                {
                    foreach (var poi in _pois)
                    {
                        var pt = GeoUtils.ModelToEcefPoint(poi);
                        _poisEcefCloud.Add(pt);
                        var d = GeoUtils.EcefToWgs84Gdal(pt);
                        _poisDegrees.Add((d.lonDeg, d.latDeg, d.h));
                    }
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        "Failed to convert POI to ECEF coordinates. This may be due to missing or invalid EarthAnchorPoint. " +
                        "Ensure Rhino document is open and EarthAnchorPoint is properly set using Heron's SetEAP component.", ex);
                }
            }

        }

        // ---- Optional streaming hooks (used by the async component; null/default = previous behaviour) ----

        /// <summary>Called on the walking thread each time a GLB tile is added to the plan.</summary>
        public Action<PlannedTile> TilePlanned { get; set; }

        /// <summary>When cancelled, the traversal stops early and returns what it has planned so far.</summary>
        public System.Threading.CancellationToken Cancellation { get; set; }

        /// <summary>
        /// Child tilesets fetched at the same time. 1 (default) = the original one-at-a-time traversal.
        /// Above 1, fetches run on background tasks while the traversal itself stays on this thread
        /// (stats, budgets and plan lists are only touched here); the planned set is the same, only the order differs.
        /// </summary>
        public int ConcurrentChildFetches { get; set; } = 1;

        /// <summary>
        /// Coarse-to-fine support (off when below 0). A REPLACE node with GLB content at this depth that the
        /// traversal descends through is reported via CoarsePlanned (it is NOT added to the plan); planned tiles
        /// below it carry its ContentUri as CoarseKey, and CoarseGroupPlanned(key) fires once its subtree is walked.
        /// </summary>
        public int CoarseDepth { get; set; } = -1;
        public Action<PlannedTile> CoarsePlanned { get; set; }
        public Action<string> CoarseGroupPlanned { get; set; }

        // This walker's own lat/lon/height -> ECEF transform, for "region" bounding volumes during PlanDownloads.
        private readonly OSR.SpatialReference _llhSrs, _ecefSrs;
        private OSR.CoordinateTransformation _llhToEcef;      // created/used/disposed on the traversal thread

        private Point3d Wgs84ToEcef(double lonDeg, double latDeg, double h)
        {
            if (_llhToEcef == null) return GeoUtils.Wgs84ToEcefGdal(lonDeg, latDeg, h); // outside PlanDownloads (UI thread)
            var p = new double[] { lonDeg, latDeg, h };
            _llhToEcef.TransformPoint(p);
            return new Point3d(p[0], p[1], p[2]);
        }

        private int _liveJsonFetches;
        private int _livePlanned;
        /// <summary>Child tileset lookups so far in the current traversal (readable from other threads).</summary>
        public int LiveJsonFetches => System.Threading.Volatile.Read(ref _liveJsonFetches);
        /// <summary>GLB tiles planned so far in the current traversal (readable from other threads).</summary>
        public int LivePlanned => System.Threading.Volatile.Read(ref _livePlanned);

        private static void NoteFetchFailure(TilesetTraversalStats stats, Exception ex)
        {
            if (System.Threading.Interlocked.Increment(ref stats.ChildFetchFailures) == 1)
                stats.FirstChildFetchError = ex.GetBaseException().Message;
        }

        private void NotifyPlanned(PlannedTile tile)
        {
            var cb = TilePlanned;
            if (cb == null) return;
            try { cb(tile); } catch { /* a listener must not break the traversal */ }
        }

        /// <summary>
        /// Walks the tree from root and returns the tiles to download. usePoi = true lowers the detail with
        /// distance from the points of interest. Creates the GDAL transform on the thread it runs on, because
        /// GDAL objects must not be shared between threads.
        /// </summary>
        public List<PlannedTile> PlanDownloads(Tileset root, bool usePoi = false)
        {
            if (_llhSrs != null && _ecefSrs != null)
            {
                try { _llhToEcef = new OSR.CoordinateTransformation(_llhSrs, _ecefSrs); } catch { _llhToEcef = null; }
            }
            try { return PlanDownloadsCore(root, usePoi); }
            finally
            {
                var t = _llhToEcef; _llhToEcef = null;
                try { t?.Dispose(); } catch { }
            }
        }

        private List<PlannedTile> PlanDownloadsCore(Tileset root, bool usePoi)
        {
            System.Threading.Volatile.Write(ref _liveJsonFetches, 0);
            System.Threading.Volatile.Write(ref _livePlanned, 0);
            var stats = new TilesetTraversalStats();
            stats.RelaxAoiMeters = _relaxAoiMeters;
            Stats = stats; // reset

            if (root?.Root == null)
            {
                stats.EmptyPlan = true;
                stats.EmptyPlanReason = "Tileset root missing";
                throw new Exception("Tileset has no root.");
            }

            var planned = new List<PlannedTile>();
            // Links already handled, so no tileset or tile is taken twice.
            var visitedJson = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            var seenGlb = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase); // prevent duplicate GLB entries
            int jsonFetches = 0;
            int nodeVisits = 0;
            // Stack items: node, depth, parent refine, coarse group key (null when not under a coarse tile)
            // The stack is the to-do list of tiles still to look at.
            var stack = new Stack<System.Tuple<TileNode, int, string, string>>();
            stack.Push(System.Tuple.Create(root.Root, 0, root.Refine, (string)null));

            // Coarse groups: outstanding = stack items + in-flight fetches (+1 while the coarse node itself is processed)
            var outstanding = new Dictionary<string, int>(System.StringComparer.OrdinalIgnoreCase);
            var seenCoarse = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            string popGroup = null;
            System.Action<string> inc = g => { if (g != null) outstanding[g] = outstanding.TryGetValue(g, out var c) ? c + 1 : 1; };
            System.Action<string> release = g =>
            {
                if (g == null || !outstanding.TryGetValue(g, out var c)) return;
                outstanding[g] = --c;
                if (c == 0) { try { CoarseGroupPlanned?.Invoke(g); } catch { } }
            };

            // Timing, for the Info output
            var fetchStopwatch = new Stopwatch();
            long totalFetchMs = 0;
            int fetchCount = 0;
            var intersectStopwatch = new Stopwatch();
            long totalIntersectMs = 0;
            int intersectCount = 0;

            // Concurrent child-tileset fetches (ConcurrentChildFetches > 1): results come back through this queue.
            int maxConcurrent = Math.Max(1, ConcurrentChildFetches);
            var fetched = new System.Collections.Concurrent.BlockingCollection<System.Tuple<TileNode, int, string, string>>();
            var fetchGate = new System.Threading.SemaphoreSlim(maxConcurrent);
            int fetchesInFlight = 0;
            // Fetches a child tileset and puts its root tile on the to-do list. With one fetch at a time it
            // waits for the answer; otherwise it starts a background task and the answer arrives through "fetched".
            System.Action<string, string, int, string, string> fetchChild = (jsonUri, key, d, refine, group) =>
            {
                if (maxConcurrent <= 1)
                {
                    Tileset ts = null;
                    try { ts = _api.GetChildTileset(jsonUri, key); }
                    catch (Exception ex) { NoteFetchFailure(stats, ex); }
                    if (ts?.Root != null) { stack.Push(System.Tuple.Create(ts.Root, d, ts.Refine ?? refine, group)); inc(group); }
                    return;
                }
                fetchesInFlight++;
                inc(group); // counted while in flight; the result's stack item takes the count over
                // Waiting for a turn ("await ... WaitAsync") doesn't hold a thread, so hundreds of waiting fetches
                // can't use up the threads that the tile downloads need.
                System.Threading.Tasks.Task.Run(async () =>
                {
                    Tileset ts = null;
                    await fetchGate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        for (int attempt = 0; attempt < 2 && ts == null && !Cancellation.IsCancellationRequested; attempt++)
                        {
                            try { ts = _api.GetChildTileset(jsonUri, key); }
                            catch (Exception ex)
                            {
                                if (attempt == 1) NoteFetchFailure(stats, ex);
                                else await System.Threading.Tasks.Task.Delay(300).ConfigureAwait(false); // one retry (e.g. a transient HTTP error)
                            }
                        }
                    }
                    finally { fetchGate.Release(); }
                    // Always return an item (node may be null) so the group count is released when it is popped.
                    fetched.Add(System.Tuple.Create(ts?.Root, d, ts?.Refine ?? refine, group));
                });
            };

            // ---- Main loop: one tile per round, until nothing is left to look at ----
            while (stack.Count > 0 || fetchesInFlight > 0)
            {
                release(popGroup); popGroup = null; // the previous node is finished
                if (Cancellation.IsCancellationRequested) break;
                // Take finished fetches; wait for one only when there is nothing else to do.
                if (fetchesInFlight > 0)
                {
                    System.Tuple<TileNode, int, string, string> done;
                    if (stack.Count == 0)
                    {
                        if (!fetched.TryTake(out done, 100)) continue; // re-checks cancellation
                        fetchesInFlight--;
                        if (done != null) stack.Push(done);
                    }
                    while (fetched.TryTake(out done)) { fetchesInFlight--; if (done != null) stack.Push(done); }
                    if (stack.Count == 0) continue;
                }
                System.Threading.Volatile.Write(ref _liveJsonFetches, jsonFetches);
                System.Threading.Volatile.Write(ref _livePlanned, planned.Count);
                if (planned.Count >= TilePlanBudget) { stats.HitTilePlanBudget = true; break; }
                if (jsonFetches >= JsonFetchBudget) { stats.HitJsonFetchBudget = true; break; }
                if (nodeVisits >= NodeVisitBudget) { stats.HitNodeVisitBudget = true; break; }

                var current = stack.Pop();
                var node = current.Item1;
                int depth = current.Item2;
                string parentRefine = current.Item3;
                string group = current.Item4;
                popGroup = group;
                if (node == null) continue;
                nodeVisits++;
                if (depth > stats.MaxDepthSeen) stats.MaxDepthSeen = depth;

                // POI mode: is this tile detailed enough for its distance to the nearest POI?
                double distance = 1.0;
                double sse = 1.0;
                bool withinMaxSse = false;
                if (usePoi && _poisEcefCloud.IsValid && node.BoundingVolume != null)
                {
                    distance = PoiDistance(node.BoundingVolume);
                    // The same error looks smaller from farther away, so far tiles pass with less detail.
                    sse = (_k * node.GeometricError) / Math.Max(distance, 1.0); // prevent div by zero
                    if (sse > _maxSSE)
                    {
                        stats.PrunedByAoi++;
                        // Too coarse here: keep going to its children. (Only counted as pruned, not actually skipped.)
                    }
                    else withinMaxSse = true;
                }

                // Spatial pruning (timed)
                intersectStopwatch.Restart();
                var intersects = IntersectsAoi(node.BoundingVolume);
                intersectStopwatch.Stop();
                totalIntersectMs += intersectStopwatch.ElapsedMilliseconds;
                intersectCount++;
                if (!intersects) { stats.PrunedByAoi++; continue; }

                var nodeRefine = node.Refine ?? parentRefine ?? "REPLACE";
                bool hasChildren = node.Children != null && node.Children.Count > 0;
                bool reachedLod = depth >= _maxLod;
                var uri = node.Content?.EffectiveUri;
                bool hasContent = !string.IsNullOrEmpty(uri);
                bool isJsonContent = hasContent && IsJsonUri(uri);
                bool isGlbContent = hasContent && IsGlbUri(uri);

                // Leaf logic: only treat as leaf if no children OR reached max LOD and geometry is directly available (GLB)
                bool treatAsLeaf = (!hasChildren) || (reachedLod && isGlbContent) || (withinMaxSse && isGlbContent);
                
                
                // Stop early when the tile is already about as small as a tile at the requested LOD would be.
                // Only applies to tiles whose bounding volume is a "region".
                if (!treatAsLeaf && TryRegionSizeMeters(node.BoundingVolume, out double regionWidthM, out double regionHeightM))
                {
                    if (regionWidthM <= _targetLeafWidthMeters * LeafSizeRelaxFactor &&
                        regionHeightM <= _targetLeafHeightMeters * LeafSizeRelaxFactor &&
                        (isGlbContent || !hasChildren))
                    {
                        treatAsLeaf = true;
                        stats.LeafHeuristicStops++;
                    }
                }              

                // Coarse tile: shown first by the caller, replaced by the planned tiles found below it.
                string childGroup = group;
                if (!treatAsLeaf && CoarseDepth >= 0 && depth == CoarseDepth && group == null && isGlbContent &&
                    !nodeRefine.Equals("ADD", System.StringComparison.OrdinalIgnoreCase) && seenCoarse.Add(uri))
                {
                    childGroup = uri;
                    outstanding[uri] = 1;   // held by this node until it is finished
                    popGroup = uri;
                    var coarse = new PlannedTile { ContentUri = uri, Depth = depth, BV = node.BoundingVolume, Refine = nodeRefine, StableKey = TileIdentity.ComputeStableKey(node, nodeRefine), CoarseKey = uri, IsCoarse = true };
                    try { CoarsePlanned?.Invoke(coarse); } catch { }
                }

                if (treatAsLeaf)
                {
                    if (hasContent)
                    {
                        if (isJsonContent)
                        {
                            // JSON wrapper at or below max depth -> expand without increasing depth (JSON depth does not count)
                            if (!visitedJson.Contains(uri) && jsonFetches < JsonFetchBudget)
                            {
                                visitedJson.Add(uri);
                                jsonFetches++;
                                stats.ExpandedJsonAtMaxDepth++;
                                fetchChild(uri, TileIdentity.ComputeStableKey(node, nodeRefine), depth, nodeRefine, group);
                            }
                        }
                        else if (isGlbContent)
                        {
                            if (seenGlb.Add(uri))
                            {
                                var plannedTile = new PlannedTile { ContentUri = uri, Depth = depth, BV = node.BoundingVolume, Refine = nodeRefine, StableKey = TileIdentity.ComputeStableKey(node, nodeRefine), CoarseKey = group };
                                planned.Add(plannedTile);
                                NotifyPlanned(plannedTile);
                            }
                        }
                    }
                    continue;
                }

                // Descend children
                if (hasChildren)
                {
                    foreach (var child in node.Children)
                    {
                        var childUri = child.Content?.EffectiveUri;
                        bool childHasContent = !string.IsNullOrEmpty(childUri);
                        bool childIsJson = childHasContent && IsJsonUri(childUri);
                        if (childIsJson)
                        {
                            // Fetch child tileset (JSON wrapper) without depth increment (JSON depth ignored)
                            if (jsonFetches < JsonFetchBudget && !visitedJson.Contains(childUri))
                            {
                                // With parallel fetches this only times starting the fetch, not the fetch itself.
                                fetchStopwatch.Restart();
                                visitedJson.Add(childUri);
                                jsonFetches++;
                                fetchChild(childUri, TileIdentity.ComputeStableKey(child, child.Refine ?? nodeRefine), depth, nodeRefine, childGroup);
                                fetchStopwatch.Stop();
                                totalFetchMs += fetchStopwatch.ElapsedMilliseconds;
                                if (fetchStopwatch.ElapsedMilliseconds > 0) fetchCount++;
                            }
                            continue;
                        }
                        // Non-JSON child: normal depth increment
                        stack.Push(System.Tuple.Create(child, depth + 1, nodeRefine, childGroup));
                        inc(childGroup);
                    }
                }

                // refine == ADD include parent GLB
                if (nodeRefine.Equals("ADD", System.StringComparison.OrdinalIgnoreCase) && isGlbContent)
                {
                    if (seenGlb.Add(uri))
                    {
                        var plannedTile = new PlannedTile { ContentUri = uri, Depth = depth, BV = node.BoundingVolume, Refine = nodeRefine, StableKey = TileIdentity.ComputeStableKey(node, nodeRefine), CoarseKey = group };
                        planned.Add(plannedTile);
                        NotifyPlanned(plannedTile);
                    }
                }
            }
            if (!Cancellation.IsCancellationRequested) release(popGroup);

            // Timing summary
            if (fetchCount > 0)
                stats.EmptyPlanReason += $"Child-tileset fetches: {fetchCount}, totalFetchMs={totalFetchMs}ms, avg={(double)totalFetchMs / fetchCount:F1}ms";
            if (intersectCount > 0)
                stats.EmptyPlanReason += $" Intersection checks: {intersectCount}, totalIntersectMs={totalIntersectMs}ms, avg={(double)totalIntersectMs / intersectCount:F3}ms";

            stats.PlannedGlbs = planned.Count;
            stats.JsonFetches = jsonFetches;
            System.Threading.Volatile.Write(ref _liveJsonFetches, jsonFetches);
            System.Threading.Volatile.Write(ref _livePlanned, planned.Count);
            stats.NodeVisits = nodeVisits;
            if (planned.Count == 0)
            {
                stats.EmptyPlan = true;
                if (stats.PrunedByAoi > 0 && nodeVisits > 0)
                    stats.EmptyPlanReason = "All nodes pruned by AOI";
                else if (stats.HitJsonFetchBudget)
                    stats.EmptyPlanReason = "JSON fetch budget hit before reaching GLBs";
                else if (stats.HitNodeVisitBudget)
                    stats.EmptyPlanReason = "Node visit budget hit";
                else if (stats.HitTilePlanBudget)
                    stats.EmptyPlanReason = "Tile plan budget hit";
                else
                    stats.EmptyPlanReason = "Traversal produced no GLB content (possible deep JSON wrappers beyond budgets)";
            }

            return planned;
        }

        /// <summary>Not used any more; fetchChild in PlanDownloadsCore does this now.</summary>
        private Tileset SafeFetchChildTileset(string jsonUri, string stableKey, HashSet<string> visitedJson, ref int jsonFetches)
        {
            try
            {
                visitedJson.Add(jsonUri);
                jsonFetches++;
                var childTileset = _api.GetChildTileset(jsonUri, stableKey);
                
                return childTileset;
            }
            catch { return null; }
        }

        /// <summary>
        /// POI mode: distance in meters from the nearest POI to a tile, used to judge how much detail the tile needs.
        ///   - box (Google's tiles): to the box center, as before
        ///   - sphere (e.g. Cesium photogrammetry): to the sphere's surface, 0 inside it
        ///   - region (e.g. Cesium OSM Buildings): to the closest point of the region. Regions near the top of a tileset
        ///     cover whole continents, so their center could be thousands of km from a POI inside them.
        /// </summary>
        private double PoiDistance(BoundingVolume bv)
        {
            if (bv.Box != null && bv.Box.Length >= 12)
            {
                var c = GetEcefBox(bv.Box).Center;
                return _poisEcefCloud[_poisEcefCloud.ClosestPoint(c)].Location.DistanceTo(c);
            }
            if (bv.Sphere != null && bv.Sphere.Length >= 4)
            {
                var c = new Point3d(bv.Sphere[0], bv.Sphere[1], bv.Sphere[2]);
                return Math.Max(0, _poisEcefCloud[_poisEcefCloud.ClosestPoint(c)].Location.DistanceTo(c) - bv.Sphere[3]);
            }
            if (bv.Region != null && bv.Region.Length >= 6 && _poisDegrees.Count == _poisEcefCloud.Count)
            {
                double west = RhinoMath.ToDegrees(bv.Region[0]), south = RhinoMath.ToDegrees(bv.Region[1]);
                double east = RhinoMath.ToDegrees(bv.Region[2]), north = RhinoMath.ToDegrees(bv.Region[3]);
                double best = double.MaxValue;
                for (int i = 0; i < _poisDegrees.Count; i++)
                {
                    var p = _poisDegrees[i];
                    // Move the POI to the nearest spot inside the region (longitude, latitude and height each kept
                    // within the region's range), then measure the straight line to it.
                    double lon = ClampLongitude(p.Lon, west, east);
                    double lat = Math.Min(Math.Max(p.Lat, south), north);
                    double h = Math.Min(Math.Max(p.H, bv.Region[4]), bv.Region[5]);
                    best = Math.Min(best, _poisEcefCloud[i].Location.DistanceTo(WgsToEcef(lon, lat, h)));
                }
                return best;
            }
            return 1.0; // unknown shape: treat as close, so it gets full detail
        }

        /// <summary>A longitude moved into west..east, or to the nearer edge. Handles ranges across the 180th meridian.</summary>
        private static double ClampLongitude(double lon, double west, double east)
        {
            bool inside = west <= east ? (lon >= west && lon <= east) : (lon >= west || lon <= east);
            if (inside) return lon;
            double Gap(double a, double b) { double g = Math.Abs(a - b) % 360; return g > 180 ? 360 - g : g; }
            return Gap(lon, west) <= Gap(lon, east) ? west : east;
        }

        /// <summary>Longitude/latitude (degrees) and height above the WGS84 ellipsoid to Earth-centered (ECEF) meters.</summary>
        private static Point3d WgsToEcef(double lonDeg, double latDeg, double h)
        {
            const double a = 6378137.0, e2 = 6.69437999014e-3; // WGS84 radius at the equator, and its eccentricity squared
            double lon = RhinoMath.ToRadians(lonDeg), lat = RhinoMath.ToRadians(latDeg);
            double sinLat = Math.Sin(lat), cosLat = Math.Cos(lat);
            double n = a / Math.Sqrt(1 - e2 * sinLat * sinLat); // radius of curvature at this latitude
            return new Point3d((n + h) * cosLat * Math.Cos(lon), (n + h) * cosLat * Math.Sin(lon), (n * (1 - e2) + h) * sinLat);
        }

        #region ECEF-First Intersection Tests
        
        /// <summary>True if a tile touches the boundary. When unsure it answers true: an extra tile is better than a hole.</summary>
        private bool IntersectsAoi(BoundingVolume bv)
        {
            if (bv == null) return false;
            
            // Handle different BV types, all staying in ECEF
            if (bv.Box != null && bv.Box.Length >= 12)
            {
                var bvBox = GetEcefBox(bv.Box);
                return IntersectsObbAoiEcefBox(bvBox);
            }
            if (bv.Sphere != null && bv.Sphere.Length >= 4)
            {
                return IntersectsSphereEcef(bv.Sphere);
            }
            if (bv.Region != null && bv.Region.Length >= 6)
            {
                return IntersectsRegionEcef(bv.Region);
            }
            
            return true; // Conservative fallback
        }

        /// <summary>
        /// Rhino Box from a 3D Tiles box: 12 numbers, the center followed by three arrows from the center to the
        /// middle of a side (so their lengths are half the box size).
        /// </summary>
        private Box GetEcefBox(double[] box)
        {
            Point3d center = new Point3d(box[0], box[1], box[2]);
            Vector3d xDir = new Vector3d(box[3], box[4], box[5]);
            Vector3d yDir = new Vector3d(box[6], box[7], box[8]);
            Vector3d zDir = new Vector3d(box[9], box[10], box[11]);

            Interval xInterval = new Interval(-xDir.Length, xDir.Length);
            Interval yInterval = new Interval(-yDir.Length, yDir.Length);
            Interval zInterval = new Interval(-zDir.Length, zDir.Length);

            Plane plane = new Plane(center, xDir, yDir);

            Box bbox = new Box(plane, xInterval, yInterval, zInterval);

            return bbox;
        }

        /// <summary>The boundary as a box in ECEF, made very tall so that terrain and buildings at any height count as inside.</summary>
        private Box GetAoiEcefBox(Point3d aoiEcefCenter, Point3d aoiEcefMin, Point3d aoiEcefMax)
        {
            var latLonHeightCenter = GeoUtils.EcefToWgs84Gdal(aoiEcefCenter);

            // Create plane for box
            var ecefPlaneXAxis = GeoUtils.Wgs84ToEcefGdal(latLonHeightCenter.lonDeg, latLonHeightCenter.latDeg + 1, latLonHeightCenter.h);
            var ecefPlaneYAxis = GeoUtils.Wgs84ToEcefGdal(latLonHeightCenter.lonDeg + 1, latLonHeightCenter.latDeg, latLonHeightCenter.h);
            var ecefPlane = new Plane(aoiEcefCenter, ecefPlaneXAxis, ecefPlaneYAxis);
            
            var ecefBox = new Box(ecefPlane, new List<Point3d>() { _aoiEcefMinExpanded, _aoiEcefMaxExpanded } );

            // Make the box 10,000 meters taller, up and down (Mt. Everest is 8,849 meters).
            // ECEF is always in meters, so this does not depend on the model units.
            // The box is flat but the Earth is round: for very large boundaries the ground in the middle bulges
            // above the box by about radius^2 / (2 x Earth radius), so add that (4 cm at 700 m, 8 km at 320 km).
            const double earthRadiusMeters = 6371000;
            double bulge = _aoiEcefRadiusExpanded * _aoiEcefRadiusExpanded / (2 * earthRadiusMeters);
            ecefBox.Inflate(0, 0, 10000 + bulge);

            return ecefBox;
        }
        /// <summary>
        /// True if two rotated boxes overlap, using the "separating axis" test: if the boxes can be seen apart
        /// from each other when looking along some direction, they do not touch.
        /// </summary>
        private bool IntersectsObbAoiEcefBox(Box obbBox)
        {
            // 1. Get the 3 primary axes for both boxes
            var axesA = new[] { _aoiEcefBox.Plane.XAxis, _aoiEcefBox.Plane.YAxis, _aoiEcefBox.Plane.ZAxis };
            var axesB = new[] { obbBox.Plane.XAxis, obbBox.Plane.YAxis, obbBox.Plane.ZAxis };

            // 2. Get the 8 corners for both boxes
            var cornersA = _aoiEcefBox.GetCorners();
            var cornersB = obbBox.GetCorners();

            // 3. Check all axes from Box A
            foreach (var axis in axesA)
            {
                if (IsSeparatingAxis(cornersA, cornersB, axis)) return false;
            }

            // 4. Check all axes from Box B
            foreach (var axis in axesB)
            {
                if (IsSeparatingAxis(cornersA, cornersB, axis)) return false;
            }

            // Note: A full 3D SAT (separating axis test) implementation for boxes also requires checking
            // 9 cross-product axes for edge-edge collisions, but the above 6
            // are often sufficient for simple checks or as a quick-exit broad-phase test.

            // If no separating axis was found, they are NOT disjoint (they overlap)
            return true;


            /*
            // Full 3D SAT implementation for OBB-OBB intersection
            // --- Phase 1 & 2: Check the 6 primary axes ---
            foreach (var axis in axesA.Concat(axesB)) // Concat axes from both boxes
            {
                // Must ensure axis is valid and normalized before use
                if (axis.SquareLength < 1e-6) continue;
                axis.Unitize();
                if (IsSeparatingAxis(cornersA, cornersB, axis)) return false;
            }

            // --- Phase 3: Check the 9 cross-product axes (edge-edge checks) ---
            foreach (var axisA in axesA)
            {
                foreach (var axisB in axesB)
                {
                    // Calculate the cross product of two edge directions
                    Vector3d edgeCrossAxis = Vector3d.CrossProduct(axisA, axisB);

                    // If axes are parallel or nearly parallel, the cross product is near zero, skip it
                    if (edgeCrossAxis.SquareLength < 1e-6) continue;

                    edgeCrossAxis.Unitize();

                    if (IsSeparatingAxis(cornersA, cornersB, edgeCrossAxis)) return false;
                }
            }

            // If we passed all 15 tests, no separating axis was found, so they are not disjoint (they overlap)
            return true;
            */
        }

        // Helper function to project points onto an axis and check for a gap
        private static bool IsSeparatingAxis(Point3d[] cornersA, Point3d[] cornersB, Vector3d axis)
        {
            double minA = double.MaxValue, maxA = double.MinValue;
            double minB = double.MaxValue, maxB = double.MinValue;

            foreach (var p in cornersA)
            {
                // Projection is the dot product
                double projection = (Vector3d) p * axis;
                minA = Math.Min(minA, projection);
                maxA = Math.Max(maxA, projection);
            }

            foreach (var p in cornersB)
            {
                double projection = (Vector3d) p * axis;
                minB = Math.Min(minB, projection);
                maxB = Math.Max(maxB, projection);
            }

            // Check if the 1D intervals [minA, maxA] and [minB, maxB] have a gap
            // If MaxA < MinB or MaxB < MinA, there is a gap (they are disjoint along this axis)
            return maxA < minB || maxB < minA;
        }

        /// <summary>Sphere against a sphere around the boundary: they touch if the centers are closer than the two radii together.</summary>
        private bool IntersectsSphereEcef(double[] sphere)
        {
            if (sphere.Length < 4) return false;
            var sphereCenter = new Point3d(sphere[0], sphere[1], sphere[2]);
            double sphereRadius = sphere[3];
            double dist = sphereCenter.DistanceTo(_aoiEcefCenter);
            return dist <= _aoiEcefRadiusExpanded + sphereRadius;
        }

        /// <summary>
        /// Region = a west/south/east/north rectangle (in radians) with a height range. Compared with the boundary's
        /// longitude/latitude rectangle; heights are not checked. (Converting a region to a box only works for small
        /// regions: Cesium OSM Buildings starts with a region covering the whole Earth.)
        /// </summary>
        private bool IntersectsRegionEcef(double[] region)
        {
            if (region.Length < 6) return false;
            double west = RhinoMath.ToDegrees(region[0]);
            double south = RhinoMath.ToDegrees(region[1]);
            double east = RhinoMath.ToDegrees(region[2]);
            double north = RhinoMath.ToDegrees(region[3]);
            if (_hasAoiDegrees)
            {
                if (north < _aoiSouth || south > _aoiNorth) return false;
                if (west <= east) return !(east < _aoiWest || west > _aoiEast);
                // The region crosses the 180th meridian: it is two rectangles, west..180 and -180..east.
                return _aoiEast >= west || _aoiWest <= east;
            }
            double minHeight = region[4];
            double maxHeight = region[5];

            // Create an ECEF Box from west, south, east, north, minHeight and maxHeight
            var minPoint = Wgs84ToEcef(west, south, minHeight);
            var maxPoint = Wgs84ToEcef(east, north, maxHeight);
            var regionEcefCenter = new Point3d(
                (minPoint.X + maxPoint.X) / 2,
                (minPoint.Y + maxPoint.Y) / 2,
                (minPoint.Z + maxPoint.Z) / 2);
            var regionEcefPlane = new Plane(regionEcefCenter,
                Wgs84ToEcef(west, south + 1, minHeight),
                Wgs84ToEcef(west + 1, south, minHeight));
            var regionEcefBox = new Box(regionEcefPlane,
                new Interval(-Math.Abs(maxPoint.X - minPoint.X) / 2, Math.Abs(maxPoint.X - minPoint.X) / 2),
                new Interval(-Math.Abs(maxPoint.Y - minPoint.Y) / 2, Math.Abs(maxPoint.Y - minPoint.Y) / 2),
                new Interval(-Math.Abs(maxPoint.Z - minPoint.Z) / 2, Math.Abs(maxPoint.Z - minPoint.Z) / 2));

            return IntersectsObbAoiEcefBox(regionEcefBox);
        }

        #endregion

        #region Helpers
        private static bool IsJsonUri(string uri)
        {
            try { var u = StripQuery(uri); if (u.StartsWith("http", System.StringComparison.OrdinalIgnoreCase)) u = new System.Uri(u).AbsolutePath; return u.EndsWith(".json", System.StringComparison.OrdinalIgnoreCase); }
            catch { return uri.IndexOf(".json", System.StringComparison.OrdinalIgnoreCase) >= 0; }
        }
        /// <summary>True for a tile with a mesh: .glb (Google), or .b3dm, the older format many Cesium ion tilesets use.</summary>
        private static bool IsGlbUri(string uri)
        {
            try
            {
                var u = StripQuery(uri); if (u.StartsWith("http", System.StringComparison.OrdinalIgnoreCase)) u = new System.Uri(u).AbsolutePath;
                return u.EndsWith(".glb", System.StringComparison.OrdinalIgnoreCase) || u.EndsWith(".b3dm", System.StringComparison.OrdinalIgnoreCase);
            }
            catch { return uri.IndexOf(".glb", System.StringComparison.OrdinalIgnoreCase) >= 0 || uri.IndexOf(".b3dm", System.StringComparison.OrdinalIgnoreCase) >= 0; }
        }
        private static string StripQuery(string uri) { int q = uri.IndexOf('?'); return q >= 0 ? uri.Substring(0, q) : uri; }

        /// <summary>Approximate width and height of a "region" in meters. False for other bounding volumes.</summary>
        private bool TryRegionSizeMeters(BoundingVolume bv, out double widthM, out double heightM)
        {
            widthM = heightM = 0;
            if (bv?.Region == null || bv.Region.Length < 4) return false;
            double west = RhinoMath.ToDegrees(bv.Region[0]);
            double south = RhinoMath.ToDegrees(bv.Region[1]);
            double east = RhinoMath.ToDegrees(bv.Region[2]);
            double north = RhinoMath.ToDegrees(bv.Region[3]);
            double midLatRad = RhinoMath.ToRadians((south + north) * 0.5);
            // One degree of latitude is ~111 km everywhere; a degree of longitude shrinks toward the poles (hence the cosine).
            const double metersPerDegLat = 111320.0;
            double metersPerDegLon = metersPerDegLat * Math.Cos(midLatRad);
            double dLon = Math.Max(0, east - west);
            double dLat = Math.Max(0, north - south);
            widthM = dLon * metersPerDegLon;
            heightM = dLat * metersPerDegLat;
            return true;
        }
        #endregion
    }
}