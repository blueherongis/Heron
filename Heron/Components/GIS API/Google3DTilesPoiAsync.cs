// Google 3D Tiles POI Async component: the POI component, loading in the background.
// Almost everything is inherited from Google3DTilesAoiAsync ("class X : Y" means X starts with all of Y's code).
// This file only changes what is different: the inputs, and the walker running in POI mode.
// "override" replaces a part that the AOI version marked as "virtual" (replaceable).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Grasshopper.Kernel;
using Heron.Utilities.Google3DTiles;
using Rhino.Geometry;
using SysEnv = System.Environment;

namespace Heron
{
    /// <summary>
    /// POI version of the async tiles component: same background pipeline as Google 3D Tiles AOI Async
    /// (streaming planning, parallel downloads, background GLB read, shared memory cache, coarse-to-fine,
    /// textured preview and bake), with the tileset walked in POI / screen-space-error mode like Google 3D Tiles POI.
    /// </summary>
    public class Google3DTilesPoiAsync : Google3DTilesAoiAsync
    {
        public Google3DTilesPoiAsync()
          : base("Google 3D Tiles POI Async",
                 "G3DTilesPOIAsync",
                 "Like Google 3D Tiles POI, but downloads in the background so the canvas stays responsive; tiles appear as they load. " +
                 "Uses the first boundary only. Right-click > \"Show tiles in outputs while loading\" controls whether outputs update as tiles arrive (on) or only once loading is complete (off; tiles are previewed meanwhile). " +
                 "Download + cache Google Photorealistic 3D Tiles within a boundary, with more detail closer to the Points of Interest, " +
                 "and import as meshes aligned to EarthAnchorPoint.")
        { }

        public override Guid ComponentGuid => new Guid("CB291549-1BA5-41B6-9589-32A93A0C7984");
        public override GH_Exposure Exposure => GH_Exposure.quarternary;
        protected override System.Drawing.Bitmap Icon => Properties.Resources.shp;

        // Inputs: 0 POIs, 1 Boundary, 2 LOD, 3 MaxSSE, 4 K, 5 Folder, 6 Key, 7 Run (same as Google 3D Tiles POI)
        protected override bool PoiMode => true;
        protected override int InBoundary => 1;
        protected override int InZoom => 2;
        protected override int InFolder => 5;
        protected override int InKey => 6;
        protected override int InRun => 7;

        // Inputs read by ReadExtraInputs, used by CreateWalker in the same solve
        private List<Point3d> _pois = new List<Point3d>();
        private int _maxSse = 16;
        private int _k = 600;

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            string defaultCacheFolder;
            var rhinoDocPath = Rhino.RhinoDoc.ActiveDoc?.Path;
            if (!string.IsNullOrEmpty(rhinoDocPath))
                defaultCacheFolder = Path.Combine(Path.GetDirectoryName(rhinoDocPath), "Heron3DTilesCache");
            else
                defaultCacheFolder = Path.Combine(SysEnv.GetFolderPath(SysEnv.SpecialFolder.LocalApplicationData), "Heron3DTilesCache");

            p.AddPointParameter("Point of Interest", "P", "Point of Interest (POI) to center LOD levels around. " +
                "Multiple points can be used to increase detail at multiple locations within the boundary.", GH_ParamAccess.list);
            p.AddCurveParameter("Boundary", "B", "Boundary (planar) in model coordinates (use Heron to place by lat/lon).", GH_ParamAccess.item);
            p.AddIntegerParameter("Level of Detail", "LOD", "Maximum Level of Detail (LOD) closest to the POI. 0 to 20, 20 = max.", GH_ParamAccess.item, 4);
            p.AddIntegerParameter("Max Screen Space Error", "E", "1 to 100, lower values results more detailed meshes closer to the POI.\r\n " +
                "Max Performance = 64\r\n " +
                "Mobile Default = 32\r\n " +
                "Standard = 16\r\n " +
                "High Fidelity = 8\r\n " +
                "Cinematic = 1 to 2", GH_ParamAccess.item, 16);
            p.AddIntegerParameter("Constant (K)", "C", "Constant K for POI influence on LOD (higher = more influence, min 100).  " +
                "K is essentially the conversion factor that defines how many pixels a 1-meter object occupies when it is exactly 1 meter away from the camera.\r\n " +
                "1080p at 60deg FOV ~= 935\r\n " +
                "4k at 60deg FOV ~= 1870\r\n " +
                "720p at 60deg FOV ~= 620\r\n " +
                "This component is not related to the Rhino viewports, so K needs to be set manually.", GH_ParamAccess.item, 600);
            p.AddTextParameter("Cache Folder", "Fp", "Folder path to store tile cache (.glb files).", GH_ParamAccess.item, defaultCacheFolder);
            p.AddTextParameter("API Key", "K", "Google Maps Platform API key. Or set an Environment Variable 'HERONGOOGLEAPIKEY' with your key as the string.", GH_ParamAccess.item, "");
            p.AddBooleanParameter("Run", "R", "If true, run and Download. If false, do nothing.", GH_ParamAccess.item, false);
        }

        /// <summary>Reads the inputs the AOI version doesn't have.</summary>
        protected override string ReadExtraInputs(IGH_DataAccess da, out string error)
        {
            error = null;
            var poisGH = new List<Grasshopper.Kernel.Types.GH_Point>();
            if (!da.GetDataList(0, poisGH) || poisGH.Count == 0) { error = "Point of Interest is required."; return null; }
            var pois = new List<Point3d>();
            for (int i = 0; i < poisGH.Count; i++)
            {
                if (poisGH[i] == null) { error = "Invalid Point of Interest at index " + i; return null; }
                pois.Add(poisGH[i].Value);
            }
            int maxSse = 16, k = 600;
            da.GetData(3, ref maxSse);
            da.GetData(4, ref k);
            _pois = pois; _maxSse = maxSse; _k = k;

            // Identifies the POI inputs in the job key / manifest name: moving a POI or changing E or C restarts the job.
            var sb = new StringBuilder("POI");
            foreach (var pt in pois)
                sb.Append(';').Append(Math.Round(pt.X, 5).ToString(CultureInfo.InvariantCulture))
                  .Append(',').Append(Math.Round(pt.Y, 5).ToString(CultureInfo.InvariantCulture))
                  .Append(',').Append(Math.Round(pt.Z, 5).ToString(CultureInfo.InvariantCulture));
            sb.Append(";E=").Append(maxSse).Append(";C=").Append(k);
            return sb.ToString();
        }

        /// <summary>Creates the walker with the POIs.</summary>
        protected override TilesetWalker CreateWalker(GoogleTilesApi api, Polyline aoi, int maxLod)
        {
            // Same walker input as Google 3D Tiles POI: the AOI polyline without its closing point, followed by the POIs.
            var pl = new Polyline(aoi);
            if (pl.Count > 0) pl.RemoveAt(pl.Count - 1);
            pl.AddRange(_pois);
            return new TilesetWalker(api, pl, maxLod, pois: new List<Point3d>(_pois), maxSSE: _maxSse, k: _k);
        }
    }
}
