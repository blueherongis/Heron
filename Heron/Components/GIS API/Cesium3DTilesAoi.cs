// Cesium 3D Tiles AOI component (AOI = area of interest: the same detail everywhere in the boundary): Cesium ion 3D Tiles assets (Cesium OSM Buildings, photogrammetry, your own uploads)
// within a boundary, as meshes placed with the EarthAnchorPoint.
// Almost everything is inherited from Google3DTilesAoiAsync: the background downloads, cache, coarse-to-fine
// preview and bake. This file changes the inputs and outputs, and where the tiles come from (CesiumTilesApi).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Heron.Utilities.Google3DTiles;
using Rhino.Geometry;
using SysEnv = System.Environment;

namespace Heron
{
    public class Cesium3DTilesAoi : Google3DTilesAoiAsync
    {
        public Cesium3DTilesAoi()
          : base("Cesium 3D Tiles AOI",
                 "Cesium3DTilesAOI",
                 "Download a Cesium ion 3D Tiles asset within a boundary, such as Cesium OSM Buildings (96188) or a photogrammetry model, " +
                 "and import it as meshes placed with the EarthAnchorPoint.  Downloads run in the background and tiles appear as they load.  " +
                 "When the tiles have feature properties (for example the name, height and address of each building), " +
                 "each feature is its own mesh and its properties are output as Fields and Values; baking keeps them as attribute user text.  " +
                 "Requires a Cesium ion token.")
        { }

        /// <summary>For components built on this one (Cesium 3D Tiles POI), with their own name and description.</summary>
        protected Cesium3DTilesAoi(string name, string nickname, string description) : base(name, nickname, description) { }

        public override Guid ComponentGuid => new Guid("d32ff72d-49e3-4b40-9410-00fff13b74e5");
        public override GH_Exposure Exposure => GH_Exposure.quinary;
        protected override System.Drawing.Bitmap Icon => Properties.Resources.shp;

        // Inputs: 0 Boundary, 1 LOD, 2 Asset ID, 3 Cache Folder, 4 Token, 5 Run
        protected override int InBoundary => 0;
        protected override int InZoom => 1;
        protected override int InFolder => 3;
        protected override int InKey => 4;
        protected override int InRun => 5;
        protected virtual int InAssetId => 2; // moved by Cesium 3D Tiles POI, which has more inputs
        protected override string MemorySource => "ion" + _assetId; // keeps these tiles apart from Google's in memory
        protected override string KeyVariable => CesiumIon.TokenVariable;
        protected override string KeyName => "Cesium ion Token";

        private long _assetId = 96188;
        private CesiumTilesApi _api; // the last one made, for its endpoint's attribution

        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            var docPath = Rhino.RhinoDoc.ActiveDoc?.Path;
            string cache = !string.IsNullOrEmpty(docPath)
                ? Path.Combine(Path.GetDirectoryName(docPath), "HeronCesiumTilesCache")
                : Path.Combine(SysEnv.GetFolderPath(SysEnv.SpecialFolder.LocalApplicationData), "HeronCesiumTilesCache");

            p.AddCurveParameter("Boundary", "boundary", "Boundary (planar) in model coordinates.  Only its bounding rectangle is used.", GH_ParamAccess.item);
            p.AddIntegerParameter("Level of Detail", "LOD", "Deepest level of the tile tree to use.  Higher is more detail and more tiles.  " +
                "Each tileset has its own depth: Cesium OSM Buildings needs about 16 or more for all buildings in a city block.", GH_ParamAccess.item, 16);
            p.AddIntegerParameter("Asset ID", "assetId", "Cesium ion asset ID of a 3D Tiles asset, for example 96188 for Cesium OSM Buildings.  " +
                "Use Cesium ion Assets to list the assets in your account.  Assets from the Asset Depot must be added to your account first.", GH_ParamAccess.item, 96188);
            p.AddTextParameter("Cache Folder", "folder", "Folder to keep downloaded tiles in.", GH_ParamAccess.item, cache);
            p.AddTextParameter("Cesium ion Token", "token", "Cesium ion access token, from ion.cesium.com > Access Tokens.  " +
                "Or set an environment variable '" + CesiumIon.TokenVariable + "' with your token.", GH_ParamAccess.item, "");
            p.AddBooleanParameter("Run", "run", "Download and import the tiles.", GH_ParamAccess.item, false);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager p)
        {
            p.AddTextParameter("Info", "info", "Status messages.", GH_ParamAccess.list);
            p.AddTextParameter("Files", "files", "Tile files used (in the cache folder).", GH_ParamAccess.list);
            p.AddMeshParameter("Meshes", "meshes", "Imported meshes, placed with the EarthAnchorPoint.  One per feature when the tiles have feature properties.", GH_ParamAccess.list);
            p.AddGenericParameter("Materials", "materials", "Material for each mesh.", GH_ParamAccess.list);
            p.AddTextParameter("Attribution", "attribution", "Credits for the asset from Cesium ion, to show with the model.", GH_ParamAccess.item);
            p.AddTextParameter("Fields", "fields", "Names of the feature properties.", GH_ParamAccess.list);
            p.AddTextParameter("Values", "values", "Property values, one branch per mesh, in the order of Fields.  Empty where a feature lacks a property.", GH_ParamAccess.tree);
        }

