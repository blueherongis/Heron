// Google 3D Tiles AOI Async component: same result as Google3DTilesAoi, but loading in the background.
// The steps it uses are in Utilities/Google3DTiles; start with TilesetModels.cs for an overview.
// It helps to read Google3DTilesAoi.cs first: it does the same work without the background parts.
//
// How a job runs:
//   SolveInstance   checks the inputs. Same inputs as the running job: output what is there so far.
//                   New inputs: cancel the old job, start a new one and return at once.
//   RunJob          (background) gets the root, walks the tile tree, and downloads and reads each tile
//                   as soon as the walker finds it.
//   StartPipeline   starts one background thread that moves the meshes to model coordinates, and a timer.
//   UiTick          (UI thread, 4 times a second) does a little of the work that must happen on the UI
//                   thread, then refreshes what is shown.
//   CompleteJob     (UI thread, in the last solve) sets the final outputs and writes the manifest.
//
// Words used below:
//   UI thread          the thread that runs Rhino's interface. If it is busy, Rhino freezes, so it gets little to do.
//   job key            text made of all inputs. A different key means the inputs changed.
//   CancellationToken  a "please stop" flag that the background work checks regularly.
//   coarse tiles       low-detail tiles drawn first, then swapped for the detailed ones.
//   carry tiles        tiles from before, kept visible while new ones load.
//
// Several boundaries (a list or a tree): one job loads them all. Each boundary has its own walker (they plan in
// parallel), a tile that several boundaries need is downloaded and read once, and when the job is complete each
// boundary's meshes go to its own branch of the outputs. Each boundary also keeps its own manifest.

using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;
using System.Security.Cryptography;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Heron.Utilities.Google3DTiles;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using SysEnv = System.Environment;
using MemTile = Heron.Utilities.Google3DTiles.CachedTile;
using GH_IO.Serialization;
using Rhino.Input; // For RhinoGet
using Rhino.Commands; // For Result
using Newtonsoft.Json; // Manifest serialization
using OSGeo.OSR;
using System.Threading;
using System.Threading.Tasks;

namespace Heron
{
    /// <summary>
    /// Async version of Google3DTilesAoi. Root fetch, traversal and GLB downloads run on a
    /// background task (several GLBs at once) so the canvas stays responsive; changing inputs or setting
    /// Run=false cancels the job. Tiles are read on the download threads and appear as they arrive; when all are in, a
    /// last solve sets the final outputs.
    /// Shares GoogleTilesApi / TilesetWalker / TileImporter (and their caches) with the regular component.
    /// </summary>
    public class Google3DTilesAoiAsync : HeronComponent, IGH_BakeAwareObject, IUsesHeronSrs
    {
        // ---- Async job state (UI thread owns these fields unless noted) ----
        private const int MaxConcurrentDownloads = 5;
        private const int ImportBatchSize = 8; // not used any more: tiles are imported one by one (see UiTick)

        /// <summary>What RunJob hands back when all downloads are finished.</summary>
        private sealed class JobResult
        {
            public List<string> Info = new List<string>();
            public List<TileDownloadResult> Tiles = new List<TileDownloadResult>();
            public long TotalBytes;
            public int SkippedForCap;
            public int Planned;
            public Exception Error;
            public List<List<TileDownloadResult>> PerAoi = new List<List<TileDownloadResult>>(); // the tiles of each boundary
        }

        /// <summary>The inputs of a job, copied when it starts so later input changes cannot affect it.</summary>
        private sealed class JobContext
        {
            public string Key;
            public string ApiKey;
            public string CacheFolder;
            public List<AoiJob> Aois;          // the boundaries
            public BoundingBox AllBounds;      // all of them together
            public int MaxLod;
            public long CapBytes;
            public double MaxSizeGb;
        }

        /// <summary>One boundary of a job: where its outputs go, and what identifies it in the cache.</summary>
        private sealed class AoiJob
        {
            public GH_Path Path;               // its branch in the outputs
            public Polyline Aoi;               // its bounding rectangle, model coordinates
            public BoundingBox Bounds;
            public string BoundaryHash, WgsHash, ManifestPath;
            public double MinLon, MinLat, MaxLon, MaxLat;
        }

        /// <summary>What one boundary's branch of the outputs gets.</summary>
        protected sealed class AoiOutput
        {
            public GH_Path Path;
            public BoundingBox Bounds = BoundingBox.Empty;
            public List<string> Files = new List<string>();
            public List<Mesh> Meshes = new List<Mesh>();
            public List<object> Mats = new List<object>();
        }

        // Set in each solve: the first boundary's branch (where tiles go while loading) and all boundaries' box.
        private GH_Path _firstPath = new GH_Path(0);
        private BoundingBox _allBounds = BoundingBox.Empty;

        private string _jobKey;                    // inputs of the running/finished job
        private JobContext _jobContext;
        private CancellationTokenSource _jobCts;
        private volatile JobResult _jobResult;     // set by the background task when it finishes
        private int _jobDone, _jobTotal;           // progress, written by background threads (Interlocked)
        private volatile string _jobPhase = "";    // e.g. "Planning", "Downloading"
        private DateTime _lastProgressPaint = DateTime.MinValue;

        // ---- Progressive loading ----
        // Download threads read each GLB (GlbReader) and queue it. A UI tick (~4 per second, never more than one
        // queued) passes queued tiles to ONE background thread that converts them to model coordinates, and
        // collects the finished meshes. Tiles GlbReader cannot read are imported by Rhino in the tick, within a
        // small time budget.
        private const int ConcurrentChildFetches = 4;      // child tileset JSON fetched in parallel while planning
        private const int UiTickMs = 250;                  // progress + import tick
        private const int UiImportBudgetMs = 40;           // max UI-thread import time per tick
        private const int OutputRefreshMs = 3000;          // outputs mode: at most one progressive solve per 3 s
        private const int PreviewRefreshMs = 1000;         // preview mode: at most one redraw per second
        private bool showTilesInOutputsWhileLoading = true; // right-click option, persisted

        /// <summary>A tile whose meshes are in model coordinates, on its way back to the UI thread.</summary>
        private sealed class OrientedTile
        {
            public string File;
            public List<Mesh> Meshes = new List<Mesh>();
            public List<Grasshopper.Kernel.Types.GH_Material> Materials = new List<Grasshopper.Kernel.Types.GH_Material>();
            public string Copyright;
            public List<string> Notes = new List<string>();
            public string Group;
            public bool IsCoarse;
            public List<string> TexturePaths;
        }

        // ---- Coarse-to-fine ----
        // While loading, a few low-detail ancestor tiles (CoarseLevelsUp levels above the requested LOD) are drawn
        // in the preview. Each is swapped for its detailed tiles once all of them (within the AOI) are loaded.
        // Coarse tiles never go to the outputs; they are cached on disk and in memory like any tile.
        private const int CoarseLevelsUp = 2;

        /// <summary>One coarse tile and the count of detailed tiles that will replace it.</summary>
        private sealed class CoarseGroup
        {
            public int Planned, Settled, Dropped;   // detailed tiles: planned / download finished / failed or skipped (download threads)
            public volatile bool PlanComplete;      // the walker has finished this coarse tile's subtree
            public MemTile Coarse;                  // UI thread
            public int Loaded;                      // UI thread: detailed tiles imported or re-used
            public bool Swapped;                    // UI thread: detailed tiles complete
            public bool SwappedShown;               // UI thread: swap applied to the display
            public bool CoarseDrawn;                // UI thread: the coarse tile is currently drawn
        }

        /// <summary>Everything belonging to one job's progressive pipeline (replaced per job).</summary>
        private sealed class Pipeline
        {
            public CancellationToken Token;
            public int Lod = -1;
            // "Concurrent" and "Blocking" collections can be used by several threads at once. They are how
            // tiles are handed from one thread to the next: Downloaded -> ToOrient -> Oriented.
            public System.Collections.Concurrent.ConcurrentQueue<TileDownloadResult> Downloaded = new System.Collections.Concurrent.ConcurrentQueue<TileDownloadResult>();
            public System.Collections.Concurrent.ConcurrentQueue<TileDownloadResult> CoarseDownloaded = new System.Collections.Concurrent.ConcurrentQueue<TileDownloadResult>();
            public System.Collections.Concurrent.ConcurrentDictionary<string, CoarseGroup> Groups = new System.Collections.Concurrent.ConcurrentDictionary<string, CoarseGroup>(StringComparer.OrdinalIgnoreCase);
            public bool CoarseChanged;
            public DateTime LastCoarseRedraw = DateTime.MinValue;
            public int CoarseImported, CoarseReused;
            public int ManagedTiles, FallbackTiles; public long ParseMs, MaterialMs; public string FirstFallbackReason;
            public HashSet<string> CoarseFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public System.Collections.Concurrent.BlockingCollection<TileImportSession.RawTile> ToOrient = new System.Collections.Concurrent.BlockingCollection<TileImportSession.RawTile>();
            public System.Collections.Concurrent.ConcurrentQueue<OrientedTile> Oriented = new System.Collections.Concurrent.ConcurrentQueue<OrientedTile>();
            public TileImportSession Session = new TileImportSession(); // UI thread only
            public TileOrienter Orienter;                                // orient thread only
            public Task OrientWorker;
            public Timer UiTimer;
            public int TickQueued;           // 0/1
            public int InFlight;             // imported on UI, not yet collected back from the orient thread
            public volatile JobResult DownloadResult; // set when downloads are finished
            public DateTime LastRefresh = DateTime.UtcNow;
            public bool NewSinceRefresh;
            public bool MemOnlySinceRefresh = true;     // everything new since the last refresh came from memory (cheap)
            public string LastMessage;
            public DateTime LastMessageAt = DateTime.MinValue;
            // Instrumentation
            public long UiImportMs, OrientMs, MaxTickMs;
            public int Ticks, Imported, ProgressSolves, PreviewRedraws, MessageRepaints;
        }
        private Pipeline _pipe;

        // ---- In-memory tile cache: imported + oriented meshes, kept across jobs (UI thread only) ----
        // Keyed by the GLB cache file path, which is already named from the stable tile identity.
        // Panning the AOI re-uses every tile still in the plan; only new edge tiles are imported.
        // Shared with the other Google 3D Tiles components (TileMemoryCache, UI thread only; Keys readable anywhere)
        private static Dictionary<string, MemTile> _memTiles => TileMemoryCache.Tiles;
        private static System.Collections.Concurrent.ConcurrentDictionary<string, byte> _memKeys => TileMemoryCache.Keys;
        private static long _memUseClock { get => TileMemoryCache.UseClock; set => TileMemoryCache.UseClock = value; }
        private int _reusedThisJob, _importedThisJob, _missedThisJob;
        private int _lastJobLod = -1;      // LOD of the previous job (for Info)

        // ---- What is shown (outputs / preview) ----
        // While a new job loads, tiles from the previous display (and any in-memory tile over the new AOI)
        // stay visible as "carry" tiles, so panning never blanks the view. Dropped when the new plan completes.
        private List<string> _shownFiles = new List<string>();   // tiles in the last outputs
        private List<string> _carryFiles = new List<string>();   // shown from memory while the job loads
        private readonly List<string> _dispFiles = new List<string>();
        private readonly List<Mesh> _dispMeshes = new List<Mesh>();
        private readonly List<Grasshopper.Kernel.Types.GH_Material> _dispMats = new List<Grasshopper.Kernel.Types.GH_Material>();
        private BoundingBox _dispBox = BoundingBox.Empty;

        // Per-tile ranges in _accMeshes/_accMats, so tiles waiting for their coarse swap can be hidden
        private sealed class AccRange { public string File; public int MeshStart, MeshCount, MatStart, MatCount; public string Group; public BoundingBox Box; }
        private readonly List<AccRange> _accRanges = new List<AccRange>();
        private readonly List<Mesh> _coarseMeshes = new List<Mesh>();
        private readonly List<Grasshopper.Kernel.Types.GH_Material> _coarseMats = new List<Grasshopper.Kernel.Types.GH_Material>();
        private BoundingBox _coarseBox = BoundingBox.Empty;
        private readonly List<Point3d> _dispCenters = new List<Point3d>();

        // Accumulated results for the current job (UI thread only)
        private readonly List<Mesh> _accMeshes = new List<Mesh>();
        private readonly List<Grasshopper.Kernel.Types.GH_Material> _accMats = new List<Grasshopper.Kernel.Types.GH_Material>();
        private readonly List<string> _accFiles = new List<string>();
        private readonly HashSet<string> _accCopyrights = new HashSet<string>();
        private readonly List<string> _accNotes = new List<string>();
        private BoundingBox _accBox = BoundingBox.Empty;

