// Cesium Terrain AOI component (AOI = area of interest: the same detail everywhere in the boundary): terrain from
// Cesium ion, such as Cesium World Terrain (asset 1), as meshes placed with the EarthAnchorPoint.
// The work (picking tiles, downloading, building meshes) is in Cesium/CesiumTerrain.cs. This file reads the inputs,
// runs that work in the background so the canvas stays responsive, and sets the outputs when it is done.
//
// Background work, in short: each solve makes a "job key" from the inputs. If a finished job has the same key, its
// result is output. If a job with that key is still running, the component shows its progress and waits. Otherwise
// the old job (if any) is cancelled and a new one started; when it finishes it asks Grasshopper to solve again.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper.Kernel;
using Heron.Utilities.Google3DTiles;
using Rhino.Geometry;
using SysEnv = System.Environment;

namespace Heron
{
    public class CesiumTerrainAoi : HeronComponent
    {
        public CesiumTerrainAoi()
          : this("Cesium Terrain AOI", "CesiumTerrainAOI",
                 "Download Cesium ion terrain within a boundary, such as Cesium World Terrain (1), at one level of detail, " +
                 "and import it as meshes placed with the EarthAnchorPoint, one per tile.  Downloads run in the background.  " +
                 "Heights match the Cesium and Google 3D Tiles components.  Requires a Cesium ion token.")
        { }

        /// <summary>For components built on this one (Cesium Terrain POI), with their own name and description.</summary>
        protected CesiumTerrainAoi(string name, string nickname, string description)
          : base(name, nickname, description, "GIS API")
        { }

        public override Guid ComponentGuid => new Guid("9002864d-1d52-48ba-bd1b-1e3997cc506f");
        public override GH_Exposure Exposure => GH_Exposure.quinary;
        protected override System.Drawing.Bitmap Icon => Properties.Resources.img;

        // Input positions, moved by the POI version, which has more inputs.
        protected virtual int InBoundary => 0;
        protected virtual int InLevel => 1;
        protected virtual int InAssetId => 2;
        protected virtual int InSkirts => 3;
        protected virtual int InFolder => 4;
        protected virtual int InToken => 5;
        protected virtual int InRun => 6;

        protected static string DefaultCacheFolder()
        {
            var docPath = Rhino.RhinoDoc.ActiveDoc?.Path;
            return !string.IsNullOrEmpty(docPath)
                ? Path.Combine(Path.GetDirectoryName(docPath), "HeronCesiumTerrainCache")
                : Path.Combine(SysEnv.GetFolderPath(SysEnv.SpecialFolder.LocalApplicationData), "HeronCesiumTerrainCache");
        }

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddCurveParameter("Boundary", "boundary", "Boundary (planar) in model coordinates.  Only its bounding rectangle is used.", GH_ParamAccess.item);
            p.AddIntegerParameter("Level of Detail", "LOD", "Tile level, 0 to about 19.  Each level doubles the detail: tiles are about 500 m wide at 15 " +
                "and 250 m at 16 (in mid latitudes).  Where a level isn't available, the nearest coarser one is used.", GH_ParamAccess.item, 16);
            RegisterCommonInputs(p);
        }

        /// <summary>The inputs both versions have, after their own: Asset ID, Skirts, Cache Folder, Token, Run.</summary>
        protected void RegisterCommonInputs(GH_InputParamManager p)
        {
            p.AddIntegerParameter("Asset ID", "assetId", "Cesium ion asset ID of a terrain asset.  1 is Cesium World Terrain.  " +
                "Use Cesium ion Assets to list the assets in your account.", GH_ParamAccess.item, 1);
            p.AddBooleanParameter("Skirts", "skirts", "Add a short wall hanging down from each tile edge, which hides the thin cracks " +
                "where tiles of different detail meet.", GH_ParamAccess.item, true);
            p.AddTextParameter("Cache Folder", "folder", "Folder to keep downloaded tiles in.", GH_ParamAccess.item, DefaultCacheFolder());
            p.AddTextParameter("Cesium ion Token", "token", "Cesium ion access token, from ion.cesium.com > Access Tokens.  " +
                "Or set an environment variable '" + CesiumIon.TokenVariable + "' with your token.", GH_ParamAccess.item, "");
            p.AddBooleanParameter("Run", "run", "Download and import the terrain.", GH_ParamAccess.item, false);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("Info", "info", "Status messages.", GH_ParamAccess.list);
            p.AddMeshParameter("Meshes", "meshes", "Terrain meshes, one per tile, placed with the EarthAnchorPoint.  " +
                "Texture coordinates run 0 to 1 across each tile.", GH_ParamAccess.list);
            p.AddTextParameter("Tiles", "tiles", "Tile of each mesh, as level/x/y.", GH_ParamAccess.list);
            p.AddTextParameter("Attribution", "attribution", "Credits for the terrain from Cesium ion, to show with the model.", GH_ParamAccess.item);
        }