        /// <summary>
        /// Reads the Asset ID (the input the Google component doesn't have). The text returned becomes part of the job key
        /// and the manifest name, so each asset has its own manifest and changing the ID starts a new download.
        /// </summary>
        protected override string ReadExtraInputs(IGH_DataAccess da, out string error)
        {
            error = null;
            int id = 0;
            if (!da.GetData(InAssetId, ref id) || id <= 0) { error = "Asset ID is required."; return null; }
            _assetId = id;
            return "ion" + id;
        }

        /// <summary>Tiles come from Cesium ion instead of Google. apiKey is the ion token here (input or HERONCESIUMTOKEN).</summary>
        protected override GoogleTilesApi CreateApi(string apiKey, string cacheFolder) => _api = new CesiumTilesApi(apiKey, _assetId, cacheFolder);

        /// <summary>
        /// Attribution from ion's endpoint (the Cesium ion credit and the data owner's credit, as plain text), plus any
        /// copyright text found inside the tiles. Replaces Google's version, which asks for the Google logo.
        /// </summary>
        protected override string MakeAttribution(HashSet<string> copyrights, List<string> info)
        {
            var ep = _api?.Endpoint;
            var parts = new List<string>();
            if (ep != null && !string.IsNullOrWhiteSpace(ep.AttributionText)) parts.Add(ep.AttributionText);
            parts.AddRange(copyrights.Where(c => !string.IsNullOrWhiteSpace(c)));
            // One line per credit, each only once (Google's tiles name "Google" in ion's credits and inside the tiles).
            var lines = parts.SelectMany(p => p.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Select(l => l.Trim()).Where(l => l.Length > 0);
            var text = string.Join(SysEnv.NewLine, lines.Distinct());
            // Logos ion asks to show (the Cesium ion logo, and Google's for Google tiles): each <img> in the credits.
            if (ep != null)
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                    string.Join(" ", ep.Attributions.Select(x => x.Html ?? "")), "<img[^>]*?alt=\"([^\"]*)\"[^>]*?src=\"([^\"]*)\"|<img[^>]*?src=\"([^\"]*)\"[^>]*?alt=\"([^\"]*)\""))
                {
                    string alt = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[4].Value;
                    string src = m.Groups[1].Success ? m.Groups[2].Value : m.Groups[3].Value;
                    info.Add("Show the " + alt + " logo with the attribution: " + src);
                }
            return text;
        }

        /// <summary>
        /// Features (meshes with properties) outside the boundary are left out. Tilesets like Cesium OSM Buildings add
        /// detail as you go down the tree, and their coarse tiles hold large buildings from far around.
        /// </summary>
        protected override bool KeepMesh(Mesh mesh)
        {
            if (mesh == null || !AoiBounds.IsValid || mesh.GetUserStrings().Count == 0) return true;
            var b = mesh.GetBoundingBox(false);
            return b.Max.X >= AoiBounds.Min.X && b.Min.X <= AoiBounds.Max.X && b.Max.Y >= AoiBounds.Min.Y && b.Min.Y <= AoiBounds.Max.Y;
        }

        /// <summary>Fields and Values from the properties each mesh carries (see FeatureProperties.cs).</summary>
        protected override void SetExtraOutputs(IGH_DataAccess da, List<Mesh> meshes)
        {
            var fields = new List<string>();
            var seen = new HashSet<string>();
            var perMesh = new List<System.Collections.Specialized.NameValueCollection>();
            foreach (var m in meshes)
            {
                var props = m?.GetUserStrings() ?? new System.Collections.Specialized.NameValueCollection();
                perMesh.Add(props);
                foreach (string k in props) if (seen.Add(k)) fields.Add(k);
            }
            var values = new GH_Structure<GH_String>();
            if (fields.Count > 0)
                for (int i = 0; i < perMesh.Count; i++)
                    values.AppendRange(fields.Select(f => new GH_String(perMesh[i][f] ?? "")), new GH_Path(i));
            if (Message != null && Message.StartsWith("Complete: ")) Message = "Complete: " + meshes.Count + " meshes"; // after KeepMesh
            da.SetDataList(5, fields);
            da.SetDataTree(6, values);
        }
    }
}
