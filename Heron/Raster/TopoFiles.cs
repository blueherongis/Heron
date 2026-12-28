// Joins a list of terrain files into one grid, for Import Topo and Import Topo Lite.
//
// GDAL's own joining (a "VRT", a small description of which file covers which part) leaves out files that don't match the first
// one, without saying so. Here, a file in another coordinate system is converted to the first file's while it is read. Files that
// match the first are read as they are, so their heights stay exactly the same.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Grasshopper.Kernel;
using OSGeo.GDAL;
using OSGeo.OSR;

namespace Heron
{
    internal sealed class TopoFiles : IDisposable
    {
        /// <summary>The joined grid, or null if nothing could be read.</summary>
        public Dataset Grid { get; private set; }

        /// <summary>Marks a pixel without a height in converted files. No place on Earth is this low.</summary>
        private const string NoHeight = "-9999";

        ///Small files in memory that describe the conversions, removed at the end
        private readonly List<string> _temporary = new List<string>();
        private readonly string _name = "/vsimem/heron_topo_" + Guid.NewGuid().ToString("N");

        /// <summary>Joins the files. Remarks and warnings about single files go to the component.</summary>
        public TopoFiles(GH_Component component, IList<string> files)
        {
            void Say(GH_RuntimeMessageLevel level, string text) => component.AddRuntimeMessage(level, text);
            string combined = Temporary(".vrt");

            ///One file: nothing to match
            if (files.Count < 2) { Grid = Gdal.BuildVRT(combined, files.ToArray(), null, null, null); return; }

            var opened = files.Select(TryOpen).ToList();
            try
            {
                for (int i = 0; i < files.Count; i++)
                    if (opened[i] == null) Say(GH_RuntimeMessageLevel.Warning, Label(files[i]) + " can't be read as a raster, so it was left out.");

                ///The first file that can be read sets the coordinate system and the pixels for all of them
                var readable = Enumerable.Range(0, files.Count).Where(i => opened[i] != null).ToList();
                if (readable.Count == 0) return;
                int lead = readable[0];
                SpatialReference srs = opened[lead].GetSpatialRef();
                int datum = VerticalDatums.FromSrs(srs, out double units);

                var use = new List<int>();        ///files that go into the grid, in the order given
                var convert = new HashSet<int>(); ///those that have to be converted first
                foreach (int i in readable)
                {
                    SpatialReference own = opened[i].GetSpatialRef();
                    if (i == lead || (srs == null && own == null) || (srs != null && own != null && srs.IsSame(own, null) == 1)) { use.Add(i); continue; }
                    if (srs == null || own == null)
                    {
                        Say(GH_RuntimeMessageLevel.Warning, own == null
                            ? Label(files[i]) + " doesn't say which coordinate system it is in, so it was left out."
                            : Label(files[i]) + " was left out, because the first file, " + Label(files[lead]) + ", doesn't say which coordinate system it is in.");
                        continue;
                    }

                    ///Heights are joined as they are, so they have to mean the same thing in both files
                    int ownDatum = VerticalDatums.FromSrs(own, out double ownUnits);
                    if (Math.Abs(ownUnits - units) > 1e-9 || (datum != 0 && ownDatum != 0 && datum != ownDatum))
                    {
                        Say(GH_RuntimeMessageLevel.Warning, Label(files[i]) + " has heights in another vertical datum or unit than "
                            + Label(files[lead]) + ", so it was left out.  Import it with its own component.");
                        continue;
                    }
                    if (datum != ownDatum)
                        Say(GH_RuntimeMessageLevel.Warning, "Only one of " + Label(files[lead]) + " and " + Label(files[i])
                            + " says which vertical datum its heights are in.  They were joined as if both use the same one.");
                    use.Add(i); convert.Add(i);
                }

                ///GDAL joins only grids that store their numbers the same way (whole numbers, or with decimals).  If they differ, or
                ///a file is converted (which gives heights in between the original ones), use decimals for all
                DataType Kind(int i) => opened[i].GetRasterBand(1).DataType;
                bool mixed = convert.Count > 0 || use.Any(i => Kind(i) != Kind(lead));
                DataType kind = Kind(lead);
                if (mixed) foreach (int i in use) kind = Gdal.DataTypeUnion(kind, Gdal.DataTypeUnion(Kind(i), DataType.GDT_Float32));

                var sources = new List<string>();
                foreach (int i in use)
                {
                    if (convert.Contains(i))
                    {
                        string converted = Convert(files[i], opened[i], opened[lead], srs, kind);
                        if (converted == null)
                        {
                            Say(GH_RuntimeMessageLevel.Warning, Label(files[i]) + " couldn't be converted to the coordinate system of "
                                + Label(files[lead]) + ", so it was left out.");
                            continue;
                        }
                        sources.Add(converted);
                        Say(GH_RuntimeMessageLevel.Remark, Label(files[i]) + " was converted from " + SrsText.Label(opened[i].GetSpatialRef())
                            + " to the coordinate system of the first file, " + SrsText.Label(srs) + ".");
                    }
                    else if (mixed && Kind(i) != kind)
                    {
                        ///Same pixels and heights, stored with decimals
                        string copy = Temporary(".vrt");
                        using (var options = new GDALTranslateOptions(new[] { "-of", "VRT", "-ot", Gdal.GetDataTypeName(kind) }))
                        using (var d = Gdal.wrapper_GDALTranslate(copy, opened[i], options, null, null)) d.FlushCache();
                        sources.Add(copy);
                    }
                    else sources.Add(files[i]);
                }

                ///Heights are in the first band.  Where no file has a height, the joined grid has none either
                var build = new List<string>();
                if (use.Any(i => opened[i].RasterCount != opened[lead].RasterCount)) build.AddRange(new[] { "-b", "1" });
                if (mixed) build.AddRange(new[] { "-vrtnodata", NoHeight });
                using (var options = new GDALBuildVRTOptions(build.ToArray()))
                    Grid = Gdal.wrapper_GDALBuildVRT_names(combined, sources.ToArray(), options, null, null);
                Grid?.FlushCache();
            }
            finally { foreach (var d in opened) d?.Dispose(); }
        }

