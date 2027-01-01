// Mapbox Topography: a terrain mesh from Mapbox's Terrain-RGB tiles for each boundary.  Everything but the service and its
// token is shared with AWS Topography (Raster/TileTopoComponent.cs): downloads run in the background, the mesh follows the
// Heron SRS, heights follow the vertical datum set in Set SRS, and an image can be draped on it.
//
// Mapbox encodes each height in a pixel's color (see TileTopoComponent.ReadTerrainRgb), in meters above sea level, taken
// as EGM2008 (Heron's default).  Its @2x tiles are 512 pixels square, down to zoom 15.
//
// Replaced the Mapbox Topography released in v0.5.3 (Components/Deprecated/MapboxTopo_DEPRECATED20261224.cs) on 2026-12-24.

using System;
using Grasshopper.Kernel;

namespace Heron
{
    public class MapboxTopo : TileTopoComponent
    {
        public MapboxTopo()
          : base("Mapbox Topography", "MapboxTopo", "Get mesh topography from Mapbox's Terrain-RGB service for each boundary, downloaded " +
                 "in the background.  Mapbox's terrain is smoothed and taken from several sources, so it can differ by a meter or more from " +
                 "survey data such as USGS 3DEP.  Heights are given in the vertical datum set in Set SRS.  Requires a Mapbox token.")
        { }

        public override Guid ComponentGuid => new Guid("F1A3B7C2-58D4-4E6B-9A0F-2C7E5D3B8A41");
        public override GH_Exposure Exposure => GH_Exposure.quarternary;
        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_mapbox_topography;

        protected override TopoService Service => _service;

        private static readonly TopoService _service = new TopoService
        {
            Name = "Mapbox Terrain-RGB",
            CacheFolder = "MapboxTopo",
            Extension = "png",
            KeyVariable = "HERONMAPBOXTOKEN",
            MaxZoom = 15,
            ZoomNote = "Mapbox's data is about 30 m apart in much of the world, finer in some countries.",
            Url = (z, x, y, token) => TerrainUrl().Replace("{z}", z.ToString()).Replace("{x}", x.ToString()).Replace("{y}", y.ToString()) + token,
            Read = ReadTerrainRgb,
            // Heights above sea level, taken as EGM2008 (Heron's default)
            Datum = sources => VerticalDatums.Egm2008,
            // With the address Mapbox asks to give. The Attribution component also knows by it that Mapbox's logo is needed.
            Credit = sources => "© Mapbox" + Environment.NewLine + "https://www.mapbox.com/about/maps/",
        };

        protected override void RegisterCredentialInput(GH_InputParamManager p)
        {
            p.AddTextParameter("Mapbox Access Token", "mbToken", "Mapbox access token, from account.mapbox.com.  " +
                "Or set the environment variable HERONMAPBOXTOKEN to it.", GH_ParamAccess.item, "");
        }

        /// <summary>The Terrain-RGB address, from Heron's list of services (it ends with "access_token=").</summary>
        private static string TerrainUrl()
        {
            try { return Newtonsoft.Json.Linq.JObject.Parse(Convert.GetEnpoints())["Mapbox Topo"][0]["url"].ToString(); }
            catch (Exception) { return "https://api.mapbox.com/v4/mapbox.terrain-rgb/{z}/{x}/{y}@2x.pngraw?access_token="; }
        }
    }
}