        // Component options (right-click menu)
        private bool clearCacheOption = false;
        private double maxSizeGbOption = 1.0; // soft cap in GB

        private const string ManifestPrefix = "manifest_"; // manifest_{hash}.json

        public Google3DTilesAoiAsync()
          : base("Google 3D Tiles AOI Async",
                 "G3DTilesAOIAsync",
                 "Like Google 3D Tiles AOI, but downloads in the background so the canvas stays responsive; tiles appear as they load. " +
                 "Takes one or more boundaries (a list or tree): tiles they share load once, and each boundary's meshes get their own branch. Right-click > \"Show tiles in outputs while loading\" controls whether outputs update as tiles arrive (on) or only once loading is complete (off; tiles are previewed meanwhile). " +
                 "Download + cache Google Photorealistic 3D Tiles for a boundary (Area of Interest) and import as meshes aligned to EarthAnchorPoint.",
                 "GIS API")
        { }

        /// <summary>For variants (POI Async) that reuse the whole async pipeline.</summary>
        protected Google3DTilesAoiAsync(string name, string nickname, string description)
          : base(name, nickname, description, "GIS API")
        { }

        // ---- Hooks for variants (defaults = AOI behaviour) ----
        /// <summary>Walk the tileset in POI / screen-space-error mode (PlanDownloads usePoi).</summary>
        protected virtual bool PoiMode => false;
        protected virtual int InBoundary => 0;
        protected virtual int InZoom => 1;
        protected virtual int InFolder => 2;
        protected virtual int InKey => 3;
        protected virtual int InRun => 4;
        /// <summary>Read variant-specific inputs. Returns a string that identifies them (part of the job key and manifest name), or null with error set.</summary>
        protected virtual string ReadExtraInputs(IGH_DataAccess da, out string error) { error = null; return ""; }
        /// <summary>Build the walker (UI thread).</summary>
        protected virtual TilesetWalker CreateWalker(GoogleTilesApi api, Polyline aoi, int maxLod) => new TilesetWalker(api, aoi, maxLod);
        /// <summary>Where the tiles come from. Cesium 3D Tiles uses Cesium ion instead of Google.</summary>
        protected virtual GoogleTilesApi CreateApi(string apiKey, string cacheFolder) => new GoogleTilesApi(apiKey, cacheFolder);
        /// <summary>Environment variable read when the key input is empty, and what the key is called in messages.</summary>
        protected virtual string KeyVariable => "HERONGOOGLEAPIKEY";
        /// <summary>Subfolder of the Heron cache for this component's tiles (Cesium uses its own).</summary>
        protected virtual string CacheService => "Google3DTiles";
        protected virtual string KeyName => "API Key";
        /// <summary>
        /// Attribution for the finished tiles, from the copyright text found in them. Google: that text, which must be
        /// shown with the Google Maps logo.
        /// </summary>
        protected virtual string MakeAttribution(HashSet<string> copyrights, List<string> info)
        {
            if (copyrights.Count > 0)
            {
                var attribution = string.Join("; ", copyrights);
                info.Add($"Attribution extracted from {copyrights.Count} GLB file(s): " + attribution);
                info.Add("IMPORTANT: Display the Google Maps logo with this attribution text.");
                info.Add("See: https://developers.google.com/maps/documentation/tile/policies#logo");
                return attribution;
            }
            info.Add("No copyright found in GLB files; using default: © Google");
            return "© Google";
        }
        /// <summary>
        /// False for a mesh to leave out of a boundary's outputs and the preview. aoiBounds is that boundary's box in
        /// model coordinates. Google: every mesh is kept.
        /// </summary>
        protected virtual bool KeepMesh(Mesh mesh, BoundingBox aoiBounds) => true;
        /// <summary>Outputs after Attribution (index 5 on), from each boundary's meshes. Google: the logo.</summary>
        protected virtual void SetExtraOutputs(IGH_DataAccess da, List<AoiOutput> outputs)
        {
            // TODO: Replace with actual Google Maps logo from resources once added
            // Download from: https://developers.google.com/maps/documentation/tile/policies#logo
            var logo = CreateGoogleMapsLogoPlaceholder();
            da.SetData(5, new Grasshopper.Kernel.Types.GH_ObjectWrapper(logo));
        }

        public override Grasshopper.Kernel.GH_Exposure Exposure
        {
            get { return GH_Exposure.quarternary; }
        }

        protected override System.Drawing.Bitmap Icon => Properties.Resources.shp;
        public override Guid ComponentGuid => new Guid("CCA0BA27-EE85-4B38-BA67-C2909C4D4A7A");

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            string defaultCacheFolder = HeronCache.Root; // see HeronCache.cs

            p.AddCurveParameter("Boundary", "B", "Boundary (planar) in model coordinates (use Heron to place by lat/lon).  " +
                "Several boundaries (a list or tree) load together, and each gets its own branch in the outputs.", GH_ParamAccess.tree);
            p.AddIntegerParameter("Level of Detail", "LOD", "Maximum Level of Detail (LOD). 0 to 20, 20 = max.", GH_ParamAccess.item, 4);
            p.AddTextParameter("Cache Folder", "Fp", "Parent folder for downloaded tiles; they go in its Google3DTiles subfolder.  Default: HeronCache in the system temp folder.", GH_ParamAccess.item, defaultCacheFolder);
            p.AddTextParameter("API Key", "K", "Google Maps Platform API key. Or set an Environment Variable 'HERONGOOGLEAPIKEY' with your key as the string.", GH_ParamAccess.item, "");
            p.AddBooleanParameter("Run", "R", "If true, run and Download. If false, do nothing.", GH_ParamAccess.item, false);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("Info", "I", "Status messages / diagnostics.", GH_ParamAccess.list);
            p.AddTextParameter("Files", "F", "Tile .glb files used (cache paths).", GH_ParamAccess.list);
            p.AddMeshParameter("Meshes", "M", "Imported meshes, oriented to EarthAnchorPoint.", GH_ParamAccess.list);
            p.AddGenericParameter("Materials", "Mat", "Materials for each tile.", GH_ParamAccess.list);
            p.AddTextParameter("Attribution", "A", "Google copyright/attribution text from tileset. Display this with the Google Maps logo.", GH_ParamAccess.item);
            p.AddGenericParameter("Google Logo", "Logo", "Google Maps logo bitmap. Must be displayed with attribution per Google's policy.", GH_ParamAccess.item);
        }

        // Context menu for options
        protected override void AppendAdditionalComponentMenuItems(System.Windows.Forms.ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            Menu_AppendSeparator(menu);

            Menu_AppendItem(menu,
                "Show tiles in outputs while loading",
                (s, e) => { showTilesInOutputsWhileLoading = !showTilesInOutputsWhileLoading; ExpirePreview(true); },
                true,
                showTilesInOutputsWhileLoading);

            Menu_AppendItem(menu,
                $"Clear Cache Before Download: {(clearCacheOption ? "On" : "Off")}",
                (s, e) => { clearCacheOption = !clearCacheOption; ExpireSolution(true); },
                true,
                clearCacheOption);

            var maxSizeRoot = Menu_AppendItem(menu, $"Max Size (GB): {maxSizeGbOption:0.##}");
            double[] presets = { 0.25, 0.5, 1, 2, 4, 8 };
            foreach (var preset in presets)
            {
                Menu_AppendItem(maxSizeRoot.DropDown,
                    preset.ToString("0.##"),
                    (s, e) => { maxSizeGbOption = preset; ExpireSolution(true); },
                    true,
                    Math.Abs(maxSizeGbOption - preset) < 1e-6);
            }
            Menu_AppendItem(maxSizeRoot.DropDown, "Custom...", (s, e) =>
            {
                double current = maxSizeGbOption;
                var rc = RhinoGet.GetNumber("Enter max size in GB", false, ref current, 0.01, 2048.0);
                if (rc == Result.Success)
                {
                    maxSizeGbOption = current;
                    ExpireSolution(true);
                }
            });
        }

        public override bool Write(GH_IWriter writer)
        {
            writer.SetBoolean("ClearCacheOption", clearCacheOption);
            writer.SetDouble("MaxSizeGbOption", maxSizeGbOption);
            writer.SetBoolean("ShowTilesInOutputsWhileLoading", showTilesInOutputsWhileLoading);
            return base.Write(writer);
        }

        public override bool Read(GH_IReader reader)
        {
            if (reader.ItemExists("ClearCacheOption")) clearCacheOption = reader.GetBoolean("ClearCacheOption");
            if (reader.ItemExists("MaxSizeGbOption")) maxSizeGbOption = reader.GetDouble("MaxSizeGbOption");
            if (reader.ItemExists("ShowTilesInOutputsWhileLoading")) showTilesInOutputsWhileLoading = reader.GetBoolean("ShowTilesInOutputsWhileLoading");
            return base.Read(reader);
        }

        protected override void SolveInstance(IGH_DataAccess da)
        {
            var doc = RhinoDoc.ActiveDoc;
            double modelTol = doc != null ? doc.ModelAbsoluteTolerance : 0.01;

            // Set up GDAL/OGR
            if (!Heron.GdalConfiguration.Configure(this)) return;

            // Set up the coordinate conversions for this solve (see GeoUtils.cs).
            // Make sure global HeronSRS is being used.
            GeoUtils.SetSpatialReferences();

            // Meshes in memory are in model coordinates: drop them if the geolocation setup changed.
            if (TileMemoryCache.EnsureSignature())
            {
                _shownFiles.Clear(); _carryFiles.Clear();
            }

            int maxLod = 4;
            string cacheFolder = null;
            string apiKey = null;
            bool download = false;

            // All boundaries are handled together, in this one solve, by one job. Grasshopper only calls SolveInstance
            // again when another input has several values (several LODs, for example); only the first value is used.
            if (da.Iteration > 0)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Only the first value of each input other than Boundary is used.");
                return;
            }

