// Cesium Topography POI component (called Cesium Terrain POI before; same GUID): Cesium terrain with fine tiles near
// Points of Interest and coarser ones farther away, so large areas stay light. Built on CesiumTopographyAoi: this file
// only adds the POI inputs.
//
// How the falloff works (the same test as the 3D Tiles POI components): each tile level has an estimated error in
// meters, halving at each level. Seen from a point, that error looks smaller the farther away the tile is. A tile is
// used when K x error / distance is at most Max Screen Space Error; otherwise it is split into its four children.

using System;
using System.Collections.Generic;
using Grasshopper.Kernel;
using Heron.Utilities.Google3DTiles;
using Rhino.Geometry;

namespace Heron
{
    public class CesiumTopographyPoi : CesiumTopographyAoi
    {
        public CesiumTopographyPoi()
          : base("Cesium Topography POI", "CesiumTopoPOI",
                 "Like Cesium Topography AOI, but with more detail closer to the Points of Interest and less farther away, " +
                 "so large boundaries stay manageable.  Skirts hide the cracks between tiles of different detail.  " +
                 "Requires a Cesium ion token.")
        { }

        // The icon on the Heron tab and on the canvas
        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_cesium_topography_poi;

        public override Guid ComponentGuid => new Guid("b2417163-e217-4ca1-a069-12200d678904");

        // Inputs: 0 POIs, 1 Boundary, 2 LOD, 3 Max SSE, 4 K, 5 Asset ID, 6 Skirts, 7 Image, 8 Image Frame, 9 Cache Folder, 10 Token, 11 Run
        protected override int InBoundary => 1;
        protected override int InLevel => 2;
        protected override int InAssetId => 5;
        protected override int InSkirts => 6;
        protected override int InImage => 7;
        protected override int InFrame => 8;
        protected override int InFolder => 9;
        protected override int InToken => 10;
        protected override int InRun => 11;

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddPointParameter("Point of Interest", "poi", "Points to center the detail around.  Several points give detail at several places in the boundary.", GH_ParamAccess.list);
            p.AddCurveParameter("Boundary", "boundary", "Boundary (closed, planar) in model coordinates.  The terrain is trimmed to it, seen from above.", GH_ParamAccess.item);
            p.AddIntegerParameter("Level of Detail", "LOD", "Deepest tile level to use, closest to the points.  " +
                "Max Screen Space Error and K usually decide the detail; this is an upper limit.", GH_ParamAccess.item);
            p.AddIntegerParameter("Max Screen Space Error", "E", "1 to 100.  Lower values give more detailed terrain closer to the points.\r\n " +
                "Max Performance = 64\r\n " +
                "Mobile Default = 32\r\n " +
                "Standard = 16\r\n " +
                "High Fidelity = 8\r\n " +
                "Cinematic = 1 to 2", GH_ParamAccess.item, 16);
            p.AddIntegerParameter("Constant (K)", "C", "How strongly distance from the points lowers the detail (higher keeps more detail farther out, min 100).  " +
                "K is how many pixels a 1 meter object covers when it is 1 meter from the camera.\r\n " +
                "1080p at 60deg FOV ~= 935\r\n " +
                "4k at 60deg FOV ~= 1870\r\n " +
                "720p at 60deg FOV ~= 620", GH_ParamAccess.item, 600);
            RegisterCommonInputs(p);
        }

        /// <summary>Reads the points (as longitude, latitude and height), Max Screen Space Error and K into the request.</summary>
        protected override bool ReadExtraInputs(IGH_DataAccess da, TerrainRequest req, out string error)
        {
            error = null;
            var points = new List<Point3d>();
            if (!da.GetDataList(0, points) || points.Count == 0) { error = "Point of Interest is required."; return false; }
            int maxSse = 16, k = 600;
            da.GetData(3, ref maxSse);
            da.GetData(4, ref k);
            req.MaxSse = Math.Max(1, maxSse);
            req.K = Math.Max(100, k);
            req.Pois = new List<(double, double, double)>();
            foreach (var pt in points)
            {
                var w = GeoUtils.EcefToWgs84Gdal(GeoUtils.ModelToEcefPoint(pt));
                req.Pois.Add((w.lonDeg, w.latDeg, w.h));
            }
            return true;
        }
    }
}
