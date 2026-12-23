// Cesium 3D Tiles POI component: Cesium 3D Tiles with more detail near Points of Interest and less farther away,
// so large areas stay light. It is the Cesium version of Google 3D Tiles POI Async.
// Everything else (Cesium ion, b3dm tiles, feature properties, background downloads, cache, preview and bake) is
// inherited from Cesium3DTilesAoi. This file only adds the POI inputs and runs the tile walker in POI mode.
//
// How the falloff works: each tile states its "geometric error", roughly how far (in meters) it may be off from the
// real shape. Seen from a POI, that error looks smaller the farther away the tile is. A tile is used as it is when
// K x error / distance is at most Max Screen Space Error; otherwise its more detailed children are used instead.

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
    public class Cesium3DTilesPoi : Cesium3DTilesAoi
    {
        public Cesium3DTilesPoi()
          : base("Cesium 3D Tiles POI",
                 "Cesium3DTilesPOI",
                 "Like Cesium 3D Tiles AOI, but with more detail closer to the Points of Interest and less farther away, " +
                 "so large boundaries stay manageable.  Download a Cesium ion 3D Tiles asset within a boundary and import it as meshes " +
                 "placed with the EarthAnchorPoint.  Downloads run in the background and tiles appear as they load.  " +
                 "Feature properties are output as Fields and Values and kept as attribute user text when baked.  " +
                 "Requires a Cesium ion token.")
        { }

        public override Guid ComponentGuid => new Guid("dacf6b9e-148a-4041-99dc-7ea2f580510b");
        public override GH_Exposure Exposure => GH_Exposure.quinary;
        protected override System.Drawing.Bitmap Icon => Properties.Resources.shp;

        // Inputs: 0 POIs, 1 Boundary, 2 LOD, 3 Max SSE, 4 K, 5 Asset ID, 6 Cache Folder, 7 Token, 8 Run
        protected override bool PoiMode => true;
        protected override int InBoundary => 1;
        protected override int InZoom => 2;
        protected override int InAssetId => 5;
        protected override int InFolder => 6;
        protected override int InKey => 7;
        protected override int InRun => 8;

        // Read by ReadExtraInputs, used by CreateWalker in the same solve
        private List<Point3d> _pois = new List<Point3d>();
        private int _maxSse = 16;
        private int _k = 600;

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            var docPath = Rhino.RhinoDoc.ActiveDoc?.Path;
            string cache = !string.IsNullOrEmpty(docPath)
                ? Path.Combine(Path.GetDirectoryName(docPath), "HeronCesiumTilesCache")
                : Path.Combine(SysEnv.GetFolderPath(SysEnv.SpecialFolder.LocalApplicationData), "HeronCesiumTilesCache");

            p.AddPointParameter("Point of Interest", "poi", "Points to center the detail around.  Several points give detail at several places in the boundary.", GH_ParamAccess.list);
            p.AddCurveParameter("Boundary", "boundary", "Boundary (planar) in model coordinates.  Only its bounding rectangle is used.", GH_ParamAccess.item);
            p.AddIntegerParameter("Level of Detail", "LOD", "Deepest level of the tile tree to use, closest to the points.  " +
                "Max Screen Space Error and K usually decide the detail; this is an upper limit.", GH_ParamAccess.item, 16);
            p.AddIntegerParameter("Max Screen Space Error", "E", "1 to 100.  Lower values give more detailed meshes closer to the points.\r\n " +
                "Max Performance = 64\r\n " +
                "Mobile Default = 32\r\n " +
                "Standard = 16\r\n " +
                "High Fidelity = 8\r\n " +
                "Cinematic = 1 to 2", GH_ParamAccess.item, 16);
            p.AddIntegerParameter("Constant (K)", "C", "How strongly distance from the points lowers the detail (higher keeps more detail farther out, min 100).  " +
                "K is how many pixels a 1 meter object covers when it is 1 meter from the camera.\r\n " +
                "1080p at 60deg FOV ~= 935\r\n " +
                "4k at 60deg FOV ~= 1870\r\n " +
                "720p at 60deg FOV ~= 620\r\n " +
                "This component is not related to the Rhino viewports, so K needs to be set manually.", GH_ParamAccess.item, 600);
            p.AddIntegerParameter("Asset ID", "assetId", "Cesium ion asset ID of a 3D Tiles asset, for example 96188 for Cesium OSM Buildings.  " +
                "Use Cesium ion Assets to list the assets in your account.  Assets from the Asset Depot must be added to your account first.", GH_ParamAccess.item, 96188);
            p.AddTextParameter("Cache Folder", "folder", "Folder to keep downloaded tiles in.", GH_ParamAccess.item, cache);
            p.AddTextParameter("Cesium ion Token", "token", "Cesium ion access token, from ion.cesium.com > Access Tokens.  " +
                "Or set an environment variable '" + CesiumIon.TokenVariable + "' with your token.", GH_ParamAccess.item, "");
            p.AddBooleanParameter("Run", "run", "Download and import the tiles.", GH_ParamAccess.item, false);
        }

        /// <summary>Reads the Asset ID (in Cesium3DTilesAoi) and the POI inputs. The text returned names this job's manifest.</summary>
        protected override string ReadExtraInputs(IGH_DataAccess da, out string error)
        {
            string asset = base.ReadExtraInputs(da, out error);
            if (asset == null) return null;

            var points = new List<Point3d>();
            if (!da.GetDataList(0, points) || points.Count == 0) { error = "Point of Interest is required."; return null; }
            int maxSse = 16, k = 600;
            da.GetData(3, ref maxSse);
            da.GetData(4, ref k);
            _pois = points; _maxSse = maxSse; _k = k;

            // Moving a point or changing E or C starts a new job (and a new manifest).
            var sb = new StringBuilder(asset).Append(";POI");
            foreach (var pt in points)
                sb.Append(';').Append(Math.Round(pt.X, 5).ToString(CultureInfo.InvariantCulture))
                  .Append(',').Append(Math.Round(pt.Y, 5).ToString(CultureInfo.InvariantCulture))
                  .Append(',').Append(Math.Round(pt.Z, 5).ToString(CultureInfo.InvariantCulture));
            sb.Append(";E=").Append(maxSse).Append(";C=").Append(k);
            return sb.ToString();
        }

        /// <summary>The tile walker in POI mode, as in Google 3D Tiles POI Async.</summary>
        protected override TilesetWalker CreateWalker(GoogleTilesApi api, Polyline aoi, int maxLod)
        {
            // The walker takes the boundary without its closing point, followed by the POIs.
            var pl = new Polyline(aoi);
            if (pl.Count > 0) pl.RemoveAt(pl.Count - 1);
            pl.AddRange(_pois);
            return new TilesetWalker(api, pl, maxLod, pois: new List<Point3d>(_pois), maxSSE: _maxSse, k: _k);
        }
    }
}