        // ---- Background job state (UI thread only, except where noted) ----
        private string _jobKey;              // inputs of the running or last job
        private CancellationTokenSource _cts;
        private TerrainResult _result;       // the finished job's result
        private string _resultKey;
        private volatile string _progress;  // set by the background job

        /// <summary>Reads the POI version's extra inputs into the request. False (with an error) if they are missing.</summary>
        protected virtual bool ReadExtraInputs(IGH_DataAccess da, TerrainRequest req, out string error) { error = null; return true; }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            Curve boundary = null;
            int level = 16, assetId = 1;
            bool skirts = true, run = false;
            string folder = DefaultCacheFolder(), token = "";
            DA.GetData(InBoundary, ref boundary);
            DA.GetData(InLevel, ref level);
            DA.GetData(InAssetId, ref assetId);
            DA.GetData(InSkirts, ref skirts);
            DA.GetData(InFolder, ref folder);
            DA.GetData(InToken, ref token);
            DA.GetData(InRun, ref run);

            if (!run) { Cancel(); Message = ""; return; }

            token = CesiumIon.Token(token);
            if (token == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "A Cesium ion token is required, in the input or the " + CesiumIon.TokenVariable + " environment variable."); return; }
            if (boundary == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Boundary is required."); return; }
            var doc = Rhino.RhinoDoc.ActiveDoc;
            if (doc?.EarthAnchorPoint == null || !doc.EarthAnchorPoint.EarthLocationIsSet())
            { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "EarthAnchorPoint not set."); return; }

            // The boundary as longitude/latitude, and the coordinate setup (Heron SRS, EarthAnchorPoint) for the meshes.
            GeoUtils.SetSpatialReferences();
            var aoi = GeoUtils.GetAoiBoundingPolyline(boundary);
            if (aoi == null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Invalid boundary."); return; }
            var wgs = GeoUtils.AoiToWgs(aoi);
            var req = new TerrainRequest
            {
                Token = token, AssetId = assetId, CacheFolder = folder, MaxLevel = level, Skirts = skirts,
                West = wgs.minLon, South = wgs.minLat, East = wgs.maxLon, North = wgs.maxLat
            };
            if (!ReadExtraInputs(DA, req, out string error)) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, error); return; }

            // Everything that changes the result: inputs, and where the model sits on the Earth.
            var eap = doc.EarthAnchorPoint;
            string key = string.Join("|", assetId, level, skirts, folder, token.GetHashCode(),
                F(req.West), F(req.South), F(req.East), F(req.North), F(eap.EarthBasepointLatitude), F(eap.EarthBasepointLongitude),
                F(eap.EarthBasepointElevation), doc.ModelUnitSystem, HeronSRS.Instance.SRS,
                req.Pois == null ? "" : string.Join(";", req.Pois.Select(p => F(p.Lon) + "," + F(p.Lat) + "," + F(p.H))), F(req.MaxSse), F(req.K));

            // Finished job for these inputs: output it.
            if (_result != null && _resultKey == key)
            {
                if (_result.Error != null) AddRuntimeMessage(GH_RuntimeMessageLevel.Error, _result.Error);
                Message = _result.Error == null ? _result.Meshes.Count + " tiles" : "Error";
                DA.SetDataList(0, _result.Info);
                DA.SetDataList(1, _result.Meshes);
                DA.SetDataList(2, _result.Tiles);
                DA.SetData(3, _result.Attribution);
                return;
            }

            // Running job for these inputs: show its progress.
            if (_jobKey == key && _cts != null)
            {
                Message = _progress ?? "Loading...";
                DA.SetDataList(0, new[] { "Loading in the background: " + Message });
                return;
            }

            // New inputs: cancel the old job and start one.
            Cancel();
            _jobKey = key;
            _progress = "Loading...";
            Message = _progress;
            req.Orienter = new TileOrienter(); // copies the coordinate setup here, on the UI thread
            var cts = _cts = new CancellationTokenSource();
            Task.Run(() =>
            {
                TerrainResult res;
                try { res = CesiumTerrain.Run(req, s => { _progress = s; Rhino.RhinoApp.InvokeOnUiThread((Action)(() => { if (_cts == cts) { Message = s; OnDisplayExpired(true); } })); }, cts.Token); }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { res = new TerrainResult { Error = ex.Message }; res.Info.Add("Error: " + ex.Message); }
                finally { req.Orienter.Dispose(); }
                if (cts.IsCancellationRequested) return;
                Rhino.RhinoApp.InvokeOnUiThread((Action)(() =>
                {
                    if (_cts != cts) return; // replaced by a newer job meanwhile
                    _result = res; _resultKey = key; _cts = null;
                    ExpireSolution(true);
                }));
            }, cts.Token);
            DA.SetDataList(0, new[] { "Loading in the background..." });
        }

        private void Cancel()
        {
            _cts?.Cancel();
            _cts = null;
            _jobKey = null;
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            Cancel();
            base.RemovedFromDocument(document);
        }

        private static string F(double d) => d.ToString("0.#######", CultureInfo.InvariantCulture);
    }
}
