// Cesium ion Assets component: lists the assets in a Cesium ion account, so their IDs can be fed to the
// Cesium components without looking them up on the website.

using System;
using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel;
using Newtonsoft.Json.Linq;

namespace Heron
{
    public class CesiumIonAssets : HeronComponent
    {
        public CesiumIonAssets()
          : base("Cesium ion Assets", "CesiumAssets",
                 "List the assets in your Cesium ion account (My Assets): their IDs, names and types.  " +
                 "Needs a Cesium ion token with the assets:list scope; the default token doesn't have it.",
                 "GIS API")
        { }

        public override Guid ComponentGuid => new Guid("3ce98f23-6c7f-4865-b819-dfd5afd4e336");
        public override GH_Exposure Exposure => GH_Exposure.quinary;
        protected override System.Drawing.Bitmap Icon => Properties.Resources.layer;

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddTextParameter("Cesium ion Token", "token", "Cesium ion access token with the assets:list scope, from ion.cesium.com > Access Tokens.  " +
                "Or set an environment variable '" + CesiumIon.TokenVariable + "' with your token.", GH_ParamAccess.item, "");
            p.AddBooleanParameter("Run", "run", "Get the list from Cesium ion.", GH_ParamAccess.item, false);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddIntegerParameter("Asset ID", "assetId", "ID of each asset.", GH_ParamAccess.list);
            p.AddTextParameter("Name", "name", "Name of each asset.", GH_ParamAccess.list);
            p.AddTextParameter("Type", "type", "Type of each asset: 3DTILES (use Cesium 3D Tiles AOI or POI), TERRAIN, IMAGERY, and others.", GH_ParamAccess.list);
            p.AddTextParameter("Description", "description", "Description of each asset.", GH_ParamAccess.list);
            p.AddTextParameter("Attribution", "attribution", "Credits for each asset.", GH_ParamAccess.list);
            p.AddTextParameter("Status", "status", "Processing status of each asset.  COMPLETE assets are ready to use.", GH_ParamAccess.list);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            string tokenInput = "";
            bool run = false;
            DA.GetData(0, ref tokenInput);
            DA.GetData(1, ref run);
            if (!run) return;

            var token = CesiumIon.Token(tokenInput);
            if (token == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "A Cesium ion token is required, in the input or the " + CesiumIon.TokenVariable + " environment variable.");
                return;
            }

            // One request per 100 assets (see CesiumIon.Assets); a wrong token or missing scope comes back as a plain message.
            List<JObject> assets;
            try { assets = CesiumIon.Assets(token); }
            catch (Exception ex)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
                return;
            }

            // Each asset is a JSON object; missing values become 0 or "". Descriptions and attributions may contain
            // HTML or Markdown links, so they are turned into plain text.
            DA.SetDataList(0, assets.Select(a => (int)((long?)a["id"] ?? 0)));
            DA.SetDataList(1, assets.Select(a => (string)a["name"] ?? ""));
            DA.SetDataList(2, assets.Select(a => (string)a["type"] ?? ""));
            DA.SetDataList(3, assets.Select(a => CesiumIon.HtmlToText((string)a["description"] ?? "")));
            DA.SetDataList(4, assets.Select(a => CesiumIon.HtmlToText((string)a["attribution"] ?? "")));
            DA.SetDataList(5, assets.Select(a => (string)a["status"] ?? ""));
            Message = assets.Count + " assets";
        }
    }
}
