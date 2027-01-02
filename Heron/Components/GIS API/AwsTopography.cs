// AWS Topography: a terrain mesh from the free Terrain Tiles on AWS (registry.opendata.aws/terrain-tiles) for each boundary.
// Everything but the service is shared with Mapbox Topography (Raster/TileTopoComponent.cs): downloads run in the background,
// the mesh follows the Heron SRS, heights follow the vertical datum set in Set SRS, and an image can be draped on it.
//
// The tiles are Mapzen's (joerd), GeoTIFFs of heights in meters, 512 pixels square, Web Mercator, down to zoom 14.  They are
// made from USGS 3DEP in the US, SRTM in most of the world, and national data in some countries (see joerd's docs/data-sources.md).
// Each tile names the data it was made from in an "x-amz-meta-x-imagery-sources" header (kept in a .src file beside the
// cached tile).  Heron reads the tile's vertical datum from that (see AwsDatum), and lists the credits that data asks for.

using System;
using System.Collections.Generic;
using System.Linq;
using Grasshopper.Kernel;

namespace Heron
{
    public class AwsTopography : TileTopoComponent
    {
        public AwsTopography()
          : base("AWS Topography", "AWSTopo", "Get mesh topography from the free Terrain Tiles on AWS (open data, no key needed) for each " +
                 "boundary, downloaded in the background.  " +
                 "Use it for the terrain of a site model.  The data is USGS 3DEP in the US (10 m or better), SRTM in most of the world (about " +
                 "30 m), and national data in some countries; Info lists the data each mesh was made from.  Heights are given in the vertical " +
                 "datum set in Set SRS, converted from each tile's own: NAVD88 for USGS 3DEP, the ellipsoid for ArcticDEM in the far north, " +
                 "EGM96 elsewhere.")
        { }

        public override Guid ComponentGuid => new Guid("9D4E2A61-7B3C-4F85-A0E9-6C1B58F2D374");
        public override GH_Exposure Exposure => GH_Exposure.quinary;
        protected override System.Drawing.Bitmap Icon => Properties.Resources.icon_aws_topography;

        protected override TopoService Service => _service;

        private static readonly TopoService _service = new TopoService
        {
            Name = "AWS Terrain Tiles",
            CacheFolder = "AWSTopo",
            Extension = "tif",
            // The GeoTIFF tiles stop at zoom 14 (512 pixels, about 4.8 m apart at the equator)
            MaxZoom = 14,
            ZoomNote = "The data itself is often coarser: about 30 m apart (SRTM) in much of the world, 10 m or better (USGS 3DEP) in the US.",
            Url = (z, x, y, key) => $"https://s3.amazonaws.com/elevation-tiles-prod/geotiff/{z}/{x}/{y}.tif",
            SourcesHeader = "x-amz-meta-x-imagery-sources",
            Read = ReadGeoTiff,
            Datum = AwsDatum,
            Credit = AwsAttribution,
        };

        /// <summary>
        /// The vertical datum of a tile, from the first (most detailed) data it names, such as "ned19_…/…tif".  The AWS docs say all
        /// heights are EGM96, which holds for SRTM, GMTED and ETOPO1, but tiles made from USGS 3DEP (NED) keep its NAVD88 heights:
        /// they match the USGS's own heights to a few cm in San Francisco, 0.9 m from EGM96 there.  ArcticDEM (pgdc) heights are
        /// above the ellipsoid, as ArcticDEM itself gives them (Reykjavik's waterfront comes out about 4 m above sea level that
        /// way, and about 65 m if read as sea level).  Other national data is taken as the docs say.
        /// </summary>
        private static int AwsDatum(string sources)
        {
            string first = (sources ?? "").Split(',').Select(t => t.Trim()).FirstOrDefault(t => t.Length > 0) ?? "";
            string kind = first.Split('/')[0].ToLowerInvariant();
            if (kind.StartsWith("ned") || kind.StartsWith("3dep")) return VerticalDatums.Navd88;
            if (kind.StartsWith("pgdc") || kind.StartsWith("arcticdem")) return VerticalDatums.Ellipsoid;
            return VerticalDatums.Egm96;
        }

        /// <summary>The credits the AWS terrain data asks for, by the kind of data a tile names (see joerd's docs/attribution.md).</summary>
        private static readonly Dictionary<string, string> AwsCredit = new Dictionary<string, string>
        {
            ["usgs"] = "United States 3DEP (formerly NED) and global GMTED2010 and SRTM terrain data courtesy of the U.S. Geological Survey",
            ["etopo1"] = "Global ETOPO1 terrain data U.S. National Oceanic and Atmospheric Administration",
            ["uk_lidar"] = "United Kingdom terrain data © Environment Agency copyright and/or database right 2015. All rights reserved",
            ["kartverket"] = "Norway terrain data © Kartverket",
            ["austria"] = "Austria terrain data © offene Daten Österreichs – Digitales Geländemodell (DGM) Österreich",
            ["eudem"] = "Europe terrain data produced using Copernicus data and information funded by the European Union - EU-DEM layers",
            ["nzlinz"] = "New Zealand terrain data Copyright 2011 Crown copyright (c) Land Information New Zealand and the New Zealand Government (All rights reserved)",
            ["pgdc"] = "ArcticDEM terrain data DEM(s) were created from DigitalGlobe, Inc., imagery and funded under National Science Foundation awards 1043681, 1559691, and 1542736",
            ["canada"] = "Canada terrain data contains information licensed under the Open Government Licence – Canada",
            ["inegi"] = "Mexico terrain data source: INEGI, Continental relief, 2016",
            ["australia"] = "Australia terrain data © Commonwealth of Australia (Geoscience Australia) 2017",
        };

        /// <summary>The credits for all the data the tiles named, each once.</summary>
        private static string AwsAttribution(IEnumerable<string> sources)
        {
            var lines = new List<string> { "Terrain Tiles on AWS (Mapzen/Tilezen)" };
            foreach (var kind in sources.SelectMany(s => (s ?? "").Split(',')).Select(t => t.Trim().Split('/')[0].ToLowerInvariant()).Where(t => t.Length > 0).Distinct())
            {
                // USGS data (3DEP, SRTM, GMTED) shares one credit; Canada's data may be named "nrcan" or "cdem", Australia's "ga"
                string k = kind.StartsWith("ned") || kind.StartsWith("3dep") || kind == "srtm" || kind == "gmted" ? "usgs"
                    : kind.StartsWith("nrcan") || kind.StartsWith("cdem") ? "canada" : kind == "ga" ? "australia"
                    : kind.StartsWith("pgdc") ? "pgdc" : kind;
                if (AwsCredit.TryGetValue(k, out string credit) && !lines.Contains(credit)) lines.Add(credit);
            }
            if (lines.Count == 1) lines.Add(AwsCredit["usgs"]);
            return string.Join(Environment.NewLine, lines);
        }
    }
}
