// Cesium Raster component: aerial photos or maps from Cesium ion (Bing, Google 2D, Azure, Sentinel-2, your own
// uploads) for each boundary, saved as one image per boundary and placed in the model as a textured rectangle.
// Everything but the Asset ID and token is shared with Google Raster (Raster/TileRasterComponent.cs); where the
// tiles come from is in Cesium/IonRaster.cs.

using System;
using System.Collections.Generic;
using Grasshopper.Kernel;

namespace Heron
{
    public class CesiumRaster : TileRasterComponent
    {
        public CesiumRaster()
          : base("Cesium Raster", "CesiumRaster",
                 "Download Cesium ion imagery for each boundary, such as Bing Maps Aerial (2), Google Maps 2D (3830182 and others) " +
                 "or Sentinel-2 (3954), as one image warped to the Heron SRS and cut to the boundary.  " +
                 "Outputs the image file, its frame and a textured rectangle.  Downloads run in the background.  Requires a Cesium ion token.")
        { }

        // The icon on the Heron tab and on the canvas
        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_cesium_raster;

        // Same GUID as when this was "Cesium Imagery", so definitions made with it still open.
        public override Guid ComponentGuid => new Guid("de402977-dd97-4d7b-8441-6629f27b894f");
        public override GH_Exposure Exposure => GH_Exposure.tertiary;
        protected override string CacheService => "CesiumRaster";

        protected override void RegisterServiceInput(GH_InputParamManager p)
        {
            p.AddIntegerParameter("Asset ID", "assetId", "Cesium ion asset ID of an imagery asset, for example 2 for Bing Maps Aerial, " +
                "3830182 for Google Maps 2D Satellite or 3954 for Sentinel-2.  Use Cesium ion Assets to list the assets in your account.", GH_ParamAccess.item, 2);
        }

        protected override void RegisterCredentialInput(GH_InputParamManager p)
        {
            p.AddTextParameter("Cesium ion Token", "token", "Cesium ion access token, from ion.cesium.com > Access Tokens.  " +
                "Or set an environment variable '" + CesiumIon.TokenVariable + "' with your token.", GH_ParamAccess.item, "");
        }

        protected override string Credential(string input, out string error)
        {
            error = "A Cesium ion token is required, in the input or the " + CesiumIon.TokenVariable + " environment variable.";
            return CesiumIon.Token(input);
        }

        protected override Func<RasterRequest, (TileSource Source, List<string> Info)> MakeSource(IGH_DataAccess DA, string credential,
                                                                                                    out string keyPart, out string error)
        {
            int assetId = 2;
            DA.GetData(2, ref assetId);
            keyPart = "ion" + assetId;
            error = null;
            return req => { var src = IonRaster.Source(credential, assetId, out var info); return (src, info); };
        }
    }
}
