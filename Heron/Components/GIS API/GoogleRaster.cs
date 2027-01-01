// Google Raster component: Google Maps 2D tiles (satellite, roadmap or terrain) from the Google Map Tiles API for each
// boundary, saved as one image per boundary and placed in the model as a textured rectangle.
// Everything but the Map Type and API key is shared with Cesium Raster (Raster/TileRasterComponent.cs); the Google
// session and tile addresses are in Raster/GoogleMapTiles.cs.

using System;
using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel;

namespace Heron
{
    public class GoogleRaster : TileRasterComponent
    {
        public GoogleRaster()
          : base("Google Raster", "GoogleRaster",
                 "Download Google Maps 2D tiles (satellite, roadmap or terrain) for each boundary from the Google Map Tiles API, " +
                 "as one image warped to the Heron SRS and cut to the boundary.  Outputs the image file, its frame and a textured rectangle.  " +
                 "Downloads run in the background.  Requires a Google Maps Platform API key with the Map Tiles API enabled; tiles are billed by Google.")
        { }

        // The icon on the Heron tab and on the canvas
        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_google_raster;

        public override Guid ComponentGuid => new Guid("45cedbd0-1e5d-4055-bc43-6c0521e133c5");
        public override GH_Exposure Exposure => GH_Exposure.secondary;
        protected override string CacheService => "GoogleRaster";
        private const string KeyVariable = "HERONGOOGLEAPIKEY";

        protected override void RegisterServiceInput(GH_InputParamManager p)
        {
            p.AddTextParameter("Map Type", "mapType", "satellite, roadmap or terrain.", GH_ParamAccess.item, "satellite");
        }

        protected override void RegisterCredentialInput(GH_InputParamManager p)
        {
            p.AddTextParameter("API Key", "apiKey", "Google Maps Platform API key with the Map Tiles API enabled.  " +
                "Or set an environment variable '" + KeyVariable + "' with your key.", GH_ParamAccess.item, "");
        }

        protected override string Credential(string input, out string error)
        {
            error = "A Google Maps Platform API key is required, in the input or the " + KeyVariable + " environment variable.";
            return !string.IsNullOrWhiteSpace(input) ? input.Trim() : HeronHttp.EnvironmentValue(KeyVariable);
        }

        protected override Func<RasterRequest, (TileSource Source, List<string> Info)> MakeSource(IGH_DataAccess DA, string credential,
                                                                                                    out string keyPart, out string error)
        {
            string mapType = "satellite";
            DA.GetData(2, ref mapType);
            mapType = (mapType ?? "").Trim().ToLowerInvariant();
            keyPart = "google_" + mapType;
            if (!GoogleMapTiles.MapTypes.Contains(mapType))
            {
                error = "Map Type must be one of: " + string.Join(", ", GoogleMapTiles.MapTypes) + ".";
                return null;
            }
            error = null;
            return req => { var src = GoogleMapTiles.Source(credential, mapType, req.West, req.South, req.East, req.North, out var info); return (src, info); };
        }
    }
}