        /// <summary>
        /// Describes a file as it looks in the first file's coordinate system and on its pixels. GDAL works out the heights when they
        /// are read, blending the four nearest ones (bilinear). Null if it can't.
        /// </summary>
        private string Convert(string file, Dataset source, Dataset lead, SpatialReference srs, DataType kind)
        {
            try
            {
                srs.ExportToWkt(out string wkt, null);
                var g = new double[6]; lead.GetGeoTransform(g);
                double px = Math.Abs(g[1]), py = Math.Abs(g[5]);

                ///The area the file covers there, widened to whole pixels of the first file so that both grids line up
                var a = new double[6]; int columns, rows;
                using (var area = Gdal.AutoCreateWarpedVRT(source, null, wkt, ResampleAlg.GRA_Bilinear, 0))
                {
                    if (area == null) return null;
                    area.GetGeoTransform(a); columns = area.RasterXSize; rows = area.RasterYSize;
                }
                double left = g[0] + Math.Floor((a[0] - g[0]) / px) * px, right = g[0] + Math.Ceiling((a[0] + a[1] * columns - g[0]) / px) * px;
                double top = g[3] + Math.Ceiling((a[3] - g[3]) / py) * py, bottom = g[3] + Math.Floor((a[3] + a[5] * rows - g[3]) / py) * py;

                string N(double v) => v.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                var options = new List<string> { "-of", "VRT", "-t_srs", wkt, "-r", "bilinear", "-et", "0.01",
                    "-novshift", ///heights stay as they are; Import Topo converts them later
                    "-tr", N(px), N(py), "-te", N(left), N(bottom), N(right), N(top),
                    "-ot", Gdal.GetDataTypeName(kind), "-dstnodata", NoHeight };
                ///A file that doesn't say how it marks missing heights: -9999 is the usual way
                source.GetRasterBand(1).GetNoDataValue(out _, out int says);
                if (says == 0) options.AddRange(new[] { "-srcnodata", NoHeight });

                string target = Temporary(".vrt");
                using (var o = new GDALWarpAppOptions(options.ToArray()))
                using (var d = Gdal.Warp(target, new[] { source }, o, null, null))
                {
                    if (d == null) return null;
                    d.FlushCache();
                }
                return target;
            }
            catch (Exception) { return null; }
        }

        private static Dataset TryOpen(string file)
        {
            try { return RasterSource.Open(file); } catch (Exception) { return null; }
        }

        private static string Label(string file)
        {
            try { return Path.GetFileName(file.TrimEnd('/', '\\')); } catch (Exception) { return file; }
        }

        private string Temporary(string ending)
        {
            string name = _name + "_" + _temporary.Count + ending;
            _temporary.Add(name);
            return name;
        }

        public void Dispose()
        {
            Grid?.Dispose(); Grid = null;
            foreach (string t in _temporary) Gdal.Unlink(t);
            _temporary.Clear();
        }
    }
}