            // Inputs: 0 Boundary, 1 Level of Detail, 2 Cache Folder, 3 API Key, 4 Run ("download" in the code).
            // POI Async has them in other positions, hence InBoundary etc.
            // Boundary is read as a tree: one or more curves, in one or more branches.
            _firstPath = new GH_Path(0); _allBounds = BoundingBox.Empty;
            if (!da.GetDataTree(InBoundary, out GH_Structure<GH_Curve> boundaryTree) || boundaryTree == null || boundaryTree.DataCount == 0)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Boundary is required.");
                SetOutputs(da, new List<string> { "Error: Boundary is required." }, new List<string>(), new List<Rhino.Geometry.Mesh>(), new List<object>(), string.Empty);
                return;
            }

            da.GetData(InZoom, ref maxLod);
            da.GetData(InFolder, ref cacheFolder);
            if (!da.GetData(InKey, ref apiKey) || string.IsNullOrWhiteSpace(apiKey))
            {
                var envKey = HeronHttp.EnvironmentValue(KeyVariable); // also finds a key saved after Rhino started (Windows)
                if (envKey is string && !string.IsNullOrWhiteSpace(envKey))
                {
                    apiKey = envKey;
                }
                else
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Error, KeyName + " is required.");
                    SetOutputs(da, new List<string> { "Error: " + KeyName + " is required." }, new List<string>(), new List<Rhino.Geometry.Mesh>(), new List<object>(), string.Empty);
                    return;
                }
            }
            da.GetData(InRun, ref download);

            string extraKey = ReadExtraInputs(da, out var extraError);
            if (extraKey == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, extraError ?? "Invalid input.");
                SetOutputs(da, new List<string> { "Error: " + (extraError ?? "Invalid input.") }, new List<string>(), new List<Rhino.Geometry.Mesh>(), new List<object>(), string.Empty);
                return;
            }

            if (maxLod < 0)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Max LOD must be >= 0.");
                SetOutputs(da, new List<string> { "Error: Max LOD must be >= 0." }, new List<string>(), new List<Rhino.Geometry.Mesh>(), new List<object>(), string.Empty);
                return;
            }
            // The tiles go in a subfolder of the shared Heron cache, or of the folder given (see HeronCache.cs).
            cacheFolder = HeronCache.Folder(cacheFolder, CacheService, out string cacheWarning);
            if (cacheWarning != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, cacheWarning);
            if (maxSizeGbOption < 0.0)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Max Size (GB) option must be >= 0.");
                SetOutputs(da, new List<string> { "Error: Max Size (GB) option must be >= 0." }, new List<string>(), new List<Rhino.Geometry.Mesh>(), new List<object>(), string.Empty);
                return;
            }

            if (!Directory.Exists(cacheFolder)) Directory.CreateDirectory(cacheFolder);

            // ---- One AoiJob per boundary ----
            // Each boundary's outputs go in its branch. When a branch holds several boundaries, each gets a branch of
            // its own below it ({0;0}, {0;1}, ...), the way Grasshopper splits a list given to an item input.
            var aois = new List<AoiJob>();
            foreach (var path in boundaryTree.Paths)
            {
                var branch = boundaryTree.get_Branch(path);
                for (int bi = 0; bi < branch.Count; bi++)
                {
                    var outPath = branch.Count > 1 ? path.AppendElement(bi) : path;
                    var a = MakeAoi((branch[bi] as GH_Curve)?.Value, outPath, maxLod, extraKey, cacheFolder, modelTol, out string why);
                    if (a == null)
                    {
                        // A bad boundary is reported and left out; the others still load.
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Boundary " + outPath + ": " + why);
                        continue;
                    }
                    aois.Add(a);
                }
            }
            if (aois.Count == 0)
            {
                SetOutputs(da, new List<string> { "Error: no usable boundary." }, new List<string>(), new List<Rhino.Geometry.Mesh>(), new List<object>(), string.Empty);
                return;
            }
            _firstPath = aois[0].Path;
            foreach (var a in aois) _allBounds.Union(a.Bounds);

            // Cache clearing option
            if (download && clearCacheOption)
            {
                try
                {
                    Message = "Clearing cache...";
                    Grasshopper.Instances.RedrawCanvas();
                    
                    // Delete cached child tilesets (and their .meta files)
                    var tilesetDir = Path.Combine(cacheFolder, GoogleTilesApi.ChildTilesetFolderName);
                    if (Directory.Exists(tilesetDir))
                    {
                        foreach (var f in Directory.EnumerateFiles(tilesetDir))
                        {
                            try { File.Delete(f); } catch { }
                        }
                    }
                    // Delete tile files (and their .meta files)
                    foreach (var f in Directory.EnumerateFiles(cacheFolder, "*.glb.meta"))
                    {
                        try { File.Delete(f); } catch { }
                    }
                    // Feature properties (Cesium ion tiles)
                    foreach (var f in Directory.EnumerateFiles(cacheFolder, "*.glb.props.json"))
                    {
                        try { File.Delete(f); } catch { }
                    }
                    foreach (var f in Directory.EnumerateFiles(cacheFolder, "*.glb")) 
                    { 
                        try { File.Delete(f); } catch { } 
                    }
                    
                    // Delete manifest files
                    foreach (var mf in Directory.EnumerateFiles(cacheFolder, ManifestPrefix + "*.json")) 
                    { 
                        try { File.Delete(mf); } catch { } 
                    }
                    
                    // Delete the metadata file that older versions of Heron wrote
                    var metadataFile = Path.Combine(cacheFolder, "tiles_cache_metadata.json");
                    if (File.Exists(metadataFile))
                    {
                        try { File.Delete(metadataFile); } catch { }
                    }
                }
                catch (Exception ex)
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Failed to clear cache: " + ex.Message);
                }
                finally
                {
                    // One-shot: clear once, then turn the option off so later solves (and reopened files) don't wipe the cache again.
                    clearCacheOption = false;
                }
            }
            else if (!download && clearCacheOption)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Clear Cache option ignored because Download is false.");
            }

            var activeDoc = RhinoDoc.ActiveDoc;
            if (activeDoc == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "No active Rhino document.");
                SetOutputs(da, new List<string> { "Error: No active Rhino document." }, new List<string>(), new List<Rhino.Geometry.Mesh>(), new List<object>(), string.Empty);
                return;
            }
            var eap = activeDoc.EarthAnchorPoint;
            if (eap == null || !eap.EarthLocationIsSet())
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "EarthAnchorPoint not set.");
                SetOutputs(da, new List<string> { "Error: EarthAnchorPoint not set." }, new List<string>(), new List<Rhino.Geometry.Mesh>(), new List<object>(), string.Empty);
                return;
            }

            var info = new List<string>();
            if (aois.Count > 1) info.Add(string.Format("Boundaries: {0}, in one job; tiles they share are loaded once.", aois.Count));

            // ---- Async: is there already a job for these exact inputs? ----
            // The job key holds every boundary (and its branch), so adding, removing or moving one starts a new job.
            string jobKey = BuildJobKey(HashText(string.Join(";", aois.Select(a => a.Path + "=" + a.BoundaryHash))),
                HashText(string.Join(";", aois.Select(a => a.WgsHash))), maxLod, cacheFolder, apiKey, maxSizeGbOption) + "|" + extraKey;
            // Case 1: the job for these inputs has finished.
            if (download && _jobKey == jobKey && _jobResult != null)
            {
                CompleteJob(da, info);
                return;
            }
            // Case 2: it is still running.
            if (download && _jobKey == jobKey && _jobCts != null && !_jobCts.IsCancellationRequested)
            {
                // Same inputs, job still running (progressive update or unrelated re-solve):
                // output what has been loaded so far. No importing here; never starts or cancels the job.
                // While loading, the tiles of all boundaries are in the first boundary's branch; they are sorted
                // into one branch per boundary when the job is complete.
                info.Add("Background download in progress...");
                info.Add(string.Format("Tiles loaded so far: {0} files, {1} meshes", _accFiles.Count, _accMeshes.Count));
                Message = ProgressMessage();
                if (showTilesInOutputsWhileLoading)
                    SetOutputs(da, info, new List<string>(_dispFiles), new List<Mesh>(_dispMeshes), _dispMats.Cast<object>().ToList(), string.Empty);
                else
                    SetOutputs(da, info, new List<string>(), new List<Mesh>(), new List<object>(), string.Empty); // drawn by preview only
                return;
            }
            // Case 3: inputs changed (or Run=false): stop any running job, and say why.
            if (_jobKey != null)
            {
                string reason = !download ? "Run set to false" : "inputs changed (" + DescribeKeyChange(_jobKey, jobKey) + ")";
                CancelJob(reason);
            }
            if (!string.IsNullOrEmpty(_lastCancelReason))
            {
                info.Add("Previous background job cancelled: " + _lastCancelReason);
                if (download) _lastCancelReason = null; // shown once with the new job
            }

            // ---- Manifests: each boundary has its own, listing the tiles it used last time ----
            // When every boundary has one and its tiles are on disk, no tileset walk or download is needed.
            Message = "Verifying manifest...";
            Grasshopper.Instances.RedrawCanvas();
            double matchTolModel = Math.Max(modelTol * 2.0, 0.01);
            double matchTolDeg = 1e-5; // ~1 meter
            var cachedLists = new List<List<string>>();   // per boundary: its tiles from the manifest, or null
            var manifestAttributions = new List<string>();
            int expired = 0;
            GoogleTilesApi checkApi = null;
            foreach (var a in aois)
            {
                if (TryLoadManifest(a.ManifestPath, out var manifestData) &&
                    NewBoundaryMatches(manifestData, a.Bounds, matchTolModel, a.MinLon, a.MinLat, a.MaxLon, a.MaxLat, matchTolDeg, a.WgsHash, maxLod))
                {
                    // VALIDATE CACHE EXPIRATION
                    if (checkApi == null) checkApi = CreateApi(apiKey, cacheFolder);
                    expired += ValidateCachedTiles(checkApi, a.ManifestPath, info, download);
                    var paths = manifestData.Tiles.Select(t => Path.Combine(cacheFolder, t.File)).ToList();
                    if (paths.All(File.Exists))
                    {
                        info.Add("Manifest found for boundary " + a.Path + ": " + Path.GetFileName(a.ManifestPath));
                        if (!string.IsNullOrEmpty(manifestData.Attribution) && !manifestAttributions.Contains(manifestData.Attribution))
                            manifestAttributions.Add(manifestData.Attribution);
                        cachedLists.Add(paths);
                        continue;
                    }
                    info.Add("Manifest tiles missing for boundary " + a.Path + ".");
                }
                cachedLists.Add(null);
            }
            string attribution = string.Join(SysEnv.NewLine, manifestAttributions);
            bool allCached = cachedLists.All(l => l != null);

            if (allCached && !download)
            {
                info.Add("All cached tiles present. Loading from cache (Download=false).  No API calls made.");
                LoadTilesFromLists(da, aois, cachedLists, info, attribution, maxLod);
                return;
            }
            if (allCached && expired == 0)
            {
                info.Add("Manifests match the boundaries; skipping download.");
                LoadTilesFromLists(da, aois, cachedLists, info, attribution, maxLod);
                return;
            }
            if (!download)
            {
                if (cachedLists.All(l => l == null))
                {
                    info.Add("No valid manifest for this AOI (model+geodetic). Enable Download.");
                    SetOutputs(da, info, new List<string>(), new List<Mesh>(), new List<object>(), string.Empty);
                    Message = "No cached manifest";
                    Grasshopper.Instances.RedrawCanvas();
                    return;
                }
                // Some boundaries are cached: show those, and leave the others' branches empty until Run is on.
                for (int i = 0; i < aois.Count; i++)
                    if (cachedLists[i] == null) info.Add("No valid manifest for boundary " + aois[i].Path + ". Enable Run to download it.");
                LoadTilesFromLists(da, aois, cachedLists, info, attribution, maxLod);
                return;
            }
            // Expired tiles: continue as for a new boundary. Only the expired tiles are downloaded; the others are on disk.
            if (expired > 0) info.Add("Refreshing expired tiles.");

            // ---- Download needed: start a background job and return immediately ----
            // Boundaries that are already cached are walked again too, but their tiles come from the disk cache.
            try
            {
                var ctx = new JobContext
                {
                    Key = jobKey,
                    ApiKey = apiKey,
                    CacheFolder = cacheFolder,
                    Aois = aois,
                    AllBounds = _allBounds,
                    MaxLod = maxLod,
                    CapBytes = (long)(maxSizeGbOption * 1024 * 1024 * 1024),
                    MaxSizeGb = maxSizeGbOption,
                };

                // A walker finds the tiles of one boundary. They read the active doc / EarthAnchorPoint in their
                // constructor: build them here on the UI thread. They share one api, so its caches are shared too.
                var api = CreateApi(apiKey, cacheFolder);
                var walkers = aois.Select(a => CreateWalker(api, a.Aoi, maxLod)).ToList();

                var carrySeed = new List<string>(_shownFiles); // CancelJob inside StartJob clears the accumulators
                carrySeed.AddRange(_accFiles); carrySeed.AddRange(_carryFiles);
                StartJob(ctx, api, walkers);
                _shownFiles = carrySeed;
                SeedCarry(_allBounds, maxLod);
                RebuildDisplay();
                info.Add("Started background download.");
                if (_carryFiles.Count > 0) info.Add(string.Format("Showing {0} tiles from memory while loading.", _carryFiles.Count));
                Message = ProgressMessage();
                if (showTilesInOutputsWhileLoading)
                    SetOutputs(da, info, new List<string>(_dispFiles), new List<Mesh>(_dispMeshes), _dispMats.Cast<object>().ToList(), string.Empty);
                else
                    SetOutputs(da, info, new List<string>(), new List<Mesh>(), new List<object>(), string.Empty);
            }
            catch (Exception ex)
            {
                Message = "Error: " + ex.Message; AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
                SetOutputs(da, info.Concat(new[] { "Error: " + ex.Message }).ToList(), new List<string>(), new List<Mesh>(), new List<object>(), string.Empty);
            }
        }

        /// <summary>
        /// Checks one boundary and works out everything the job and the cache need to know about it.
        /// Returns null, with the reason in why, when the boundary can't be used.
        /// </summary>
        private AoiJob MakeAoi(Curve boundary, GH_Path path, int maxLod, string extraKey, string cacheFolder, double modelTol, out string why)
        {
            why = null;
            if (boundary == null) { why = "not a curve."; return null; }
            // Early bounding box validity check like other components
            var rawBBox = boundary.GetBoundingBox(true);
            if (!rawBBox.IsValid || rawBBox.Diagonal.Length <= modelTol) { why = "bounding box invalid or too small."; return null; }
            if (!boundary.TryGetPlane(out _)) { why = "must be planar."; return null; }

            // The boundary's bounding rectangle, in model coordinates
            var aoi = GeoUtils.GetAoiBoundingPolyline(boundary);
            if (aoi == null || !aoi.IsClosed) { why = "must be a closed planar curve."; return null; }

            var a = new AoiJob { Path = path, Aoi = aoi, Bounds = aoi.BoundingBox };
            // WGS84 AOI bounds for Manifest
            try
            {
                var wgs = GeoUtils.AoiToWgs(aoi);
                a.MinLon = wgs.minLon; a.MinLat = wgs.minLat; a.MaxLon = wgs.maxLon; a.MaxLat = wgs.maxLat;
            }
            catch (Exception exWgsBounds)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Failed WGS84 bounds: " + exWgsBounds.Message);
            }
            a.WgsHash = ComputeWgsVertexHash(aoi);
            a.BoundaryHash = ComputeBoundaryHash(aoi.ToNurbsCurve(), maxLod);
            // Variant inputs (e.g. POIs, SSE, K) are part of what is planned: give them their own manifest.
            if (!string.IsNullOrEmpty(extraKey)) a.BoundaryHash = HashText(a.BoundaryHash + "|" + extraKey);
            a.ManifestPath = Path.Combine(cacheFolder, ManifestPrefix + a.BoundaryHash + ".json");
            return a;
        }

        /// <summary>A short fixed-length code for a text (same text, same code).</summary>
        private static string HashText(string text)
        {
            using (var md5 = MD5.Create())
                return string.Concat(md5.ComputeHash(Encoding.UTF8.GetBytes(text ?? "")).Select(b => b.ToString("x2")));
        }

        // =====================================================================
        // Async job
        // =====================================================================

        /// <summary>All inputs that affect the result, as one text. Order matches KeyPartNames.</summary>
        private static string BuildJobKey(string boundaryHash, string wgsHash, int lod, string cacheFolder, string apiKey, double maxGb)
        {
            // API key is hashed so it never sits in plain text in component state.
            string keyHash;
            using (var md5 = MD5.Create())
                keyHash = string.Concat(md5.ComputeHash(Encoding.UTF8.GetBytes(apiKey ?? "")).Select(b => b.ToString("x2")));
            return string.Join("|", boundaryHash, wgsHash, lod.ToString(), cacheFolder ?? "", keyHash,
                maxGb.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        }

        private volatile TilesetWalker[] _activeWalkers;  // for planning progress, one per boundary
        private volatile bool _planningDone;

        /// <summary>Text shown under the component while loading.</summary>
        private string ProgressMessage()
        {
            int total = System.Threading.Volatile.Read(ref _jobTotal);
            int done = System.Threading.Volatile.Read(ref _jobDone);
            var ws = _activeWalkers;
            if (!_planningDone && ws != null)
            {
                // Still walking the tilesets; downloads of tiles found so far are already running.
                int fetches = ws.Sum(w => w.LiveJsonFetches);
                if (total == 0) return $"Planning: {fetches} tilesets, 0 tiles found";
                return $"Loading {_accFiles.Count}/{total} tiles (planning: {fetches} tilesets)";
            }
            if (total > 0) return $"Loading {_accFiles.Count}/{total} tiles";
            return string.IsNullOrEmpty(_jobPhase) ? "Loading..." : _jobPhase + "...";
        }

        private string _lastCancelReason;

        private static readonly string[] KeyPartNames = { "boundary", "boundary (WGS84)", "Level of Detail", "Cache Folder", "API Key", "Max Size", "POIs / SSE / K" };

        /// <summary>Compares two job keys and names the inputs that differ (for the Info output).</summary>
        private static string DescribeKeyChange(string oldKey, string newKey)
        {
            var a = (oldKey ?? "").Split('|');
            var b = (newKey ?? "").Split('|');
            var changed = new List<string>();
            for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
            {
                string x = i < a.Length ? a[i] : null, y = i < b.Length ? b[i] : null;
                if (x != y) changed.Add(i < KeyPartNames.Length ? KeyPartNames[i] : "input " + i);
            }
            return changed.Count == 0 ? "unknown" : string.Join(", ", changed);
        }

        /// <summary>
        /// Tells the background work to stop and forgets the job. Does not wait for it: the old threads notice the
        /// token and stop by themselves, and whatever they still deliver is ignored.
        /// </summary>
        private void CancelJob(string reason = null)
        {
            if (_jobCts != null && !string.IsNullOrEmpty(reason))
            {
                _lastCancelReason = reason;
                System.Diagnostics.Debug.WriteLine("G3DTilesAOIAsync: cancelling job: " + reason);
            }
            if (_jobCts != null)
            {
                try { _jobCts.Cancel(); } catch { }
                _jobCts = null;
            }
            _jobKey = null;
            _jobContext = null;
            _jobResult = null;
            _jobDone = 0; _jobTotal = 0; _jobPhase = "";
            _activeWalkers = null; _planningDone = false;
            ShutdownPipeline();
            ClearAccumulated();
        }

        /// <summary>Empties the lists of loaded and displayed tiles. The tiles stay in TileMemoryCache.</summary>
        private void ClearAccumulated()
        {
            _accMeshes.Clear(); _accMats.Clear(); _accFiles.Clear(); _accCopyrights.Clear(); _accNotes.Clear();
            _accBox = BoundingBox.Empty;
            _dispFiles.Clear(); _dispMeshes.Clear(); _dispMats.Clear(); _dispBox = BoundingBox.Empty;
            _accRanges.Clear(); _dispCenters.Clear();
            _coarseMeshes.Clear(); _coarseMats.Clear(); _coarseBox = BoundingBox.Empty;
        }

        /// <summary>UI thread: stop the tick, end the orient thread and release the headless import doc.</summary>
        private void ShutdownPipeline()
        {
            var pipe = _pipe;
            _pipe = null;
            if (pipe == null) return;
            try { pipe.UiTimer?.Dispose(); } catch { }
            try { pipe.ToOrient.CompleteAdding(); } catch { }   // orient thread finishes its loop and disposes the orienter
            try { pipe.Session.Dispose(); } catch { }
        }

        /// <summary>UI thread: start the orient thread and the UI timer for a new job.</summary>
        private void StartPipeline(CancellationToken token)
        {
            var pipe = new Pipeline { Token = token };
            // Copies the current SRS setup here (UI thread); its GDAL transforms are created on the orient thread.
            pipe.Orienter = new TileOrienter();
            pipe.OrientWorker = Task.Run(() =>
            {
                try
                {
                    // Waits for the next tile and ends when ShutdownPipeline calls CompleteAdding.
                    foreach (var raw in pipe.ToOrient.GetConsumingEnumerable())
                    {
                        var ot = new OrientedTile { File = raw.File, Materials = raw.Materials, Copyright = raw.Copyright, Notes = raw.Notes, Group = raw.Group, IsCoarse = raw.IsCoarse, TexturePaths = raw.TexturePaths };
                        if (!token.IsCancellationRequested)
                        {
                            var sw = System.Diagnostics.Stopwatch.StartNew();
                            foreach (var m in raw.EcefMeshes)
                            {
                                try { ot.Meshes.Add(pipe.Orienter.Orient(m)); }
                                catch (Exception ex) { ot.Notes.Add("Orient failed for " + Path.GetFileName(raw.File) + ": " + ex.Message); }
                            }
                            Interlocked.Add(ref pipe.OrientMs, sw.ElapsedMilliseconds);
                        }
                        pipe.Oriented.Enqueue(ot);
                    }
                }
                finally { pipe.Orienter.Dispose(); }
            });
            pipe.UiTimer = new Timer(_ =>
            {
                // Never more than one tick queued on the UI thread.
                if (Interlocked.CompareExchange(ref pipe.TickQueued, 1, 0) != 0) return;
                // The timer runs on a background thread; this asks Rhino to run the tick on the UI thread.
                Rhino.RhinoApp.InvokeOnUiThread((Action)(() => UiTick(pipe)));
            }, null, UiTickMs, UiTickMs);
            _pipe = pipe;
        }

        /// <summary>UI thread, ~4 Hz: progress message, time-boxed imports, collect oriented meshes, refresh, finish.</summary>
        private void UiTick(Pipeline pipe)
        {
            var tickSw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                // A tick left over from a cancelled job: ignore it.
                if (pipe != _pipe || pipe.Token.IsCancellationRequested) return;
                pipe.Ticks++;

                // 1. Progress message (repaint the canvas only when the text changes)
                var msg = ProgressMessage();
                if (msg != pipe.LastMessage && (DateTime.UtcNow - pipe.LastMessageAt).TotalMilliseconds >= 1000)
                {
                    pipe.LastMessageAt = DateTime.UtcNow;
                    pipe.LastMessage = msg;
                    Message = msg;
                    OnDisplayExpired(false);
                    pipe.MessageRepaints++;
                }

                // 2. Import downloaded GLBs one at a time within the time budget
                var importSw = System.Diagnostics.Stopwatch.StartNew();
                // Coarse tiles first: few, and they cover the whole AOI quickly.
                while (importSw.ElapsedMilliseconds < UiImportBudgetMs && pipe.CoarseDownloaded.TryDequeue(out var ctr))
                {
                    if (ctr?.FilePath == null || ctr.CoarseKey == null) continue;
                    pipe.CoarseFiles.Add(ctr.FilePath);
                    if (TileMemoryCache.IsCurrent(ctr.FilePath) && _memTiles.TryGetValue(ctr.FilePath, out var cmem))
                    {
                        cmem.LastUsed = ++_memUseClock;
                        if (pipe.Groups.TryGetValue(ctr.CoarseKey, out var cg)) cg.Coarse = cmem;
                        pipe.CoarseReused++;
                        pipe.CoarseChanged = true;
                        continue;
                    }
                    var craw = ctr.Parsed as TileImportSession.RawTile ?? FallbackImport(pipe, ctr);
                    craw.Group = ctr.CoarseKey; craw.IsCoarse = true;
                    Interlocked.Increment(ref pipe.InFlight);
                    pipe.ToOrient.Add(craw);
                    pipe.CoarseImported++;
                }
                while (importSw.ElapsedMilliseconds < UiImportBudgetMs && pipe.Downloaded.TryDequeue(out var tr))
                {
                    if (tr?.FilePath == null) continue;
                    if (TileMemoryCache.IsCurrent(tr.FilePath) && _memTiles.TryGetValue(tr.FilePath, out var mem))
                    {
                        // Already imported for an earlier AOI: show it instantly, no import.
                        mem.LastUsed = ++_memUseClock;
                        AddToAccumulated(tr.FilePath, mem.Meshes, mem.Materials, mem.Copyright, null, tr.CoarseKey);
                        if (tr.CoarseKey != null && pipe.Groups.TryGetValue(tr.CoarseKey, out var mg)) mg.Loaded++;
                        _reusedThisJob++;
                        pipe.NewSinceRefresh = true;
                        continue;
                    }
                    _missedThisJob++;
                    // Read on the download thread by GlbReader (cheap here); Rhino's importer only as a fallback.
                    var raw = tr.Parsed as TileImportSession.RawTile ?? FallbackImport(pipe, tr);
                    tr.Parsed = null;
                    raw.Group = tr.CoarseKey;
                    Interlocked.Increment(ref pipe.InFlight);
                    pipe.ToOrient.Add(raw);
                    pipe.Imported++;
                }
                pipe.UiImportMs += importSw.ElapsedMilliseconds;

                // 3. Collect meshes the orient thread has finished
                while (pipe.Oriented.TryDequeue(out var ot))
                {
                    Interlocked.Decrement(ref pipe.InFlight);
                    if (ot.TexturePaths != null && (ot.Materials == null || ot.Materials.Count == 0))
                    {
                        var msw = System.Diagnostics.Stopwatch.StartNew();
                        ot.Materials = pipe.Session.MaterialsFor(ot.TexturePaths, ot.File);
                        pipe.MaterialMs += msw.ElapsedMilliseconds;
                    }
                    MemTile newMem = null;
                    if (ot.Meshes.Count > 0)
                    {
                        _memTiles[ot.File] = newMem = new MemTile { Source = MemorySource, Meshes = ot.Meshes, Materials = ot.Materials, Copyright = ot.Copyright, LastUsed = ++_memUseClock, Box = MemTile.BoxOf(ot.Meshes), Lod = pipe.Lod, IsCoarse = ot.IsCoarse };
                        _memKeys[ot.File] = 0;
                    }
                    if (ot.IsCoarse)
                    {
                        if (newMem != null && ot.Group != null && pipe.Groups.TryGetValue(ot.Group, out var cg)) cg.Coarse = newMem;
                        pipe.CoarseChanged = true;
                        continue;
                    }
                    AddToAccumulated(ot.File, ot.Meshes, ot.Materials, ot.Copyright, ot.Notes, ot.Group);
                    if (ot.Group != null && pipe.Groups.TryGetValue(ot.Group, out var og)) og.Loaded++;
                    _importedThisJob++;
                    pipe.NewSinceRefresh = true;
                    pipe.MemOnlySinceRefresh = false;
                }

                // 3b. Coarse groups whose detailed tiles are all loaded: swap (coarse out, detailed in)
                bool planningDone = _planningDone;
                foreach (var g in pipe.Groups.Values)
                {
                    if (g.Swapped) continue;
                    if (!(g.PlanComplete || planningDone)) continue;
                    int planned = Volatile.Read(ref g.Planned);
                    if (Volatile.Read(ref g.Settled) < planned) continue;
                    if (g.Loaded < planned - Volatile.Read(ref g.Dropped)) continue;
                    g.Swapped = true;
                    pipe.NewSinceRefresh = true;
                }

                // 3c. Coarse tiles arrived: redraw the preview (cheap; at most 4 per second)
                if (pipe.CoarseChanged && (DateTime.UtcNow - pipe.LastCoarseRedraw).TotalMilliseconds >= 250)
                {
                    pipe.CoarseChanged = false; pipe.LastCoarseRedraw = DateTime.UtcNow;
                    RebuildCoarse();
                    ExpirePreview(true);
                    Rhino.RhinoDoc.ActiveDoc?.Views.Redraw();
                    pipe.PreviewRedraws++;
                }

                // 4. Finished? (downloads done, nothing waiting to import or orient)
                if (pipe.DownloadResult != null && pipe.Downloaded.IsEmpty && Volatile.Read(ref pipe.InFlight) == 0)
                {
                    try { pipe.UiTimer?.Dispose(); } catch { }
                    // Ask Grasshopper for one more solve; it finds _jobResult and runs CompleteJob.
                    _jobResult = pipe.DownloadResult;
                    var doc = OnPingDocument();
                    if (doc != null) doc.ScheduleSolution(1, d => ExpireSolution(false));
                    return;
                }

                // 5. Throttled refresh of what is shown
                if (pipe.NewSinceRefresh)
                {
                    var since = (DateTime.UtcNow - pipe.LastRefresh).TotalMilliseconds;
                    // Tiles re-used from memory are cheap to show: refresh quickly. Imports: throttle harder.
                    double outputInterval = pipe.MemOnlySinceRefresh ? 500 : OutputRefreshMs;
                    if (showTilesInOutputsWhileLoading && since >= outputInterval)
                    {
                        RebuildDisplay();
                        pipe.NewSinceRefresh = false; pipe.MemOnlySinceRefresh = true; pipe.LastRefresh = DateTime.UtcNow; pipe.ProgressSolves++;
                        var doc = OnPingDocument();
                        if (doc != null) doc.ScheduleSolution(1, d => ExpireSolution(false));
                    }
                    else if (!showTilesInOutputsWhileLoading && since >= (pipe.MemOnlySinceRefresh ? 250 : PreviewRefreshMs))
                    {
                        RebuildDisplay();
                        pipe.NewSinceRefresh = false; pipe.MemOnlySinceRefresh = true; pipe.LastRefresh = DateTime.UtcNow; pipe.PreviewRedraws++;
                        ExpirePreview(true);
                        Rhino.RhinoDoc.ActiveDoc?.Views.Redraw();
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("G3DTilesAOIAsync UiTick error: " + ex);
            }
            finally
            {
                long ms = tickSw.ElapsedMilliseconds;
                if (ms > pipe.MaxTickMs) pipe.MaxTickMs = ms;
                Interlocked.Exchange(ref pipe.TickQueued, 0);
            }
        }

        /// <summary>UI thread: Rhino's importer for a tile GlbReader could not read.</summary>
        private TileImportSession.RawTile FallbackImport(Pipeline pipe, TileDownloadResult tr)
        {
            pipe.FallbackTiles++;
            if (pipe.FirstFallbackReason == null && tr.ParseNote != null)
                pipe.FirstFallbackReason = Path.GetFileName(tr.FilePath) + ": " + tr.ParseNote;
            return pipe.Session.ImportRaw(tr.FilePath);
        }

        /// <summary>Download thread: read the GLB with GlbReader unless the tile is already in memory.</summary>
        private void ParseOnDownloadThread(Pipeline pipe, TileDownloadResult tr)
        {
            if (tr?.FilePath == null || _memKeys.ContainsKey(tr.FilePath)) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (GlbReader.TryRead(tr.FilePath, out var raw, out var reason))
            {
                tr.Parsed = raw;
                Interlocked.Increment(ref pipe.ManagedTiles);
            }
            else tr.ParseNote = reason;
            Interlocked.Add(ref pipe.ParseMs, sw.ElapsedMilliseconds);
        }

        /// <summary>UI thread: add a finished tile to this job's results.</summary>
        private void AddToAccumulated(string file, List<Mesh> meshes, List<Grasshopper.Kernel.Types.GH_Material> mats, string copyright, List<string> notes, string group = null)
        {
            var r = new AccRange { File = file, MeshStart = _accMeshes.Count, MatStart = _accMats.Count, Group = group, Box = BoundingBox.Empty };
            foreach (var m in meshes) { if (m == null) continue; var b = m.GetBoundingBox(false); _accMeshes.Add(m); _accBox.Union(b); r.Box.Union(b); }
            if (mats != null) _accMats.AddRange(mats);
            r.MeshCount = _accMeshes.Count - r.MeshStart; r.MatCount = _accMats.Count - r.MatStart;
            _accRanges.Add(r);
            if (notes != null) _accNotes.AddRange(notes);
            if (!string.IsNullOrWhiteSpace(copyright)) _accCopyrights.Add(copyright);
            _accFiles.Add(file);
        }

        /// <summary>Display = tiles of the current job loaded so far + carry tiles (from memory) not yet replaced.</summary>
        private void RebuildDisplay()
        {
            _dispFiles.Clear(); _dispMeshes.Clear(); _dispMats.Clear(); _dispBox = BoundingBox.Empty; _dispCenters.Clear();
            var groups = _pipe?.Groups;
            var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in _accRanges)
            {
                // Detailed tiles wait (hidden) until their whole coarse group is loaded, then replace the coarse tile.
                if (r.Group != null && groups != null && groups.TryGetValue(r.Group, out var g) && !g.Swapped && g.CoarseDrawn) continue;
                have.Add(r.File);
                _dispFiles.Add(r.File);
                _dispMeshes.AddRange(_accMeshes.GetRange(r.MeshStart, r.MeshCount));
                _dispMats.AddRange(_accMats.GetRange(r.MatStart, r.MatCount));
                if (r.Box.IsValid) { _dispBox.Union(r.Box); _dispCenters.Add(r.Box.Center); }
            }
            if (_carryFiles.Count > 0)
            {
                foreach (var f in _carryFiles)
                {
                    if (have.Contains(f) || !_memTiles.TryGetValue(f, out var mem)) continue;
                    _dispFiles.Add(f);
                    _dispMeshes.AddRange(mem.Meshes);
                    _dispMats.AddRange(mem.Materials);
                    _dispBox.Union(mem.Box);
                    if (mem.Box.IsValid) _dispCenters.Add(mem.Box.Center);
                }
            }
            if (groups != null) foreach (var g in groups.Values) g.SwappedShown = g.Swapped;
            RebuildCoarse();
        }

        /// <summary>Coarse tiles to draw: not yet swapped, and not over an area already showing detailed tiles.</summary>
        private void RebuildCoarse()
        {
            _coarseMeshes.Clear(); _coarseMats.Clear(); _coarseBox = BoundingBox.Empty;
            var groups = _pipe?.Groups;
            if (groups == null) return;
            int lod = _pipe.Lod;
            foreach (var g in groups.Values)
            {
                if (g.SwappedShown || g.Coarse == null || !g.Coarse.Box.IsValid) { g.CoarseDrawn = false; continue; }
                if (g.CoarseDrawn)
                {
                    // Once drawn, it stays until its detailed tiles swap in (its detail is hidden meanwhile).
                    _coarseMeshes.AddRange(g.Coarse.Meshes); _coarseMats.AddRange(g.Coarse.Materials); _coarseBox.Union(g.Coarse.Box);
                    continue;
                }
                var b = g.Coarse.Box;
                bool Inside(Point3d c) => c.X >= b.Min.X && c.X <= b.Max.X && c.Y >= b.Min.Y && c.Y <= b.Max.Y;
                // Not over detail already shown, nor where detail of this LOD is in memory (it will show at once).
                bool covered = _dispCenters.Any(Inside) ||
                               _memTiles.Values.Any(m => !m.IsCoarse && m.Lod == lod && m.Box.IsValid && Inside(m.Box.Center));
                if (covered) continue;
                g.CoarseDrawn = true;
                _coarseMeshes.AddRange(g.Coarse.Meshes);
                _coarseMats.AddRange(g.Coarse.Materials);
                _coarseBox.Union(b);
            }
        }

        /// <summary>
        /// Labels this component's tiles in the shared memory cache: null for Google (the same as the non-async Google
        /// components), "ion" + asset ID for Cesium. Tiles shown while loading come only from the same source.
        /// </summary>
        protected virtual string MemorySource => null;

        /// <summary>At job start: keep the previous display, plus any in-memory tile over the new AOI.</summary>
        private void SeedCarry(BoundingBox aoiBounds, int lod)
        {
            var carry = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in _shownFiles.Concat(_accFiles).Concat(_carryFiles))
                if (_memTiles.ContainsKey(f) && seen.Add(f)) carry.Add(f);
            foreach (var kv in _memTiles)
            {
                var b = kv.Value.Box;
                // Only tiles from the same source: the memory is shared by all 3D Tiles components, and e.g. Cesium
                // OSM Buildings tiles must not show up in a Google component while it loads.
                if (kv.Value.Source != MemorySource) continue;
                if (!b.IsValid || seen.Contains(kv.Key) || kv.Value.IsCoarse || kv.Value.Lod != lod) continue;
                bool overlapXY = b.Min.X <= aoiBounds.Max.X && b.Max.X >= aoiBounds.Min.X && b.Min.Y <= aoiBounds.Max.Y && b.Max.Y >= aoiBounds.Min.Y;
                if (overlapXY) { carry.Add(kv.Key); seen.Add(kv.Key); }
            }
            _carryFiles = carry;
        }

        /// <summary>LRU trim of the shared in-memory tile cache; tiles in keep are never dropped.</summary>
        private void TrimMemTiles(ICollection<string> keep) => TileMemoryCache.Trim(keep);

        // Preview-only mode: draw tiles loaded so far (outputs are still empty while loading).
        private bool DrawAccumulatedPreview => !showTilesInOutputsWhileLoading && _jobKey != null && _dispMeshes.Count > 0;


        // ---- Textured preview and bake (meshes with their own materials; replaces the red default preview) ----
        private readonly TilePreviewData _preview = new TilePreviewData();

        public override void ClearData()
        {
            base.ClearData();
            _preview.Clear();
        }

        public override BoundingBox ClippingBox
        {
            get
            {
                var box = base.ClippingBox;
                if (!_preview.IsEmpty) box.Union(_preview.Box);
                if (DrawAccumulatedPreview) box.Union(_dispBox); // cached, updated as meshes arrive
                if (_jobKey != null && _coarseMeshes.Count > 0) box.Union(_coarseBox);
                return box;
            }
        }

        public override void DrawViewportMeshes(IGH_PreviewArgs args)
        {
            // No base call: the Meshes output would otherwise be drawn again as red ghosted meshes.
            if (Hidden || Locked) return;
            _preview.Draw(args);
            if (_jobKey != null) TilePreview.Draw(args, _coarseMeshes, _coarseMats);      // coarse tiles while loading
            if (DrawAccumulatedPreview) TilePreview.Draw(args, _dispMeshes, _dispMats); // preview-only loading mode
        }

        public override void DrawViewportWires(IGH_PreviewArgs args)
        {
            if (Hidden || Locked) return;
            _preview.DrawWires(args, Attributes != null && Attributes.Selected);
        }

        public override bool IsBakeCapable => !_preview.IsEmpty;

        public override void BakeGeometry(RhinoDoc doc, List<Guid> obj_ids) => BakeGeometry(doc, null, obj_ids);

        public override void BakeGeometry(RhinoDoc doc, ObjectAttributes att, List<Guid> obj_ids)
        {
            if (doc == null || obj_ids == null) return;
            _preview.Bake(doc, att ?? doc.CreateDefaultAttributes(), obj_ids);
        }

        /// <summary>UI thread: cancel any old job and start RunJob on a background thread. Returns at once.</summary>
        private void StartJob(JobContext ctx, GoogleTilesApi api, List<TilesetWalker> walkers)
        {
            CancelJob();
            var cts = new CancellationTokenSource();
            _jobCts = cts;
            _jobKey = ctx.Key;
            _jobContext = ctx;
            _jobPhase = "Connecting";
            _reusedThisJob = 0; _importedThisJob = 0; _missedThisJob = 0;
            var token = cts.Token;
            StartPipeline(token);
            var pipe = _pipe;
            pipe.Lod = ctx.MaxLod;

            Task.Run(() => RunJob(ctx, api, walkers, pipe, token), token)
                .ContinueWith(t =>
                {
                    if (token.IsCancellationRequested || (t.Status == TaskStatus.RanToCompletion && t.Result == null)) return; // superseded or Run=false
                    var result = t.Status == TaskStatus.RanToCompletion ? t.Result
                        : new JobResult { Error = t.Exception?.GetBaseException() ?? new Exception("Background job failed.") };
                    pipe.DownloadResult = result; // the UI tick finishes once the import pipeline is drained
                }, TaskScheduler.Default);
        }

        /// <summary>Boundaries walked at the same time. Each walker also fetches several child tilesets at once.</summary>
        private const int MaxParallelWalks = 4;

        /// <summary>
        /// Background thread: root + traversal + concurrent GLB downloads. No Rhino UI / doc access here.
        /// walkers has one walker per boundary (ctx.Aois, same order).
        /// </summary>
        private JobResult RunJob(JobContext ctx, GoogleTilesApi api, List<TilesetWalker> walkers, Pipeline pipe, CancellationToken token)
        {
            var result = new JobResult();
            try
            {
                if (token.IsCancellationRequested) return null;
                var root = api.GetRootTileset();
                result.Info.AddRange(api.RootInfo());
                foreach (var a in ctx.Aois)
                {
                    string who = ctx.Aois.Count > 1 ? "Boundary " + a.Path + " " : "";
                    // (who goes outside string.Format: a branch like {0;1} would be read as a format item)
                    result.Info.Add(who + string.Format("AOI WGS84: [{0:F6},{1:F6}]–[{2:F6},{3:F6}]", a.MinLon, a.MinLat, a.MaxLon, a.MaxLat));
                    result.Info.Add(who + string.Format("AOI Model: [{0:F2},{1:F2}]–[{2:F2},{3:F2}]", a.Bounds.Min.X, a.Bounds.Min.Y, a.Bounds.Max.X, a.Bounds.Max.Y));
                }

                if (token.IsCancellationRequested) return null;

                // ---- Streaming: downloads start as soon as a walker finds each tile ----
                var pending = pipe.Downloaded; // this job's progressive-import queue
                var found = new System.Collections.Concurrent.ConcurrentDictionary<int, TileDownloadResult>();
                var tasks = new List<Task>();
                int planIndex = 0;
                long totalBytes = 0;
                int skipped = 0;
                int failed = 0;
                Exception firstError = null;
                long cap = ctx.CapBytes <= 0 ? long.MaxValue : ctx.CapBytes;
                var gate = new SemaphoreSlim(MaxConcurrentDownloads);

                // Each tile found gets a number (its place in the plan). A tile that several boundaries need keeps the
                // number it got first, and is downloaded once; perAoi remembers which tiles each boundary needs.
                var tileIndex = new Dictionary<string, int>(StringComparer.Ordinal); // tile identity -> number (lock it)
                var perAoi = walkers.Select(_ => new System.Collections.Concurrent.ConcurrentQueue<int>()).ToArray();

                // Downloads and reads one planned tile. All tiles get a task right away, but "gate" lets only
                // MaxConcurrentDownloads of them work at the same time.
                Task StartTile(PlannedTile t, int idx) => Task.Run(async () =>
                {
                    CoarseGroup grp = null;
                    if (t.CoarseKey != null) pipe.Groups.TryGetValue(t.CoarseKey, out grp);
                    bool ok = false;
                    // Cancellation is handled without throwing so a debugger doesn't break on it.
                    try { await gate.WaitAsync(token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { if (grp != null) { Interlocked.Increment(ref grp.Dropped); Interlocked.Increment(ref grp.Settled); } return; }
                    try
                    {
                        if (token.IsCancellationRequested) return;
                        if (Interlocked.Read(ref totalBytes) >= cap) { Interlocked.Increment(ref skipped); return; }

                        var f = api.EnsureGlb(t.ContentUri, t.StableKey, true, out long bytes, out bool fromCache, out TileCacheMetadata meta);
                        long after = Interlocked.Add(ref totalBytes, bytes);
                        if (after > cap)
                        {
                            // Over the soft cap: drop this tile (delete if freshly downloaded so a larger cap can fetch it later).
                            Interlocked.Add(ref totalBytes, -bytes);
                            Interlocked.Increment(ref skipped);
                            if (!fromCache) { try { File.Delete(f); } catch { } }
                            return;
                        }
                        var tr = new TileDownloadResult { FilePath = f, Bytes = bytes, CacheMetadata = meta, FromCache = fromCache, ContentUri = t.ContentUri, StableKey = t.StableKey, CoarseKey = t.CoarseKey };
                        if (!token.IsCancellationRequested) ParseOnDownloadThread(pipe, tr);
                        found[idx] = tr;
                        pending.Enqueue(tr);                 // picked up by the UI tick
                        ok = true;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failed);
                        Interlocked.CompareExchange(ref firstError, ex, null);
                    }
                    finally
                    {
                        gate.Release();
                        if (grp != null) { if (!ok) Interlocked.Increment(ref grp.Dropped); Interlocked.Increment(ref grp.Settled); }
                        if (!token.IsCancellationRequested) Interlocked.Increment(ref _jobDone); // don't touch a newer job's counter
                        ReportProgress(token);
                    }
                });

                // Coarse preview tile: downloaded like any tile (disk cache), but not part of the plan or the outputs.
                Task StartCoarse(PlannedTile t) => Task.Run(async () =>
                {
                    try { await gate.WaitAsync(token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    try
                    {
                        if (token.IsCancellationRequested) return;
                        var f = api.EnsureGlb(t.ContentUri, t.StableKey, true, out long bytes, out bool fromCache, out TileCacheMetadata meta);
                        var ctr = new TileDownloadResult { FilePath = f, Bytes = bytes, CacheMetadata = meta, FromCache = fromCache, ContentUri = t.ContentUri, StableKey = t.StableKey, CoarseKey = t.CoarseKey, IsCoarse = true };
                        if (!token.IsCancellationRequested) ParseOnDownloadThread(pipe, ctr);
                        pipe.CoarseDownloaded.Enqueue(ctr);
                    }
                    catch { /* a missing coarse tile only means no early preview there */ }
                    finally { gate.Release(); }
                });

                // The walkers call these small functions while they walk, so downloads start before planning is done.
                // Coarse tiles are skipped when the LOD is too low for them to be useful.
                bool oneWalker = walkers.Count == 1;
                for (int w = 0; w < walkers.Count; w++)
                {
                    int b = w; // this walker's boundary
                    var walker = walkers[w];
                    walker.Cancellation = token;
                    walker.CoarseDepth = ctx.MaxLod - CoarseLevelsUp >= 2 ? ctx.MaxLod - CoarseLevelsUp : -1;
                    walker.CoarsePlanned = t =>
                    {
                        if (token.IsCancellationRequested || string.IsNullOrWhiteSpace(t?.ContentUri)) return;
                        // Another boundary may have found this coarse tile already.
                        if (!pipe.Groups.TryAdd(t.CoarseKey, new CoarseGroup())) return;
                        var task = StartCoarse(t);
                        lock (tasks) tasks.Add(task);
                    };
                    // With several walkers, another one may still add tiles under a coarse tile this walker has finished,
                    // so the coarse tiles are only swapped once all planning is done (see UiTick).
                    walker.CoarseGroupPlanned = key =>
                    {
                        if (oneWalker && key != null && pipe.Groups.TryGetValue(key, out var g)) g.PlanComplete = true;
                    };
                    walker.TilePlanned = t =>
                    {
                        if (token.IsCancellationRequested || string.IsNullOrWhiteSpace(t?.ContentUri)) return;
                        string id = t.StableKey ?? t.ContentUri;
                        int idx; bool isNew = false;
                        lock (tileIndex)
                        {
                            if (!tileIndex.TryGetValue(id, out idx)) { idx = planIndex++; tileIndex[id] = idx; isNew = true; }
                        }
                        perAoi[b].Enqueue(idx);
                        if (!isNew) return; // already planned for another boundary
                        if (t.CoarseKey != null) Interlocked.Increment(ref pipe.Groups.GetOrAdd(t.CoarseKey, _ => new CoarseGroup()).Planned);
                        Interlocked.Increment(ref _jobTotal);
                        var task = StartTile(t, idx);
                        lock (tasks) tasks.Add(task);
                        ReportProgress(token);
                    };
                    walker.ConcurrentChildFetches = ConcurrentChildFetches;
                }

                _activeWalkers = walkers.ToArray();
                _jobPhase = "Planning";
                ReportProgress(token);
                var planSw = System.Diagnostics.Stopwatch.StartNew();
                // The boundaries are walked at the same time, a few at once.
                var plans = new List<PlannedTile>[walkers.Count];
                Exception planError = null;
                Parallel.For(0, walkers.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(walkers.Count, MaxParallelWalks) }, w =>
                {
                    try { plans[w] = walkers[w].PlanDownloads(root, PoiMode); }
                    catch (Exception ex) { Interlocked.CompareExchange(ref planError, ex, null); plans[w] = new List<PlannedTile>(); }
                    finally { walkers[w].TilePlanned = null; walkers[w].CoarsePlanned = null; walkers[w].CoarseGroupPlanned = null; }
                });
                if (token.IsCancellationRequested) return null;
                if (planError != null && plans.All(pl => pl.Count == 0)) throw planError;
                if (planError != null) result.Info.Add("A boundary's tileset walk failed: " + planError.Message);
                if (walkers[0].CoarseDepth >= 0)
                    result.Info.Add(string.Format("Coarse preview: {0} tiles at depth {1} (shown while loading, not output)", pipe.Groups.Count, walkers[0].CoarseDepth));
                result.Info.Add(string.Format("Planning (tileset walk) took {0:F1} s", planSw.Elapsed.TotalSeconds));
                _planningDone = true;

                for (int w = 0; w < walkers.Count; w++)
                    foreach (var line in walkers[w].Stats.ToInfoLines()) result.Info.Add((oneWalker ? "" : "Boundary " + ctx.Aois[w].Path + ": ") + line);
                result.Info.Add(string.Format("Child tilesets from disk: {0}, from {3}: {1} (up to {2} at a time)", api.ChildTilesetsFromDisk, api.ChildTilesetsFromNetwork, ConcurrentChildFetches, api.ServerName));
                result.Planned = planIndex;
                if (!oneWalker)
                {
                    int needed = perAoi.Sum(q => q.Distinct().Count());
                    result.Info.Add(string.Format("Tiles for all boundaries: {0}; shared tiles loaded once: {1} fewer", planIndex, needed - planIndex));
                }
                if (planIndex == 0)
                {
                    result.Info.Add("No tiles planned (even after any relaxed attempt).");
                    result.PerAoi = walkers.Select(_ => new List<TileDownloadResult>()).ToList();
                    return result;
                }

                _jobPhase = "Downloading";
                ReportProgress(token);
                Task[] all;
                lock (tasks) all = tasks.ToArray();
                Task.WaitAll(all); // tasks return (not throw) on cancel
                gate.Dispose();

                if (token.IsCancellationRequested) return null;
                var slots = found.OrderBy(kv => kv.Key).Select(kv => kv.Value).ToArray(); // plan order
                result.Tiles = slots.ToList();
                // Each boundary's tiles, in plan order (tiles skipped or failed are left out)
                result.PerAoi = perAoi.Select(q => q.Distinct().OrderBy(i => i).Where(found.ContainsKey).Select(i => found[i]).ToList()).ToList();
                result.TotalBytes = Interlocked.Read(ref totalBytes);
                result.SkippedForCap = skipped;

                result.Info.Add(string.Format("Tiles planned: {0}, downloaded/used: {1}, bytes: {2:n0}", planIndex, result.Tiles.Count, result.TotalBytes));
                int fromDisk = result.Tiles.Count(r => r.FromCache);
                result.Info.Add(string.Format("Tiles from disk cache: {0}, downloaded from {2}: {1}", fromDisk, result.Tiles.Count - fromDisk, api.ServerName));
                if (api.ExpiredTilesKept > 0) result.Info.Add(string.Format("Expired tiles that could not be downloaded again (old copies used): {0}", api.ExpiredTilesKept));
                result.Info.Add(string.Format("Concurrent downloads: {0}", MaxConcurrentDownloads));
                if (skipped > 0) result.Info.Add(string.Format("Skipped {0} tiles due to size cap ({1} GB).", skipped, ctx.MaxSizeGb));
                if (failed > 0) result.Info.Add(string.Format("Failed tiles: {0}. First error: {1}", failed, firstError?.Message));
                if (result.Tiles.Count == 0 && skipped == 0 && firstError != null)
                    result.Error = new Exception("Failed to obtain any tile content (" + planIndex + " planned). First error: " + firstError.Message, firstError);
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested) return null;
                result.Error = ex;
            }
            return result;
        }

        /// <summary>Progress is shown by the UI tick; kept as a no-op so callers stay simple.</summary>
        private void ReportProgress(CancellationToken token) { }

        /// <summary>UI thread, last solve of a job: set the final outputs and Info, and write the manifests.</summary>
        private void CompleteJob(IGH_DataAccess da, List<string> info)
        {
            var result = _jobResult;
            var ctx = _jobContext;
            // The job is consumed: a later solve with the same inputs will find the manifests (or start a new job).
            _jobResult = null;
            _jobKey = null;
            _jobContext = null;
            _jobCts = null;
            _jobDone = 0; _jobTotal = 0; _jobPhase = "";
            _activeWalkers = null; _planningDone = false;

            // Everything has been imported progressively; take the accumulated results, by tile file.
            var pipe = _pipe;
            var byFile = new Dictionary<string, AccRange>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in _accRanges) byFile[r.File] = r;
            var accMeshes = new List<Mesh>(_accMeshes);
            var accMats = new List<Grasshopper.Kernel.Types.GH_Material>(_accMats);
            var accFiles = new List<string>(_accFiles);
            var accCopyrights = new HashSet<string>(_accCopyrights);
            var accNotes = new List<string>(_accNotes);
            ClearAccumulated();
            ShutdownPipeline();

            info.AddRange(result.Info);
            if (pipe != null)
            {
                info.Add(string.Format("UI thread: {0} ms importing {1} GLBs over {2} ticks (longest tick {3} ms); background orient: {4} ms",
                    pipe.UiImportMs, pipe.Imported, pipe.Ticks, pipe.MaxTickMs, Interlocked.Read(ref pipe.OrientMs)));
                info.Add(string.Format("Progressive solves: {0}, preview redraws: {1}, message repaints: {2}",
                    pipe.ProgressSolves, pipe.PreviewRedraws, pipe.MessageRepaints));
            }
            info.Add(string.Format("Tiles reused from memory: {0}, not in memory (imported): {1}; in memory now: {2}", _reusedThisJob, _missedThisJob, _memTiles.Count));
            if (pipe != null)
            {
                int sameLod = _memTiles.Values.Count(m => !m.IsCoarse && m.Lod == pipe.Lod);
                info.Add(string.Format("LOD this job: {0} (previous job: {1}); detailed tiles in memory at this LOD: {2}",
                    pipe.Lod, _lastJobLod < 0 ? "none" : _lastJobLod.ToString(), sameLod));
                _lastJobLod = pipe.Lod;
            }
            if (TileMemoryCache.Invalidations > 0) info.Add(string.Format("Memory cache cleared {0} time(s) because the geolocation (EarthAnchorPoint/units/SRS) changed.", TileMemoryCache.Invalidations));
            if (pipe != null)
                info.Add(string.Format("GLB reader: SharpGLTF {0} tiles ({1} ms on download threads), Rhino importer fallback: {2}{3}; UI material setup {4} ms",
                    pipe.ManagedTiles, Interlocked.Read(ref pipe.ParseMs), pipe.FallbackTiles,
                    pipe.FirstFallbackReason != null ? " (first: " + pipe.FirstFallbackReason + ")" : "", pipe.MaterialMs));
            if (pipe != null && (pipe.CoarseImported + pipe.CoarseReused) > 0)
                info.Add(string.Format("Coarse preview tiles: imported {0}, from memory {1}", pipe.CoarseImported, pipe.CoarseReused));
            var keep = new List<string>(accFiles);
            if (pipe != null) keep.AddRange(pipe.CoarseFiles);
            TrimMemTiles(keep);
            _carryFiles = new List<string>();
            _shownFiles = new List<string>(accFiles);
            string attribution = string.Empty;

            if (result.Error != null)
            {
                Message = "Error: " + result.Error.Message;
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, result.Error.Message);
                SetOutputs(da, info.Concat(new[] { "Error: " + result.Error.Message }).ToList(), new List<string>(), new List<Mesh>(), new List<object>(), attribution);
                return;
            }

            // Each tile's meshes and materials, by file
            var tileMeshes = new Dictionary<string, (List<Mesh> Meshes, List<Grasshopper.Kernel.Types.GH_Material> Mats)>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in byFile)
                tileMeshes[kv.Key] = (accMeshes.GetRange(kv.Value.MeshStart, kv.Value.MeshCount), accMats.GetRange(kv.Value.MatStart, kv.Value.MatCount));

            // Tiles that arrived but were never imported (e.g. queued after the last update) are imported here.
            // (Normally none.)
            var leftovers = result.Tiles.Select(r => r.FilePath).Where(fp => fp != null && !tileMeshes.ContainsKey(fp)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var fp in leftovers)
            {
                var lm = TileImporter.ImportMeshesOriented(new List<string> { fp }, out var lmats, out var lnotes, out var lcopy);
                tileMeshes[fp] = (lm ?? new List<Mesh>(), lmats ?? new List<Grasshopper.Kernel.Types.GH_Material>());
                if (lnotes != null) accNotes.AddRange(lnotes);
                if (lcopy != null) accCopyrights.UnionWith(lcopy);
            }
            info.AddRange(accNotes);

            // One output branch per boundary, with the tiles it needs (a shared tile is in each boundary's branch)
            var outs = new List<AoiOutput>();
            for (int i = 0; i < ctx.Aois.Count; i++)
            {
                var o = new AoiOutput { Path = ctx.Aois[i].Path, Bounds = ctx.Aois[i].Bounds };
                var tiles = i < result.PerAoi.Count ? result.PerAoi[i] : new List<TileDownloadResult>();
                foreach (var t in tiles)
                {
                    if (t?.FilePath == null || !tileMeshes.TryGetValue(t.FilePath, out var tm)) continue;
                    o.Files.Add(t.FilePath);
                    o.Meshes.AddRange(tm.Meshes);
                    o.Mats.AddRange(tm.Mats);
                }
                outs.Add(o);
            }

            if (tileMeshes.Count > 0) attribution = MakeAttribution(accCopyrights, info);

            int meshCount = tileMeshes.Values.Sum(v => v.Meshes.Count);
            if (meshCount > 0)
            {
                double totalMB = result.TotalBytes / (1024.0 * 1024.0);
                Message = $"Complete: {meshCount} meshes";
                info.Add($"Complete: {meshCount} meshes ({totalMB:F1} MB)" + (outs.Count > 1 ? $" for {outs.Count} boundaries" : ""));
            }
            else { Message = "Complete: No meshes"; info.Add("Complete: No meshes imported."); }

            // A manifest per boundary, so next time each one can load from the cache on its own
            for (int i = 0; i < ctx.Aois.Count && i < result.PerAoi.Count; i++)
            {
                var a = ctx.Aois[i];
                var tiles = result.PerAoi[i];
                if (tiles.Count == 0) continue;
                try
                {
                    var manifest = new ManifestData
                    {
                        Version = 2,
                        BoundaryHash = a.BoundaryHash,
                        LOD = ctx.MaxLod,
                        Min = new double[] { a.Bounds.Min.X, a.Bounds.Min.Y, a.Bounds.Min.Z },
                        Max = new double[] { a.Bounds.Max.X, a.Bounds.Max.Y, a.Bounds.Max.Z },
                        MinLon = a.MinLon, MinLat = a.MinLat, MaxLon = a.MaxLon, MaxLat = a.MaxLat,
                        WgsHash = a.WgsHash,
                        Attribution = attribution,
                        GeneratedUtc = DateTime.UtcNow,
                        Tiles = tiles.Select(r => new ManifestTile
                        {
                            File = Path.GetFileName(r.FilePath),
                            Bytes = r.Bytes,
                            CacheMetadata = r.CacheMetadata
                        }).ToList()
                    };
                    File.WriteAllText(a.ManifestPath, JsonConvert.SerializeObject(manifest, Formatting.Indented));
                    info.Add("Wrote manifest: " + Path.GetFileName(a.ManifestPath));
                }
                catch (Exception mex) { info.Add("Failed to write manifest: " + mex.Message); }
            }

            SetOutputs(da, info, outs, attribution);
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            CancelJob("component removed");
            base.RemovedFromDocument(document);
        }

        public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
        {
            // Only a closing document cancels. Unloaded/Lock also fire for things like switching canvas tabs;
            // a job that finishes meanwhile just schedules a solution.
            if (context == GH_DocumentContext.Close) CancelJob("document closed");
            base.DocumentContextChanged(document, context);
        }

        /// <summary>
        /// Outputs tiles that are already in the cache folder, without contacting Google. lists has each boundary's
        /// tiles (null for a boundary with nothing cached: its branch stays empty).
        /// </summary>
        private void LoadTilesFromLists(IGH_DataAccess da, List<AoiJob> aois, List<List<string>> lists, List<string> info, string attribution, int lod)
        {
            Message = "Loading cached tiles..."; Grasshopper.Instances.RedrawCanvas();
            // A tile shared by several boundaries is read once.
            var tilePaths = lists.Where(l => l != null).SelectMany(l => l).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            info.Add("Tile files: " + tilePaths.Count);
            // Re-use tiles already in memory; import only the missing ones (UI thread, synchronous).
            var glbCopyrights = new HashSet<string>();
            int reused = 0, imported = 0;
            var missing = tilePaths.Where(fp => !TileMemoryCache.IsCurrent(fp)).ToList();
            if (missing.Count > 0)
            {
                // Read GLBs in parallel with GlbReader (background threads), Rhino's importer for the rest.
                var parsed = new TileImportSession.RawTile[missing.Count];
                var notes = new string[missing.Count];
                System.Threading.Tasks.Parallel.For(0, missing.Count, i =>
                {
                    if (GlbReader.TryRead(missing[i], out var r, out var why)) parsed[i] = r; else notes[i] = why;
                });
                int managed = parsed.Count(r => r != null);
                info.Add(string.Format("GLB reader: SharpGLTF {0} tiles, Rhino importer fallback: {1}", managed, missing.Count - managed));
                using (var session = new TileImportSession())
                using (var orienter = new TileOrienter())
                {
                    for (int mi = 0; mi < missing.Count; mi++)
                    {
                        var fp = missing[mi];
                        var raw = parsed[mi] ?? session.ImportRaw(fp);
                        if (raw.Managed) raw.Materials = session.MaterialsFor(raw);
                        info.AddRange(raw.Notes);
                        var oriented = new List<Mesh>();
                        foreach (var m in raw.EcefMeshes) { try { oriented.Add(orienter.Orient(m)); } catch (Exception ex) { info.Add("Orient failed: " + ex.Message); } }
                        if (oriented.Count > 0)
                        { _memTiles[fp] = new MemTile { Source = MemorySource, Meshes = oriented, Materials = raw.Materials, Copyright = raw.Copyright, Box = MemTile.BoxOf(oriented), Lod = lod }; _memKeys[fp] = 0; }
                        imported++;
                    }
                }
            }
            int meshCount = 0;
            foreach (var fp in tilePaths)
            {
                if (!_memTiles.TryGetValue(fp, out var mem)) continue;
                if (!missing.Contains(fp)) reused++;
                mem.LastUsed = ++_memUseClock;
                meshCount += mem.Meshes.Count;
                if (!string.IsNullOrWhiteSpace(mem.Copyright)) glbCopyrights.Add(mem.Copyright);
            }
            // Each boundary's branch: its own tiles
            var outs = new List<AoiOutput>();
            for (int i = 0; i < aois.Count; i++)
            {
                var o = new AoiOutput { Path = aois[i].Path, Bounds = aois[i].Bounds };
                foreach (var fp in lists[i] ?? new List<string>())
                {
                    o.Files.Add(fp);
                    if (!_memTiles.TryGetValue(fp, out var mem)) continue;
                    o.Meshes.AddRange(mem.Meshes);
                    o.Mats.AddRange(mem.Materials);
                }
                outs.Add(o);
            }
            info.Add(string.Format("Tiles reused from memory: {0}, imported: {1} (in memory: {2})", reused, imported, _memTiles.Count));
            TrimMemTiles(tilePaths);
            _carryFiles = new List<string>();
            _shownFiles = new List<string>(tilePaths);

            // If attribution from manifest is empty and we have GLB copyrights, use those
            if (string.IsNullOrEmpty(attribution) && glbCopyrights.Count > 0)
            {
                attribution = string.Join("; ", glbCopyrights);
                info.Add($"Attribution extracted from {glbCopyrights.Count} GLB file(s)");
            }
            
            Message = $"Complete: {meshCount} meshes (cached)"; info.Add($"Loaded {meshCount} meshes from cache.");
            System.Threading.Thread.Sleep(60); Grasshopper.Instances.RedrawCanvas();
            SetOutputs(da, info, outs, attribution);
        }

        /// <summary>
        /// Reports tiles listed in the manifest that are missing or older than Google allows, and returns the
        /// number of expired ones. With Run on (download) they are then downloaded again; with Run off they are used as they are.
        /// </summary>
        private int ValidateCachedTiles(GoogleTilesApi api, string manifestPath, List<string> info, bool download)
        {
            if (!File.Exists(manifestPath)) return 0;

            int expiredCount = 0;
            try
            {
                // Read manifest
                ManifestData manifestData;
                if (!TryLoadManifest(manifestPath, out manifestData) || manifestData.Tiles == null)
                {
                    info.Add("Cache validation skipped: manifest invalid or no tiles");
                    return 0;
                }

                int missingCount = 0;
                List<string> expiredTiles = new List<string>();

                foreach (var tile in manifestData.Tiles)
                {
                    if (string.IsNullOrEmpty(tile.File)) continue;

                    var tilePath = Path.Combine(Path.GetDirectoryName(manifestPath), tile.File);

                    if (!File.Exists(tilePath))
                    {
                        missingCount++;
                        continue;
                    }

                    if (GoogleTilesApi.IsCachedTileExpired(tilePath, tile.CacheMetadata))
                    {
                        expiredCount++;
                        expiredTiles.Add(tile.File);
                    }
                }

                if (expiredCount > 0 && download)
                {
                    info.Add($"{expiredCount} cached tiles have expired and will be downloaded again.");
                }
                else if (expiredCount > 0)
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Warning,
                        $"{expiredCount} cached tiles have EXPIRED based on HTTP Cache-Control headers. " +
                        $"Please enable 'Run' to re-download fresh tiles.");
                    info.Add($"WARNING: {expiredCount} tiles have expired:");
                    info.Add("  Expired tiles should be re-downloaded to ensure data freshness.");
                    info.Add("  Enable the 'Run' input to refresh expired content.");
                    
                    // List first few expired tiles
                    int showCount = Math.Min(5, expiredTiles.Count);
                    for (int i = 0; i < showCount; i++)
                    {
                        info.Add($"  - {expiredTiles[i]}");
                    }
                    if (expiredTiles.Count > showCount)
                    {
                        info.Add($"  ... and {expiredTiles.Count - showCount} more");
                    }
                }

                if (missingCount > 0)
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Warning,
                        $"{missingCount} tiles are missing from cache. " +
                        $"Enable 'Run' to re-download.");
                    info.Add($"WARNING: {missingCount} tiles missing from cache");
                }

                if (expiredCount == 0 && missingCount == 0)
                {
                    info.Add("Cache validation: All tiles are fresh and valid.");
                }
            }
            catch (Exception ex)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, 
                    $"Could not validate cache: {ex.Message}");
                info.Add($"Cache validation skipped: {ex.Message}");
            }
            return expiredCount;
        }

        private long SafeFileSize(string path) { try { return new FileInfo(path).Length; } catch { return 0; } }

        /// <summary>
        /// Short fingerprint of the boundary and LOD, used in the manifest's file name. A hash turns any text into
        /// a fixed-length code: same input, same code. Rounding keeps tiny differences from changing it.
        /// </summary>
        private string ComputeBoundaryHash(Curve c, int lod)
        {
            Polyline pl; if (!c.TryGetPolyline(out pl)) { pl = c.ToPolyline(0, 0, 0.1, 0.1).ToPolyline(); }
            if (pl == null || pl.Count == 0) return string.Empty;
            var sb = new StringBuilder();
            foreach (var pt in pl) { sb.Append(Math.Round(pt.X, 5)).Append(',').Append(Math.Round(pt.Y, 5)).Append(',').Append(Math.Round(pt.Z, 5)).Append(';'); }
            sb.Append("LOD=").Append(lod);
            using (var md5 = MD5.Create()) { var bytes = Encoding.UTF8.GetBytes(sb.ToString()); var hash = md5.ComputeHash(bytes); return string.Concat(hash.Select(b => b.ToString("x2"))); }
        }

        /// <summary>Same idea using longitude/latitude, so moving the EarthAnchorPoint also counts as a change.</summary>
        private string ComputeWgsVertexHash(Polyline pl)
        {
            if (pl == null || pl.Count == 0) return string.Empty;
            var sb = new StringBuilder();
            for (int i = 0; i < pl.Count; i++)
            {
                var w = Heron.Convert.XYZToWGS(pl[i]); // X = longitude, Y = latitude
                sb.Append(Math.Round(w.X, 6)).Append(',').Append(Math.Round(w.Y, 6)).Append(';');
            }
            using (var md5 = MD5.Create()) { var bytes = Encoding.UTF8.GetBytes(sb.ToString()); var hash = md5.ComputeHash(bytes); return string.Concat(hash.Select(b => b.ToString("x2"))); }
        }

        /// <summary>Reads a manifest file. False if it is missing or damaged.</summary>
        private bool TryLoadManifest(string path, out ManifestData data)
        {
            data = null; if (!File.Exists(path)) return false; try { data = JsonConvert.DeserializeObject<ManifestData>(File.ReadAllText(path)); if (data == null) return false; if (data.Min == null || data.Max == null || data.Tiles == null) return false; return true; } catch { return false; }
        }

        // True if a manifest was made for this boundary, location and LOD, i.e. its tiles can be used again.
        // Manifests from before version 2 have no location or LOD, so only their model coordinates are compared.
        private bool NewBoundaryMatches(ManifestData data, BoundingBox modelCurrent, double modelTol, double minLon, double minLat, double maxLon, double maxLat, double degTol, string wgsHash, int lod)
        {
            if (data.Version >= 2)
            {
                if (data.LOD != lod) return false;
                bool wgsOk = Math.Abs(data.MinLon - minLon) <= degTol && Math.Abs(data.MinLat - minLat) <= degTol && Math.Abs(data.MaxLon - maxLon) <= degTol && Math.Abs(data.MaxLat - maxLat) <= degTol;
                bool hashOk = string.Equals(data.WgsHash, wgsHash, StringComparison.OrdinalIgnoreCase);
                if (!wgsOk || !hashOk) return false;
            }
            // Always compare the model coordinates too
            bool minOk = Math.Abs(data.Min[0] - modelCurrent.Min.X) <= modelTol && Math.Abs(data.Min[1] - modelCurrent.Min.Y) <= modelTol;
            bool maxOk = Math.Abs(data.Max[0] - modelCurrent.Max.X) <= modelTol && Math.Abs(data.Max[1] - modelCurrent.Max.Y) <= modelTol;
            return minOk && maxOk;
        }

        /// <summary>
        /// Outputs for one list of tiles (errors, and tiles shown while loading): they go in the first boundary's branch.
        /// </summary>
        private void SetOutputs(IGH_DataAccess da, List<string> info, List<string> files, List<Mesh> meshes, List<object> mats, string attribution)
        {
            var o = new AoiOutput { Path = _firstPath, Bounds = _allBounds, Files = files, Meshes = meshes, Mats = mats };
            SetOutputs(da, info, new List<AoiOutput> { o }, attribution);
        }

        /// <summary>Sends everything to the component outputs (a branch per boundary) and to the viewport preview.</summary>
        private void SetOutputs(IGH_DataAccess da, List<string> info, List<AoiOutput> outputs, string attribution)
        {
            var files = new GH_Structure<GH_String>();
            var meshTree = new GH_Structure<GH_Mesh>();
            var matTree = new GH_Structure<IGH_Goo>();
            // The preview draws each mesh once, even when it is in several boundaries' branches.
            var previewMeshes = new List<Mesh>(); var previewMats = new List<object>();
            var drawn = new HashSet<Mesh>(new SameObject<Mesh>());
            foreach (var o in outputs)
            {
                // Leave out meshes a variant doesn't want (Cesium 3D Tiles AOI and POI: buildings outside the boundary).
                if (o.Meshes.Count > 0 && o.Meshes.Count == o.Mats.Count)
                {
                    var keptMeshes = new List<Mesh>(); var keptMats = new List<object>();
                    for (int i = 0; i < o.Meshes.Count; i++)
                        if (KeepMesh(o.Meshes[i], o.Bounds)) { keptMeshes.Add(o.Meshes[i]); keptMats.Add(o.Mats[i]); }
                    o.Meshes = keptMeshes; o.Mats = keptMats;
                }
                // Every boundary gets its branch, even an empty one, so branches line up with the boundaries.
                files.EnsurePath(o.Path); meshTree.EnsurePath(o.Path); matTree.EnsurePath(o.Path);
                files.AppendRange(o.Files.Select(f => new GH_String(f)), o.Path);
                meshTree.AppendRange(o.Meshes.Select(m => new GH_Mesh(m)), o.Path);
                matTree.AppendRange(o.Mats.Select(m => m as IGH_Goo ?? new GH_ObjectWrapper(m)), o.Path);
                for (int i = 0; i < o.Meshes.Count; i++)
                    if (drawn.Add(o.Meshes[i])) { previewMeshes.Add(o.Meshes[i]); previewMats.Add(i < o.Mats.Count ? o.Mats[i] : null); }
            }
            _preview.Set(previewMeshes, previewMats);
            da.SetDataList(0, info); 
            da.SetDataTree(1, files); 
            da.SetDataTree(2, meshTree); 
            da.SetDataTree(3, matTree); 
            da.SetData(4, attribution);
            SetExtraOutputs(da, outputs);
        }

        /// <summary>Compares objects by identity (the same mesh object), not by content.</summary>
        private sealed class SameObject<T> : IEqualityComparer<T> where T : class
        {
            public bool Equals(T x, T y) => ReferenceEquals(x, y);
            public int GetHashCode(T obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }
        
        private System.Drawing.Bitmap CreateGoogleMapsLogoPlaceholder()
        {
            // Create a simple placeholder with the text "Google Maps"
            // Users should add the actual Google Maps logo per Google's requirements
            var bmp = new System.Drawing.Bitmap(200, 40);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.Clear(System.Drawing.Color.White);
                using (var font = new System.Drawing.Font("Arial", 8, System.Drawing.FontStyle.Bold))
                using (var brush = new System.Drawing.SolidBrush(System.Drawing.Color.Black))
                {
                    var text = "Google Maps™";
                    var format = new System.Drawing.StringFormat
                    {
                        Alignment = System.Drawing.StringAlignment.Center,
                        LineAlignment = System.Drawing.StringAlignment.Center
                    };
                    g.DrawString(text, font, brush, new System.Drawing.RectangleF(0, 0, 200, 40), format);
                }
                
                // Draw a simple border
                using (var pen = new System.Drawing.Pen(System.Drawing.Color.LightGray, 1))
                {
                    g.DrawRectangle(pen, 0, 0, bmp.Width - 1, bmp.Height - 1);
                }
            }
            return bmp;
        }

        // The manifest: a small JSON file per boundary + LOD in the cache folder, listing the tiles that were used.
        // With it, the same boundary can be loaded again without walking the tile tree.
        private class ManifestData
        {
            public int Version { get; set; }
            public string BoundaryHash { get; set; }
            public int LOD { get; set; } // Added in version 2
            public double[] Min { get; set; }
            public double[] Max { get; set; }
            public double MinLon { get; set; } // Added in version 2
            public double MinLat { get; set; }
            public double MaxLon { get; set; }
            public double MaxLat { get; set; }
            public string WgsHash { get; set; } // Added in version 2
            public string Attribution { get; set; } // Added for Google copyright
            public DateTime GeneratedUtc { get; set; }
            public List<ManifestTile> Tiles { get; set; }
        }
        private class ManifestTile 
        { 
            public string File { get; set; } 
            public long Bytes { get; set; }
            public TileCacheMetadata CacheMetadata { get; set; } // Cache control metadata
        }
    }
}
